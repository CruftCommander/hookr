# Database schema

This page describes HookR's tables on both supported databases. [ADR 0003](adr/0003-storage-schema-and-data-access.md) records why the schema looks like this and lists the questions it leaves open.

Conventions:

- Every table has a `tenant_id`, and every index starts with it, except the one that backs the outbox's foreign key.
- Row-level security filters on `tenant_id`, for reads and for writes. PostgreSQL enforces it in v0.1.0; SQL Server enforces it in v0.2.0.
- Times are UTC.
- Ids are version 7 GUIDs made by the application.
- Changes are expand and contract only: a column is added in one release and removed in a later one.

## `inbox_events`

One row per accepted webhook. Written once at ingest and never updated in v0.1.0.

| Column | PostgreSQL | SQL Server | Null | Purpose |
| --- | --- | --- | --- | --- |
| `id` | `uuid` | `uniqueidentifier` | No | Primary key; also the CloudEvents `id` and the idempotency key of the event's deliveries |
| `tenant_id` | `varchar(64)` | `nvarchar(64)` | No | Tenant; set from `ITenantDatabaseResolver`, filtered by row-level security |
| `source` | `varchar(100)` | `nvarchar(100)` | No | Configured source name from `POST /hooks/{source}`; also the CloudEvents `source` suffix |
| `dedup_key` | `varchar(200)` | `nvarchar(200)` | No | Provider event id (for example `X-GitHub-Delivery`), or `sha256:` and the body hash when the request carries no usable id ([ADR 0005](adr/0005-deduplication-keys.md)) |
| `secondary_dedup_key` | `varchar(200)` | `nvarchar(200)` | Yes | A second unique key: `sha256:` and the body hash for GitHub and Shopify, whose signature does not cover the delivery id; null for other sources |
| `body_sha256` | `bytea` (32 bytes) | `binary(32)` | No | SHA-256 of the raw body, stored for every event |
| `received_at` | `timestamptz` | `datetimeoffset(6)` | No | When HookR accepted the request (application `TimeProvider`) |
| `envelope_version` | `integer` | `int` | No | Envelope schema version the row was written with, so an old event still replays |
| `ce_type` | `varchar(200)` | `nvarchar(200)` | No | CloudEvents `type`, matched by subscription event-type patterns |
| `ce_subject` | `varchar(500)` | `nvarchar(500)` | Yes | CloudEvents `subject`, when the provider names one |
| `ce_time` | `timestamptz` | `datetimeoffset(6)` | No | CloudEvents `time`: the provider's event time, or `received_at` when it sends none |
| `ce_datacontenttype` | `varchar(100)` | `nvarchar(100)` | No | CloudEvents `datacontenttype`, the request's media type |
| `ce_extensions` | `jsonb` | `nvarchar(max)` (JSON) | No | CloudEvents extension attributes, for example `traceparent`; `{}` when none |
| `payload` | `bytea` | `varbinary(max)` | No | Raw request body, byte for byte; never transformed |

Indexes:

| Index | Columns | Kind |
| --- | --- | --- |
| Primary key | `id` | PostgreSQL: B-tree; SQL Server: nonclustered |
| `ux_inbox_events_dedup` | `tenant_id`, `source`, `dedup_key` | Unique; a duplicate insert fails here and the store returns `Duplicate` |
| `ux_inbox_events_dedup_secondary` | `tenant_id`, `source`, `secondary_dedup_key` where `secondary_dedup_key` is not null | Unique, filtered; a duplicate fails here too, and the store returns `Duplicate` |
| `ix_inbox_events_received` | `tenant_id`, `received_at` | SQL Server: the clustered index; serves the events search by time range |
| `ix_inbox_events_type` | `tenant_id`, `source`, `ce_type`, `received_at` | Events search and replay by filter |

## `outbox_deliveries`

One row per event per matching subscription, plus one row per event per replay. This is the dispatcher's work queue.

