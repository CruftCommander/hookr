# HookR

HookR (Hook Relay) is a generic, resilient webhook ingestion service for .NET. It verifies provider signatures, deduplicates and stores each event, maps it to a CloudEvents 1.0 envelope, and delivers it to HTTP, AWS SQS, AWS SNS, or in-process handlers with retries and dead letters.

> **Status:** planned. No code yet. Development starts December 21, 2026; v0.1.0 targets late March 2027.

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
