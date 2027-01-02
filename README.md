# HookR

HookR (Hook Relay) is a generic, resilient webhook ingestion service for .NET. It verifies provider signatures, deduplicates each event, and stores it as a CloudEvents 1.0 envelope. Then it delivers the event to each subscriber, over HTTPS, to AWS SQS or SNS, or to a handler in the same process, with retries and dead letters.

> **Status:** in development, with no release yet. HookR receives, verifies, stores, and delivers webhooks today, and you set up each subscription through its admin API or in a file. See [Status](#status).

## Where HookR fits

HookR sits between the services that send you webhooks and the internal services that act on them. It verifies, stores, routes, and delivers each event. It never acts on what the event means.

The diagram shows the v0.1.0 design. All of it works today.

```mermaid
flowchart LR
    subgraph external["External senders"]
        saas["SaaS platform"]
        pay["Payment provider"]
        partner["Partner system"]
    end

    subgraph hookr["HookR"]
        direction TB
        verify["Verify<br/>signature per source"]
        store[("Persist as CloudEvents<br/>PostgreSQL or SQL Server")]
        route["Route<br/>match subscriptions"]
        deliver["Deliver<br/>retries with backoff"]
        dlq[("Dead letters<br/>replay from the admin API")]
        verify --> store --> route --> deliver
        deliver -. "retries exhausted" .-> dlq
    end

    subgraph internal["Internal services"]
        orders["Order service"]
        billing["Billing service"]
        notify["Notification service"]
    end

    saas -- "HTTPS webhook" --> verify
    pay -- "HTTPS webhook" --> verify
    partner -- "HTTPS webhook" --> verify

    deliver -- "HTTPS or queue" --> orders
    deliver --> billing
    deliver --> notify
```

## Quickstart

Arrives in v0.1.0.

## For reviewers

A guided tour arrives in v0.1.0. Until then, start with these pages:

- [How this was built](docs/how-this-was-built.md): who does what, and what CI enforces.
- [Testing](docs/testing.md): the test stack, the coverage floors, and the commands that run each suite.

## Architecture

An overview arrives in v0.1.0. Until then, the design is recorded in two places:

- [Architecture decision records](docs/adr/README.md): each significant decision and what it costs.
- [Database schema](docs/schema.md): every table on PostgreSQL and SQL Server, including the ones later work adds.

## Guarantees and non-goals

Arrives in v0.1.0.

## Status

HookR has no release or published package yet. This section describes the code on `main`.

### What works today

- **Ingest:** `POST /hooks/{source}` verifies the signature, stores the event, and returns `202 Accepted`. A body over the source's size limit gets `413`, and a failed verification gets `401`.
- **Verifiers:** GitHub, Stripe, Shopify, Slack, Standard Webhooks, and a configurable Generic HMAC verifier.
- **Deduplication:** a unique index on the provider's event id, or on the body hash when there is no usable id, makes a repeated delivery a no-op.
- **Storage:** PostgreSQL and SQL Server stores, both tested in CI through Testcontainers. The `HookR.Host` app uses PostgreSQL.
- **Tenant isolation:** PostgreSQL row-level security on every table.
- **Card data:** a body that appears to hold a payment card number is not stored. HookR records the rejection and still returns `202 Accepted`. A long id can look like a card number, so each source can exclude known fields from the check.
- **Routing:** each stored event goes to every subscription that matches its source, its type, and its attributes.
- **Delivery engine:** leased claims, retries with backoff and `Retry-After`, dead letters, a circuit breaker, and a concurrency limit per destination. Delivery is at least once, and each message carries an idempotency key.
- **Admin API:** create, read, change, pause, and delete subscriptions, replay one event or many, and requeue dead letters, all under `/api/v1`. Sign-in is a token from the OpenID Connect issuer you name, and each route needs its own scope ([ADR 0010](docs/adr/0010-admin-sign-in.md)).
- **Destinations:** HTTPS with Standard Webhooks signing and a check against private addresses ([ADR 0009](docs/adr/0009-destination-address-check.md)), AWS SQS, standard AWS SNS topics, and in-process handlers. The SQS and SNS sinks are tested against fakes, not against AWS.

### Deliver events to a subscriber

A subscription sends the events of one source to one destination. To set one up:

1. In HookR's configuration, set these values. HookR reads them at startup.

   | Setting | Required | Description |
   | --- | --- | --- |
   | `HookR:Admin:Issuer` and `HookR:Admin:Audience` | Yes | Whose tokens the admin API accepts. Without them, every admin route answers `401`. |
   | `HookR:Sources:{name}` | Yes | A source that sends you webhooks: its `Scheme` and its `Secrets`. |
   | `HookR:OutboundSecrets:{name}` | For HTTPS | A secret to sign deliveries with: `whsec_` and 24 to 64 random bytes in base64. The subscriber needs the same one. |
   | `HookR:Http:AllowedDestinations` | No | The host and port of each internal service HookR may send to. Public addresses need no entry. |

2. Get an access token with the scope `subscriptions:write` from your issuer.

3. Create the subscription. Replace `REPOSITORY_FOLDER`, `HOOKR_ADDRESS`, and the values in the body. The second command waits for you to paste the token, and doesn't show it.

   Bash:

   ```bash
   cd REPOSITORY_FOLDER
   read -rs HOOKR_TOKEN
   curl --fail-with-body -X POST "https://HOOKR_ADDRESS/api/v1/subscriptions" \
     -H "Authorization: Bearer $HOOKR_TOKEN" \
     -H "Content-Type: application/json" \
     -d '{
       "source": "github",
       "eventTypePatterns": ["pull_request.*"],
       "destination": {"kind": "http", "settings": {"url": "https://orders.example.com/hooks"}},
       "signingSecretRefs": ["config:orders-2027"]
     }'
   ```

   PowerShell 7:

   ```powershell
   cd REPOSITORY_FOLDER
   $HookrToken = Read-Host "Access token" -MaskInput
   Invoke-RestMethod -Method Post -Uri "https://HOOKR_ADDRESS/api/v1/subscriptions" `
     -Headers @{ Authorization = "Bearer $HookrToken" } `
     -ContentType "application/json" `
     -Body '{
       "source": "github",
       "eventTypePatterns": ["pull_request.*"],
       "destination": {"kind": "http", "settings": {"url": "https://orders.example.com/hooks"}},
       "signingSecretRefs": ["config:orders-2027"]
     }'
   ```

HookR then sends each new event that matches, signed the [Standard Webhooks](https://www.standardwebhooks.com/) way. An event that arrived before the subscription isn't sent, unless you [replay it](#send-stored-events-again).

| Field | Required | Description |
| --- | --- | --- |
| `source` | Yes | A source in the configuration. |
| `eventTypePatterns` | Yes | At least one: an exact type such as `pull_request.opened`, everything below a name such as `pull_request.*`, or `*`. |
| `destination` | Yes | A `kind` and its `settings`: `http` with a `url`, `sqs` with an `arn` (and a `messageGroup` for a FIFO queue), `sns` with an `arn`, or `handler` with the `name` of a handler that your own host registers in code. |
| `signingSecretRefs` | For `http` | The name of one secret, or two while you replace it, each as `config:` and its name. Never the secret itself. |
| `attributeFilter` | No | CloudEvents attributes the event must carry, each with exactly this value. Default: none. |
| `maxAttempts` | No | Attempts before a delivery becomes a dead letter. Default: 10. |
| `maxAgeSeconds` | No | How long HookR keeps trying one delivery. Default: 86400, which is 24 hours. |
| `paused` | No | Whether its deliveries wait. Default: `false`. |

- **Change:** `PATCH /api/v1/subscriptions/{id}` with only the fields to replace. `{"paused": true}` pauses, and `{"paused": false}` resumes.
- **Read:** `GET /api/v1/subscriptions`, with `?source=` for one source, or `GET /api/v1/subscriptions/{id}`. These need `subscriptions:read`. A URL's path and query show as `***`, so send the whole URL when you change a destination.
- **Test:** `POST /api/v1/subscriptions/{id}/test` sends one event of the type `hookr.test` at once, paused or not. The answer says whether the destination accepted it, or the error code. It needs `subscriptions:write`, and nothing is stored or retried. The event reaches the real destination: a queue gets a real message, and a handler runs its real code. Each can tell a test by its type.
- **Delete:** `DELETE /api/v1/subscriptions/{id}`. It can't be undone, and the deliveries still waiting are cancelled.

> [!WARNING]
> Whoever holds `subscriptions:write` chooses where your events go: to any public HTTPS address, to the internal ones you allow, and to any SQS queue or SNS topic that HookR's AWS role can send to. Give the role `sqs:SendMessage`, `sqs:GetQueueUrl`, and `sns:Publish` on the exact queues and topics you use, never on `*`.

### Send stored events again

`POST /api/v1/replays` sends stored events again, for a subscriber that is new or that missed some. It needs `events:replay`. Send a dry run first: it returns the count and changes nothing.

```json
{
  "dryRun": true,
  "receivedFrom": "2027-01-01T00:00:00Z",
  "receivedTo": "2027-01-02T00:00:00Z",
  "subscriptionId": "3f0c6a52-5d0e-4c3b-9a53-0c7c1f6f2b11"
}
```

| Field | Required | Description |
| --- | --- | --- |
| `dryRun` | Yes | `true` counts. `false` queues the deliveries. |
| `receivedFrom`, `receivedTo` | Yes | When HookR received the events: from the first time, up to but not including the second. |
| `subscriptionId` | No | Send only to this subscription, and every event that it matches now, whether or not it got the event before. Without it, each event goes again to the subscriptions it already went to. |
| `source`, `type` | No | Only events from this source, or of exactly this type, such as `github.push`. |

Each delivery keeps its event's `webhook-id`, so a subscriber that already has the event can skip it. One call queues up to 10,000 deliveries. If more match, it queues none and answers `422` with the count, so use a shorter time range. A second call with the same body sends everything again.

### Keep subscriptions in a file

Instead of the API, a JSON file can hold every subscription, so you can review each change and keep its history. Set `HookR:Subscriptions:File` to the file's path. A relative path starts at the folder the host runs from, its content root.

```json
{
  "subscriptions": [
    {
      "id": "3f0c6a52-5d0e-4c3b-9a53-0c7c1f6f2b11",
      "source": "github",
      "eventTypePatterns": ["pull_request.*"],
      "destination": {"kind": "http", "settings": {"url": "https://orders.example.com/hooks"}},
      "signingSecretRefs": ["config:orders-2027"]
    }
  ]
}
```

Each entry has an `id`, a GUID that you choose and then keep, and the fields in the table above, with the same checks and defaults. HookR reads the file once, at startup, before it delivers or accepts anything:

- **A new or changed entry:** created or updated. An entry that matches what is stored is left alone.
- **A problem in the file:** HookR doesn't start, no stored subscription changes, and the error names each problem.
- **A subscription the file doesn't name:** paused, with a warning in the log. That includes the ones you created through the API. Its deliveries wait.
- **An entry with `"deleted": true`:** deleted, which can't be undone and cancels the deliveries still waiting. Its `id` can't be used again.

While the setting is there, the API still reads subscriptions and sends tests, but answers `409` to a request to create, change, or delete one. To pause a subscription, set `"paused": true` in the file and restart HookR.

### Planned for v0.1.0

- Read APIs for events, delivery attempts, dead letters, and stats, described in OpenAPI 3.1.
- More verifiers, including Twilio and SNS.
- AWS CDK stack in C#, deployed on demand with one-command teardown.

## Stack

.NET 10 LTS, nullable on, warnings as errors, CI on Linux and Windows.

## License

[MIT](LICENSE)