| Column | PostgreSQL | SQL Server | Null | Purpose |
| --- | --- | --- | --- | --- |
| `id` | `uuid` | `uniqueidentifier` | No | Primary key |
| `tenant_id` | `varchar(64)` | `nvarchar(64)` | No | Tenant; row-level security |
| `inbox_event_id` | `uuid` | `uniqueidentifier` | No | The event delivered; foreign key to `inbox_events.id` |
| `subscription_id` | `uuid` | `uniqueidentifier` | No | The subscription that matched; foreign key to `subscriptions.id` |
| `state` | `varchar(16)` | `varchar(16)` | No | `Pending`, `Leased`, `Delivered`, `Retrying`, `DeadLettered`, `Cancelled`, or `Erased`; a `CHECK` constraint lists them |
| `attempt_count` | `integer` | `int` | No | Attempts made; each claim adds one before the attempt runs |
| `next_attempt_at` | `timestamptz` | `datetimeoffset(6)` | No | Earliest claim time (database clock); a `Retry-After` value or the backoff lands here |
| `lease_expires_at` | `timestamptz` | `datetimeoffset(6)` | Yes | End of the current lease (database clock); null unless `Leased` |
| `claim_token` | `uuid` | `uniqueidentifier` | Yes | Fencing token of the current claim; completion must present it. Cancellation replaces it so a running attempt cannot complete |
| `idempotency_key` | `varchar(200)` | `nvarchar(200)` | No | Sent with every attempt: the event id at ingest and in a redeliver-mode replay, a derived key in a rebuild-mode replay |
| `replay_id` | `uuid` | `uniqueidentifier` | Yes | The replay that created the row; null at ingest |
| `created_at` | `timestamptz` | `datetimeoffset(6)` | No | When the row was written (database clock); the retry policy's maximum age counts from here until the row is requeued |
| `requeued_at` | `timestamptz` | `datetimeoffset(6)` | Yes | When the row was last requeued from dead letters (database clock); null if never. When set, the maximum age counts from here |
| `updated_at` | `timestamptz` | `datetimeoffset(6)` | No | Last state change (database clock); for the live board and support |
| `last_error_code` | `varchar(64)` | `varchar(64)` | Yes | Short code of the last failure, such as `http_503` or `timeout`; never a response body |

Indexes:

| Index | Columns | Kind |
| --- | --- | --- |
| Primary key | `id` | PostgreSQL: B-tree; SQL Server: nonclustered |
| `ix_outbox_deliveries_due` | `tenant_id`, `next_attempt_at` where `state` in (`Pending`, `Retrying`) | Partial (PostgreSQL) or filtered (SQL Server); the claim scans this |
| `ix_outbox_deliveries_leased` | `tenant_id`, `lease_expires_at` where `state` = `Leased` | Partial or filtered; finds expired leases to reclaim and counts unexpired leases for the bulkhead |
| `ix_outbox_deliveries_event` | `tenant_id`, `inbox_event_id` | One event's deliveries (`GET /api/v1/events/{id}`) |
| `ix_outbox_deliveries_inbox_event_fk` | `inbox_event_id` | Backs the foreign key, so deleting an inbox row (erasure, retention) never scans the outbox |
| `ix_outbox_deliveries_subscription_state` | `tenant_id`, `subscription_id`, `state` | Dead letters, cancellation on subscription delete, replay by subscription |
| `ix_outbox_deliveries_created` | `tenant_id`, `created_at` | SQL Server: the clustered index |

How the columns serve the request flow, the state machine, and fencing:

