# 4. Tenant isolation: tenant id and database roles

## Context

The plan isolates tenants in the database, not only in code (plan, Decisions, Tenant isolation): every row carries a tenant id, and row-level security filters every read and write. A policy binds only a role that is subject to it. A table owner or a role with `BYPASSRLS` passes through, and the owner can drop the policy. So the service must not connect as the role that owns the tables.

Card M3b-01 sets up the tenant id and the roles. Card M3b-02 adds the PostgreSQL policies, and card M3b-03 proves two tenants cannot see each other. SQL Server row-level security is M21, in v0.2.0.

## Decision

### 1. Tenant id

Every table has a non-null `tenant_id` (`varchar(64)` / `nvarchar(64)`), and every unique index leads with it. The dedup index is `(tenant_id, source, dedup_key)`. Both already hold from the initial schema (ADR 0003), so M3b-01 adds no tenant migration. A test checks both providers' models, so a later table cannot leave it out. Primary keys stay `id` alone, because a version 7 GUID is unique across tenants.

### 2. PostgreSQL roles

| Role | Attributes | Owns | Grants | Used by |
| --- | --- | --- | --- | --- |
| `hookr_migrator` | `LOGIN BYPASSRLS`, no superuser, no `CREATEDB`, no `CREATEROLE` | Every HookR table and the migration history | `CONNECT`; `USAGE, CREATE` on schema `public` | The migration step only |
| `hookr_app` | `LOGIN NOBYPASSRLS NOINHERIT`, no superuser, no `CREATEDB`, no `CREATEROLE` | Nothing | `CONNECT`; `USAGE` on schema `public`; table grants below | The running service |

- `src/HookR.Storage.Postgres/Roles/create-roles.sql` creates both roles. A superuser runs it once per database, before the first migration. Running it again resets the passwords, which is how they rotate.
- Table grants live in the migrations, so they change with the schema. Migration `AppRoleGrants` grants:
  - `SELECT, INSERT` on `inbox_events`;
  - `SELECT, INSERT, UPDATE` on `outbox_deliveries`;
  - `SELECT, INSERT` on `card_data_rejections`.
  
  The app role has no `DELETE`, no DDL, and nothing on `__EFMigrationsHistory`. A later card that needs more (erasure needs `DELETE`) adds it in its own migration.
- `hookr_app` cannot run `SET row_security = off` to get past a policy. PostgreSQL then fails the query instead of skipping the policy.

### 3. Passwords

No password is in the repository. `create-roles.sql` reads `hookr.migrator_password` and `hookr.app_password` from session settings, which the operator sets from configuration (`PGOPTIONS` from environment variables locally, a secret store in a deployment). Tests generate both per run. The script reports a missing password by name and never echoes its value.

### 4. Where the tenant is set (supersedes part of ADR 0003, decision 1)

Each store sets the tenant at the start of its transaction on both providers, as card M3-03 built it. On PostgreSQL it uses `set_config('hookr.tenant_id', ..., true)`, and on SQL Server `sp_set_session_context`, not read-only. ADR 0003 named a SQL Server connection interceptor. A store-owned call cannot be skipped by a host that forgets to register the interceptor. The pool resets the session context before it reuses a connection, so a tenant cannot carry over. M21 may revisit this when SQL Server policies arrive.

## Status

Accepted. Merged by the agent under Jeff's ruling of December 13, 2026; Jeff reviews the design after it merges.

## Consequences

- Deployments run three steps in order: create-roles.sql (once, as a superuser), migrations as `hookr_migrator`, and the service as `hookr_app`. The deploy cards (CDK, compose) must keep the migrator's credentials away from the service.
- A managed PostgreSQL service may not let its admin grant `BYPASSRLS`. The CDK card must confirm the RDS path before v0.1.0 ships.
- SQL Server has no roles yet. M21 adds them with its policies.
