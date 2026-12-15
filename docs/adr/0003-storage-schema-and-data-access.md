# 3. Storage schema and data access

## Context

HookR stores every accepted webhook before it sends anything (plan, Request flow, step 4). A dispatcher then claims deliveries under a lease and fences completion with a claim token (step 5). v0.1.0 supports two databases with the same behavior: PostgreSQL by default and SQL Server as a second tested provider. Every row carries a tenant id, and row-level security applies on PostgreSQL in v0.1.0 and on SQL Server in v0.2.0 (plan, Decisions, Tenant isolation).

Once rows exist, the schema is hard to change, and cards M3-02 to M3-04 and M4 build on it. That makes this card a design-review gate. [`docs/schema.md`](../schema.md) gives the column-level detail. This ADR records the decisions and the questions it leaves open.

## Decision

### 1. Data access: EF Core, with raw SQL for the claim

Both providers use EF Core 10: `Npgsql.EntityFrameworkCore.PostgreSQL` and `Microsoft.EntityFrameworkCore.SqlServer`.

- **Why EF Core.** The plan's SQL Server row-level security design sets `SESSION_CONTEXT` from an EF Core connection interceptor every time a connection opens. Migrations (decision 3) come from the same model, so one model drives both providers.
- **Raw SQL where EF cannot express the query.** The claim needs `FOR UPDATE SKIP LOCKED` on PostgreSQL and `WITH (UPDLOCK, READPAST, ROWLOCK)` on SQL Server, and the bulkhead first locks the destination's `destination_health` row. Each provider's store writes that query by hand with `FromSql` or `ExecuteSql`, with parameters only, never string concatenation. The fenced completion is also one statement per provider: `UPDATE ... WHERE id = @id AND claim_token = @token`, followed by a check of the affected row count.
- **Tenant on every transaction.** Every query, reads included, runs in a transaction that first sets the tenant: `set_config('hookr.tenant_id', ..., true)` (the function form of `SET LOCAL`) on PostgreSQL, and `sp_set_session_context` (not read-only) from the interceptor on SQL Server. Each store gets the tenant from `ITenantDatabaseResolver`. The tenant id is never a parameter a caller passes in, so a caller cannot write a row for another tenant.

Rejected:

- **Dapper only.** It handles the claim queries well. But it would need a second migration tool and a hand-written SQL Server interceptor equivalent, and every insert would have to be written twice.
- **EF Core everywhere, including the claim.** EF Core has no `SKIP LOCKED` or `READPAST` support. Emulating them with optimistic concurrency makes many dispatchers retry the same rows instead of skipping them.
- **One table per provider schema with no shared model.** That would double the work for every later column, and the two providers would drift.

### 2. Tables

v0.1.0 creates three tables. They are listed here with their purpose, and [`docs/schema.md`](../schema.md) gives each column and its type on each provider.

| Table | Purpose | Created by |
| --- | --- | --- |
| `inbox_events` | One row per accepted webhook: the CloudEvents attributes, the envelope version, the dedup keys, and the raw body | M3-02, M3-03 |
| `outbox_deliveries` | One row per event per matching subscription: state, attempts, timing, lease, claim token, idempotency key | M3-02, M3-03 |
| `card_data_rejections` | One row per webhook refused because its body holds a card number; never the payload | M3-02, M3-03 (the M3c-04 ingest path writes it) |

`destination_health` (the circuit breaker and bulkhead, M4) and `subscriptions` (M5) are designed in `schema.md` so the claim query has a known shape. They are created by the cards that use them, each through its own expand migration.

These decisions hold across the tables:

- **Ids are version 7 GUIDs**, made in the application with `Guid.CreateVersion7()`. They are time-ordered, so PostgreSQL B-tree inserts stay at the right edge. SQL Server orders `uniqueidentifier` by its last bytes, so the primary key there is nonclustered, and the table clusters on `(tenant_id, received_at)` for the inbox and `(tenant_id, created_at)` for the outbox.
- **The tenant id is `varchar(64)`/`nvarchar(64)`**, for example `default`, and leads every index. That way each index is already partitioned by tenant, and the row-level security predicate is a prefix match.
- **Time is stored as `timestamptz` / `datetimeoffset(6)` in UTC.** Every lease, next-attempt, and maximum-age comparison uses the database clock (decision 4).
- **The delivery state is stored by name**, in `varchar(16)` with a `CHECK` constraint listing the seven states. Adding a state is an expand step (widen the check) that never renumbers stored rows.
- **Deduplication** uses a unique index on `(tenant_id, source, dedup_key)` in `inbox_events`. A second insert fails on it, and the store reports `Duplicate` and writes nothing. When a source opts into the body-hash fallback, its `dedup_key` is `sha256:` followed by the lowercase hex hash, and `body_sha256` is stored for every event either way.
- **The idempotency key at ingest is the inbox event id**, so every subscription sees the same key for the same event, and a redeliver-mode replay reuses it (plan, Request flow, step 5). A rebuild-mode replay derives a new key from the original key and the replay id.
- **There are no foreign keys from `outbox_deliveries` to `subscriptions` in v0.1.0**, because that table arrives in M5. M5 adds the foreign key as an expand step once the table exists. The outbox-to-inbox foreign key exists from the start.

### 3. Migrations: EF Core migrations, a separate step, expand and contract only