- **Claim** (step 5): rows `Pending` or `Retrying` with `next_attempt_at <= now()`, or `Leased` with `lease_expires_at <= now()`, skipping locked rows. Each claimed row becomes `Leased`, with `lease_expires_at = now() + lease`, a new `claim_token`, and `attempt_count + 1`.
- **Fencing**: completion updates `WHERE id = @id AND state = 'Leased' AND claim_token = @token AND lease_expires_at > now()`. An update of zero rows means the lease was lost or expired, and the dispatcher discards its result.
- **Retry timing** (step 6): `next_attempt_at = now() + delay`, where the delay is the backoff or `Retry-After`. Jitter on rows released when a circuit closes also lands here.
- **Maximum age**: a row whose `requeued_at`, or `created_at` if it was never requeued, is older than its subscription's maximum age dead-letters at its next check.
- **Dead letter and requeue** (step 7): `DeadLettered` rows return to `Pending`, due now, with `attempt_count = 0` and `requeued_at` set, keeping `idempotency_key`. The new `requeued_at` gives the row a fresh maximum age, so a row dead-lettered by an outage can be rescued.
- **Replay**: a new row with `replay_id` set and the same or a derived `idempotency_key`.

## `card_data_rejections`

One row per webhook refused because its body holds a card number. The payload is never stored, and neither are the matched digits.

| Column | PostgreSQL | SQL Server | Null | Purpose |
| --- | --- | --- | --- | --- |
| `id` | `uuid` | `uniqueidentifier` | No | Primary key |
| `tenant_id` | `varchar(64)` | `nvarchar(64)` | No | Tenant; row-level security |
| `source` | `varchar(100)` | `nvarchar(100)` | No | Configured source name |
| `event_id` | `varchar(200)` | `nvarchar(200)` | Yes | Provider event id when the request carries one; null when the dedup key is the body hash ([ADR 0006](adr/0006-envelope-and-erasure-index.md)) |
| `dedup_key` | `varchar(200)` | `nvarchar(200)` | No | The dedup key the event would have had, so the support team can find the provider's resend |
| `matched_field_path` | `varchar(500)` | `nvarchar(500)` | No | JSON path of the first match, for example `$.order.note`; used to add a per-source exclusion for a false positive |
| `reason_code` | `varchar(32)` | `varchar(32)` | No | Why it was refused, for example `card_number` |
| `rejected_at` | `timestamptz` | `datetimeoffset(6)` | No | When HookR refused it (application `TimeProvider`) |

Index: `ix_card_data_rejections_at` on `tenant_id`, `rejected_at`.

## `subject_keys`

The erasure index ([ADR 0006](adr/0006-envelope-and-erasure-index.md)): one row per distinct subject key per event, written in the inbox transaction. It holds an HMAC, never the subject key.

| Column | PostgreSQL | SQL Server | Null | Purpose |
| --- | --- | --- | --- | --- |
| `id` | `uuid` | `uniqueidentifier` | No | Primary key |
| `tenant_id` | `varchar(64)` | `nvarchar(64)` | No | Tenant; row-level security |
| `inbox_event_id` | `uuid` | `uniqueidentifier` | No | The event; foreign key to `inbox_events.id` |
| `key_hmac` | `bytea` (32 bytes) | `binary(32)` | No | HMAC-SHA256 of the subject key's UTF-8 bytes |
| `key_version` | `integer` | `int` | No | The HMAC key version used, so erasure can match under every version still in use |
| `created_at` | `timestamptz` | `datetimeoffset(6)` | No | When the row was written (database clock) |

| Index | Columns | Kind |
| --- | --- | --- |
| Primary key | `id` | PostgreSQL: B-tree; SQL Server: nonclustered |
| `ix_subject_keys_hmac` | `tenant_id`, `key_hmac` | The erasure lookup |
| `ix_subject_keys_inbox_event_fk` | `inbox_event_id` | Backs the foreign key |
| `ix_subject_keys_created` | `tenant_id`, `created_at` | SQL Server only: the clustered index |

## `destination_health` (M4)

One row per destination: the circuit breaker (plan, Request flow, step 6) and the bulkhead (Patterns, item 2).

