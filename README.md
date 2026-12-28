# HookR

HookR (Hook Relay) is a generic, resilient webhook ingestion service for .NET. It verifies provider signatures, deduplicates each event, and stores it as a CloudEvents 1.0 envelope. Delivery to HTTP, AWS SQS, AWS SNS, and in-process handlers, with retries and dead letters, is planned for v0.1.0.

> **Status:** in development, with no release yet. HookR receives, verifies, and stores webhooks today. It does not deliver them yet. See [Status](#status).

## Where HookR fits

HookR sits between the services that send you webhooks and the internal services that act on them. In the v0.1.0 design, it verifies, stores, routes, and delivers each event. It never acts on what the event means.

The diagram shows that design. The verify and persist steps work today; route and deliver are not connected yet.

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

### Built and tested, but not connected yet

- **Delivery engine:** leased claims, retries with backoff and `Retry-After`, dead letters, a circuit breaker, and a concurrency limit per destination. No sink exists yet, so `HookR.Host` does not start it.
- **Recovery routes:** replay of one event and bulk requeue of dead letters, under `/api/v1`. Every request gets `401` until admin sign-in exists.

### Planned for v0.1.0

- Subscriptions and routing, so a stored event reaches the destinations that want it.
- Sinks: HTTP with Standard Webhooks signing and an SSRF check, AWS SQS, AWS SNS, and in-process handlers.
- Admin sign-in for the `/api/v1` routes.
- Read APIs for events, delivery attempts, dead letters, and stats, described in OpenAPI 3.1.
- More verifiers, including Twilio and SNS.
- AWS CDK stack in C#, deployed on demand with one-command teardown.

## Stack

.NET 10 LTS, nullable on, warnings as errors, CI on Linux and Windows.

## License

[MIT](LICENSE)