- Migrations are EF Core migrations, one set per provider, in `HookR.Storage.Postgres` and `HookR.Storage.SqlServer`.
- They run as a separate deploy step, before the new release starts, under a migration role. The application role never runs DDL.
- The migration role owns the tables and holds `BYPASSRLS` on PostgreSQL. The application role owns nothing and has no `BYPASSRLS`, so the policies bind it, and `FORCE ROW LEVEL SECURITY` binds the owner as well.
- Every change is expand and contract (plan, Patterns, item 4). A release only adds columns, tables, indexes, or wider checks. A later release removes what the previous one stopped using. That way the release before keeps running against the new schema, and a rollback of code never needs a rollback of the schema.
- Each migration applies cleanly to an empty database and does nothing on a second run (the M3-02 acceptance criterion).

Rejected:

- **Migrating at application startup.** With several instances starting at once, they race each other, and the application role would need DDL rights.
- **DbUp or another script runner.** It would mean a second source of truth beside the EF model, and it adds a dependency outside the allowlist.

### 4. Clock: the database clock for leases and retry timing

`lease_expires_at`, `next_attempt_at`, `created_at` on the outbox, and the circuit's `open_until` are all set and compared in SQL with the database's own clock: `now()` on PostgreSQL, and `SYSUTCDATETIME()` cast to `datetimeoffset` on SQL Server.

- The application passes durations, never instants. That is why `IOutboxStore.ClaimAsync` takes a lease `TimeSpan`, and `DeliveryOutcome` carries a `RetryAfter` duration.
- `received_at` and the CloudEvents `time` come from the application's `TimeProvider`, because they describe when HookR received the request, not when a lease ends.

Rejected: the application clock. Dispatchers on different hosts with skewed clocks would disagree on whether a lease has expired. Two dispatchers could then hold the same row, and the claim token would be the only thing between them and a double send.

### 5. Ports

The ports live in `HookR.Core.Storage` and reference no storage package. The `architecture` check proves that.

```csharp
public interface ITenantDatabaseResolver
{
    ValueTask<TenantDatabase> ResolveAsync(CancellationToken cancellationToken);
}
public sealed record TenantDatabase(string TenantId, string DatabaseName);   // a connection name, never a connection string

public interface IInboxStore
{
    // One transaction: the inbox row plus one Pending outbox row per subscription id; Duplicate writes nothing.
    Task<AcceptResult> AcceptAsync(InboxEvent inboxEvent, IReadOnlyList<Guid> subscriptionIds, CancellationToken cancellationToken);
}
public enum AcceptResult { Accepted, Duplicate }

public interface IOutboxStore
{
    Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken);
    Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken); // false: fenced out
}
public sealed record DeliveryOutcome(DeliveryState State, TimeSpan? RetryAfter, string? LastErrorCode);
```

`InboxEvent` and `OutboxDelivery` are the row shapes, described in `schema.md`. `DeliveryState` holds the seven states that card M4-01 names; this card adds only the enum, and M4-01 adds the transition table.

- `AcceptAsync` takes subscription ids rather than finished outbox rows. That way the store, not the caller, sets the starting state, the attempt count, the idempotency key, and the database-clock `next_attempt_at`.
- M4-02 implements `ClaimAsync` and `CompleteAsync`, and it may add the bulkhead and circuit parameters to `ClaimAsync` as an additive change.

Rejected:

- **A generic repository (`IRepository<T>`).** It hides the two queries that matter, the claim and the fenced completion, behind CRUD.
- **One `IStorage` port.** The ingest path would then depend on claim methods it never calls (interface segregation).

## Open questions

The plan does not settle these. Each is listed here rather than chosen, as the card asks, and each names the card where the question is next decided.

1. **The second dedup key.** The card lists "second dedup key for sources that sign no delivery id". This ADR stores `body_sha256` for every event and uses it as the dedup key only when a source opts in. If the intent was two unique indexes (provider id and body hash at once), that is an expand step in M3c-02 or M3c-04.
2. **Card rejection `event_id`.** This design reads it as the provider's event id where one exists, which the request may not carry. It is stored nullable, beside the dedup key. Settle in M3c-04.
3. **What identifies a destination** for the circuit breaker and the bulkhead: the subscription, the destination URL or queue ARN, or the host. `schema.md` keys `destination_health` on a `destination_key` text column, and M4 decides what fills it.
4. **The bulkhead cap.** Is it set per destination in `destination_health`, or per subscription? Decide in M4.
5. **Erasure.** Does an erased event keep its inbox row with the payload removed, or lose the row? `payload` is `NOT NULL` now; M7 makes it nullable through an expand step if erasure keeps the row.
6. **The subscription's outbound signing secret** (`rotate-secret`). How it is stored (encrypted column, or a reference to AWS Secrets Manager) is a security control, decided with M5, not here.
7. **Retention.** The retention purge moved to v0.2.0. Partitioning by `received_at` is not part of v0.1.0.

## Status

Accepted. Merged by the agent under Jeff's ruling of December 13, 2026; Jeff reviews the design after it merges. Where the SQL Server tenant is set is superseded by [ADR 0004](0004-tenant-isolation.md), decision 4. Open question 1 is answered by [ADR 0005](0005-deduplication-keys.md), open question 2 by [ADR 0006](0006-envelope-and-erasure-index.md), and open questions 3 and 4 in [schema.md](../schema.md#destination_health-m4) (cards M4-04 and M4-05: in M4 a destination is its subscription, and the cap is per destination on `destination_health.max_concurrency`).

## Consequences

- M3-02 and M3-03 build the same three tables from one EF model, and one set of contract tests runs on both providers.
- The claim and completion queries are hand-written per provider, so each gets an integration test against a real database (Testcontainers). Raw SQL is limited to those statements and the tenant setting.
- Every later schema change is an additive migration, followed by a removal in a later release. A card that needs to drop or rename a column splits into two cards.
- Answering the open questions above may add columns. None of them changes a column defined here.
