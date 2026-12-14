# 5. Deduplication keys

## Context

Providers retry, so HookR must store each event once (plan, Request flow, step 3). Card M3c-02 names a key per scheme and adds a rule: GitHub and Shopify sign the body but neither a timestamp nor the delivery id header, so their body hash must also be a unique key. Otherwise, a captured body resent with a new delivery id would be stored and delivered again.

ADR 0003 has one unique index, on `(tenant_id, source, dedup_key)`. Its open question 1 left the second key to this card.

## Decision

### 1. Keys per scheme

| Scheme | Primary key | Second key |
| --- | --- | --- |
| `github` | `X-GitHub-Delivery` header | `sha256:` and the body hash |
| `shopify` | `X-Shopify-Webhook-Id` header | `sha256:` and the body hash |
| `stripe` | Top-level `id` in the body | None |
| `slack` | Top-level `event_id` in the body | None |
| `standard-webhooks` | `webhook-id` header, which the signature covers | None |
| `generic-hmac` | A configured `DedupHeader` or `DedupJsonPath`, or the body hash when neither is set | None |

`HookR.Core.Dedup` holds one `IDedupKeyExtractor` per scheme. Each `VerifierProvider` in `HookR.AspNetCore` creates its scheme's extractor, so a new scheme adds its own extractor and changes no existing code.

### 2. A missing id falls back to the body hash

If the provider id is missing, empty, longer than 200 characters, or holds a control character, the primary key is `sha256:` and the body hash. The request is already verified, so HookR stores it. Dropping a verified event because of its id's shape would lose data. One example is a Slack slash command, which has no `event_id`. A GitHub or Shopify event keeps its second key even when it falls back, so a later copy that does carry an id still matches.

### 3. Generic HMAC: the dedup header must be signed

The template signs only `{timestamp}` and `{body}`. The only header it covers is the timestamp header, and only when the template uses `{timestamp}`. Startup fails for any other `DedupHeader`. `DedupJsonPath` is always covered, because the body is signed. Setting both fails, and either setting on any other scheme fails.

JSON paths are `$` followed by `.name` segments, for example `$.data.id`. `JsonFieldPath` reads a string's value or a number's text. M3c-03's subject keys use the same type.

### 4. Storage: a nullable second key with a filtered unique index

Migration `SecondaryDedupKey` (both providers) is an expand step:

- It adds a nullable column, `secondary_dedup_key varchar(200)` (`nvarchar(200)` on SQL Server).
- It adds a unique index, `ux_inbox_events_dedup_secondary`, on `(tenant_id, source, secondary_dedup_key)`. The index is filtered to rows where the key is not null. SQL Server treats two nulls as equal in a unique index, so the filter is required there, and PostgreSQL gets the same filter for parity.
- A violation of either unique index rolls back the transaction, and the store reports `Duplicate`. The caller still returns `202`.

`InboxEvent` gains an init-only `SecondaryDedupKey`, so existing callers compile unchanged.

Rejected:

- **A unique index on `body_sha256` for every source.** Two different events can share a body. Examples are a Generic HMAC heartbeat, or Standard Webhooks messages with distinct ids and the same payload. Those would be dropped as duplicates.
- **A `dedup_keys` child table, with N keys per event.** It is more general, but it adds a second insert and a join to the hot path for a need that today is exactly one extra key.
- **A boolean column plus a partial index on `body_sha256`.** It works, but it ties the second key to the body hash forever. A text key can hold another signed id later.
- **Rejecting a verified request with no usable id.** It loses events the provider has already signed, and Slack slash commands would always fail.

## Status

Accepted. Merged by the agent under Jeff's ruling of December 13, 2026; Jeff reviews the design after it merges. Answers [ADR 0003](0003-storage-schema-and-data-access.md), open question 1, and adds a second unique index beside the dedup index that ADR 0003 describes.

## Consequences

- A GitHub or Shopify body is stored once per source, even when the provider sends the same body as two separate deliveries. GitHub's redeliver button resends the original delivery id and body, so it is a duplicate either way.
- A Generic HMAC source with no dedup setting stores identical bodies once. To keep repeated identical bodies, configure `DedupJsonPath`.
- Card M3c-04's rejection rows keep a single `dedup_key`. If support needs the second key there, that is an expand step.