| Column | PostgreSQL | SQL Server | Null | Purpose |
| --- | --- | --- | --- | --- |
| `tenant_id` | `varchar(64)` | `nvarchar(64)` | No | Tenant; part of the primary key |
| `destination_key` | `varchar(500)` | `nvarchar(500)` | No | What identifies a destination (ADR 0003, open question 3); part of the primary key |
| `circuit_state` | `varchar(16)` | `varchar(16)` | No | `Closed`, `Open`, or `HalfOpen` |
| `open_until` | `timestamptz` | `datetimeoffset(6)` | Yes | When an open circuit may admit a probe (database clock) |
| `generation` | `bigint` | `bigint` | No | Increments on every state change; an outcome counts only if it carries the current generation |
| `probe_lease_expires_at` | `timestamptz` | `datetimeoffset(6)` | Yes | The half-open probe's lease; other dispatchers skip the destination until it ends or reports |
| `window_started_at` | `timestamptz` | `datetimeoffset(6)` | No | Start of the current outcome window |
| `window_successes` | `integer` | `int` | No | Successes in the window |
| `window_failures` | `integer` | `int` | No | Failures in the window |
| `max_concurrency` | `integer` | `int` | Yes | The bulkhead cap; null means the configured default (ADR 0003, open question 4) |

`destination_key` says which destination a subscription sends to, so subscriptions with the same key share one circuit and one cap (card P-16). Each kind of destination has its own form:

| Kind | `destination_key` | Left out |
| --- | --- | --- |
| `http` | The scheme, the host, the port when it isn't 443, and the path, such as `https://orders.example.com/hooks` | The query, because it can hold a token |
| `sqs`, `sns` | The queue's or the topic's ARN | The message group |
| `handler` | `handler:` and the handler's name | Nothing |

- A key longer than 500 characters is stored as `sha256:` and its hash.
- A subscription saved before card P-16 keeps its own id as the key, and so its own circuit, until it is saved again. No claim reads a row here whose key no subscription has.
- PostgreSQL compares keys exactly. SQL Server uses the database's collation, which by default ignores case, so two paths that differ only in case share a circuit there.
- When a subscription moves to another destination, its waiting deliveries follow it at once. An attempt that is already running still reports to the destination it was claimed for, and its lease counts toward the new destination's cap, which a few attempts can pass for a moment right after a move.

The SQL Server key is nonclustered, because 64 plus 500 characters can pass the 900-byte clustered key limit, and the table clusters on `tenant_id`.

