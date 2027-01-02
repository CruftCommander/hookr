# Runbook

What to do when HookR raises an alarm. Each section starts with the log event that leads to it.

## Dead letters above the threshold

**Log event:** `DeadLettersAboveThreshold`, an error with the count and the threshold.

A dead letter is a delivery that HookR stopped trying. The event itself is stored and safe, but its subscriber hasn't got it, and nothing sends it again until a person requeues it.

HookR counts dead letters at startup and then once a minute. It logs one error when the count goes above `HookR:DeadLetters:AlarmThreshold` (default 0), and the next one only after the count has come back to the threshold or below.

- Every instance counts the same rows. An alarm on the gauge `hookr.dead_letters` must take the highest value, not the sum, and two instances log the error twice.
- More dead letters on top of the first ones raise no new error. Watch the gauge until it is back to normal.
- This alarm doesn't show that the dispatcher has stopped. Nothing dead-letters then, so the count stays where it was.

### 1. Confirm the problem

Connect to HookR's database as `hookr_app`. Replace `REPOSITORY_FOLDER`, `HOST`, and `DATABASE`. `psql` asks for the password.

Bash or PowerShell:

```text
cd REPOSITORY_FOLDER
psql "host=HOST dbname=DATABASE user=hookr_app"
```

At the `psql` prompt, list the dead letters by subscription and error. This only reads. If you set `HookR:TenantId`, use its value in place of `default`; with a wrong tenant, the list is empty.

```sql
BEGIN READ ONLY;
SELECT set_config('hookr.tenant_id', 'default', true);
SELECT o.subscription_id, s.source, s.destination ->> 'kind' AS kind, o.last_error_code,
       count(*) AS dead_letters, min(o.updated_at) AS first_ended, max(o.updated_at) AS last_ended
FROM outbox_deliveries o
JOIN subscriptions s ON s.id = o.subscription_id
WHERE o.state = 'DeadLettered'
GROUP BY 1, 2, 3, 4
ORDER BY dead_letters DESC;
COMMIT;
```

### 2. Find the cause

Look up `last_error_code`. Fix the cause before you requeue, or the same deliveries come back.

| Code | What happened | What to check |
| --- | --- | --- |
| `http_` and a number | The subscriber answered with that HTTP status | The subscriber's own logs. For `http_401` or `http_403`, whether it has the current signing secret |
| `timeout` | No answer within `HookR:Dispatcher:AttemptTimeout` | Whether the subscriber is slow or down |
| `connect_failed`, `tls_failed` | No connection, or its certificate was refused | The address, the port, and the certificate |
| `blocked_address` | The address isn't public, and `HookR:Http:AllowedDestinations` doesn't list it | Whether it should be on the list ([ADR 0009](adr/0009-destination-address-check.md)) |
| `secret_unavailable` | A signing secret the subscription names isn't configured | `HookR:OutboundSecrets` |
| `aws_access_denied` | AWS refused the host's role | The role's permission on that queue or topic |
| `aws_throttled`, `aws_error` | AWS asked for fewer requests, or failed in another way | The queue or topic exists, and its size limit |
| `message_too_large` | The message is over 1 MiB | Requeuing won't help. The subscriber has to fetch this event another way |
| `max_age` | The delivery got older than its subscription allows | Whether the subscription was paused, or its destination was down for that long |
| `no_sink` | This host doesn't serve that kind of destination | The subscription's `kind` |
| `sink_error`, `content_missing` | HookR failed, not the subscriber | HookR's own logs at that time |

### 3. Requeue

A requeue sends each dead letter again with its first idempotency key, so a subscriber that already has the event can ignore it. It starts with a full set of attempts and a new maximum age.

> [!IMPORTANT]
> These commands don't work yet. Every admin route answers `401` until admin sign-in is built. Until then, the dead letters stay where they are, and only deleting their subscription cancels them.

First, count what would move. Replace `REPOSITORY_FOLDER`, `HOOKR_ADDRESS`, and `SUBSCRIPTION_ID`. To include every subscription, leave out `subscriptionId`. The second command waits for you to paste an access token. It doesn't show the token or keep it in the shell's history.

Bash:

```bash
cd REPOSITORY_FOLDER
read -rs HOOKR_TOKEN
curl --fail-with-body -X POST "https://HOOKR_ADDRESS/api/v1/dead-letters/requeue" \
  -H "Authorization: Bearer $HOOKR_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"dryRun": true, "subscriptionId": "SUBSCRIPTION_ID"}'
```

PowerShell 7:

```powershell
cd REPOSITORY_FOLDER
$HookrToken = Read-Host "Access token" -MaskInput
Invoke-RestMethod -Method Post -Uri "https://HOOKR_ADDRESS/api/v1/dead-letters/requeue" `
  -Headers @{ Authorization = "Bearer $HookrToken" } `
  -ContentType "application/json" `
  -Body '{"dryRun": true, "subscriptionId": "SUBSCRIPTION_ID"}'
```

If the count is what you expect, run the last command again with `"dryRun": false`.

### 4. Check that it worked

Run the query from step 1 again after a few minutes. The rows you requeued are gone from it, and `hookr.dead_letters` is back at or below the threshold. Any that come back failed again, with their new error code.
