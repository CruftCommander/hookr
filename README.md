# HookR

HookR (Hook Relay) is a generic, resilient webhook ingestion service for .NET. It verifies provider signatures, deduplicates and stores each event, maps it to a CloudEvents 1.0 envelope, and delivers it to HTTP, AWS SQS, AWS SNS, or in-process handlers with retries and dead letters.

> **Status:** planned. No code yet. Development starts December 21, 2026; v0.1.0 targets late March 2027.

## Where HookR fits

HookR sits between the services that send you webhooks and the internal services that act on them. It verifies, stores, routes, and delivers each event. It never acts on what the event means.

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

Arrives in v0.1.0.

## Architecture

Arrives in v0.1.0.

## Guarantees and non-goals

Arrives in v0.1.0.

## Status

Arrives in v0.1.0.

## Planned for v0.1.0

- One ingest route per source with signature verification (Shopify, GitHub, Stripe, Standard Webhooks, Slack, Twilio, SNS, and others), size limits, and a fast acknowledgment.
- Deduplication on the provider's event id, with a unique index so a duplicate is a no-op.
- PostgreSQL by default, SQL Server as a second tested provider, both run in CI through Testcontainers.
- Sinks: HTTP with Standard Webhooks signing and an SSRF check, AWS SQS, AWS SNS, and in-process handlers.
- Read APIs for events, delivery attempts, dead letters, and stats, described in OpenAPI 3.1.
- AWS CDK stack in C#, deployed on demand with one-command teardown.

## Stack

.NET 10 LTS, nullable on, warnings as errors, CI on Linux and Windows.

## License

[MIT](LICENSE)