The bulkhead (card M4-05) caps each destination's unexpired leases at `max_concurrency`, or at `HookR:Dispatcher:MaxConcurrencyPerDestination` (default 10) when it is null. The claim creates the destination's row if missing and locks it (`FOR UPDATE`, or `UPDLOCK` without `READPAST`) before it counts leases and claims rows, waiting for any claim, report, or probe that holds it, so claims for one destination are serialized and the cap holds across instances. Claims take these locks in key order (on SQL Server, the order of the database's own collation), and half-open probes are taken last with skip-locked locks that never wait, so no lock holder waits on a claim and claims cannot deadlock. The lease count runs in its own statement after the lock, so it sees the leases of the claim whose commit released the lock.

## `subscriptions`

One row per subscription (card P-05). [ADR 0008](adr/0008-subscriptions-routing-and-destinations.md) says how the patterns, the filter, and the destination work.

| Column | PostgreSQL | SQL Server | Null | Purpose |
| --- | --- | --- | --- | --- |
| `id` | `uuid` | `uniqueidentifier` | No | Primary key |
| `tenant_id` | `varchar(64)` | `nvarchar(64)` | No | Tenant; row-level security |
| `source` | `varchar(100)` | `nvarchar(100)` | No | The source it listens to |
| `event_type_patterns` | `jsonb` | `nvarchar(max)` (JSON) | No | At least one pattern, such as `pull_request.*`, matched against `ce_type` after its `{source}.` prefix |
| `attribute_filter` | `jsonb` | `nvarchar(max)` (JSON) | Yes | Attribute names and exact values, such as `{"datacontenttype": "application/json"}`; null when there is no filter |
| `destination` | `jsonb` | `nvarchar(max)` (JSON) | No | Sink kind and its settings as JSON (URL, queue ARN), never a secret; read at each attempt, so a change applies to the next attempt |
| `destination_key` | `varchar(500)` | `nvarchar(500)` | No | Links to [`destination_health`](#destination_health-m4), which says what it holds; set from `destination` at each save, and never shown by the admin API |
| `max_attempts` | `integer` | `int` | No | Retry policy: attempts before dead-lettering |
| `max_age` | `interval` | `bigint` (seconds) | No | Retry policy: default 24 hours |
| `paused` | `boolean` | `bit` | No | Paused rows stay unclaimed without spending attempts |
| `signing_secret_refs` | `jsonb` | `nvarchar(max)` (JSON) | Yes | Names of the outbound signing secrets, as JSON, never a secret; null when there are none |
| `deleted_at` | `timestamptz` | `datetimeoffset(6)` | Yes | Soft delete (database clock); the row stays because past deliveries refer to it |
| `created_at`, `updated_at` | `timestamptz` | `datetimeoffset(6)` | No | Audit (application `TimeProvider`) |

| Index | Columns | Kind |
| --- | --- | --- |
| Primary key | `id` | PostgreSQL: B-tree; SQL Server: clustered, because the table stays small |
| `ix_subscriptions_source` | `tenant_id`, `source` where `deleted_at` is null | Partial (PostgreSQL) or filtered (SQL Server); ingest reads it once per event |

Deleting a subscription is one transaction. It locks the destination's `destination_health` row first, as every claim and circuit report does, then the subscription. If the subscription moved to another destination before that second lock, the transaction ends and starts again with the new destination, because holding two of those rows out of key order could deadlock with a claim. It moves the subscription's `Pending`, `Leased`, `Retrying`, and `DeadLettered` rows to `Cancelled`, each with a new `claim_token`, so a running attempt cannot complete. Then it sets `deleted_at`. The row is never removed, so the outbox's foreign key needs no index of its own.

The outbound signing secret is never stored here. For v0.1.0 `signing_secret_refs` holds only names, and the values come from configuration ([ADR 0008](adr/0008-subscriptions-routing-and-destinations.md), decision 6).

## Roles

PostgreSQL only in v0.1.0; [ADR 0004](adr/0004-tenant-isolation.md) has the reasons.

| Role | Owns | May do |
| --- | --- | --- |
| `hookr_migrator` | Every table and `__EFMigrationsHistory` | Runs migrations; has `BYPASSRLS` |
| `hookr_app` | Nothing | `SELECT, INSERT` on `inbox_events`, `card_data_rejections`, and `subject_keys`; `SELECT, INSERT, UPDATE` on `outbox_deliveries`, `destination_health`, and `subscriptions`; no `DELETE`, no DDL, no `BYPASSRLS` |

`src/HookR.Storage.Postgres/Roles/create-roles.sql` creates both roles; migration `AppRoleGrants` grants the table rights, and each later table's migration grants its own (`SubjectKeys`, `DestinationHealth`, `Subscriptions`).

## Diagram

```mermaid
erDiagram
    inbox_events ||--o{ outbox_deliveries : "delivered as"
    inbox_events ||--o{ subject_keys : "erasure index"
    subscriptions ||--o{ outbox_deliveries : "matched by"
    subscriptions }o--|| destination_health : "sends to"
    inbox_events {
        uuid id PK
        text tenant_id
        text source
        text dedup_key
        bytea payload
    }
    outbox_deliveries {
        uuid id PK
        uuid inbox_event_id FK
        uuid subscription_id FK
        varchar state
        uuid claim_token
    }
    subject_keys {
        uuid id PK
        uuid inbox_event_id FK
        bytea key_hmac
        int key_version
    }
    card_data_rejections {
        uuid id PK
        text source
        text matched_field_path
    }
```
