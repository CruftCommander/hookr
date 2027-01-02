# HookR

HookR (Hook Relay) is a generic, resilient webhook ingestion service for .NET. It verifies provider signatures, deduplicates each event, and stores it as a CloudEvents 1.0 envelope. Then it delivers the event to each subscriber, over HTTPS, to AWS SQS or SNS, or to a handler in the same process, with retries and dead letters.

> **Status:** in development, with no release yet. HookR receives, verifies, stores, and delivers webhooks today. There is no API to set up a subscription yet. See [Status](#status).

## Where HookR fits

HookR sits between the services that send you webhooks and the internal services that act on them. It verifies, stores, routes, and delivers each event. It never acts on what the event means.

The diagram shows the v0.1.0 design. All of it works today except replay from the admin API, which has no sign-in yet.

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
- **Destinations:** HTTPS with Standard Webhooks signing and a check against private addresses ([ADR 0009](docs/adr/0009-destination-address-check.md)), AWS SQS, standard AWS SNS topics, and in-process handlers. The SQS and SNS sinks are tested against fakes, not against AWS.

### Built and tested, but not open yet

- **Subscriptions:** HookR stores and follows them, but only code can create one until the admin API has routes for it.
- **Recovery routes:** replay of one event and bulk requeue of dead letters, under `/api/v1`. Every request gets `401` until admin sign-in exists.

### Planned for v0.1.0

- Admin sign-in for the `/api/v1` routes.
- An admin API for subscriptions: create, change, pause, and test.
- Read APIs for events, delivery attempts, dead letters, and stats, described in OpenAPI 3.1.
- More verifiers, including Twilio and SNS.
- AWS CDK stack in C#, deployed on demand with one-command teardown.

## Stack

.NET 10 LTS, nullable on, warnings as errors, CI on Linux and Windows.

## License

[MIT](LICENSE)
