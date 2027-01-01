# 6. Envelope mapping, erasure index, and card-data rejections

## Context

Card M3c-03 turns each accepted request into a CloudEvents 1.0 envelope, refuses bodies that hold card numbers, stores subject keys for erasure, and makes errors other than the uniform `401` into Problem Details. Several choices that later cards depend on are not spelled out in the card or the plan, so they are recorded here:

- the event type per provider, which routing (M5) matches on;
- the event time;
- the erasure index's shape, which erasure (M7) reads;
- the configuration format.

Jeff was asked on December 13, 2026, whether to build on these defaults. They stand until he rules.

## Decision

### 1. Envelope

HookR owns `CloudEventEnvelope` in `HookR.Core.Envelope` (Jeff's decision, December 13, 2026). `CloudNative.CloudEvents` appears only in test projects, and an architecture rule fails any shipped assembly that uses it. The attributes are:

| Attribute | Value |
| --- | --- |
| `id` | HookR's version 7 GUID |
| `source` | `/hooks/{source}` |
| `type` | `{source}.{provider event type}`, or `{source}.webhook` when the provider names none, the name holds whitespace or a control character, or the type would pass 200 characters |
| `time` | The provider's event time when it sends one; otherwise the receive time |
| `datacontenttype` | The request's media type, or `application/octet-stream` |
| `traceparent` | The ingest request's W3C trace context, when a trace is active |
| `resourceversion` | The value at the source's `ResourceVersionJsonPath`, when one is set |

The raw body is stored byte for byte. `ToJson()` writes the structured JSON format. A JSON body is written as `data`. Any other body is written as `data_base64`, including a JSON body that starts with a byte order mark. Each row records `CloudEventEnvelope.SchemaVersion`, which is 1.

### 2. Provider event type and time

| Scheme | Type | Time |
| --- | --- | --- |
| `github` | `X-GitHub-Event`, plus `.` and the body's `action` when present (`pull_request.opened`) | None; GitHub sends no event time |
| `shopify` | `X-Shopify-Topic`, with `/` written as `.` (`orders.create`) | `X-Shopify-Triggered-At` |
| `stripe` | Body `type` | Body `created` (Unix seconds) |
| `slack` | Body `event.type`, else body `type` | Body `event_time` (Unix seconds) |
| `standard-webhooks` | Body `type` | Body `timestamp` (ISO 8601) |
| `generic-hmac` | `EventTypeHeader` or `EventTypeJsonPath`, when configured | None |

A source can set `ResourceVersionJsonPath` on any scheme. The provider fields that hold a resource version vary by event type, so HookR does not guess them.

### 3. Card-number hook

The detector runs after verification and dedup-key extraction, before anything is written. On a match, HookR stores no payload and writes one `card_data_rejections` row. It increments the `hookr.card_data_rejections` counter on the `HookR` meter, logs the source, the field path, and the rejection id, and returns `202`. The row's `event_id` is the provider id, or null when the primary dedup key is the body hash, which answers ADR 0003, open question 2. Each source can list `CardDetectionExcludedPaths`, written exactly as a rejection reports them.

### 4. Erasure index

A new table, `subject_keys`, is created on both providers and written in the inbox transaction. Its columns:

- `id`, `tenant_id`, `inbox_event_id` (a foreign key, restrict);
- `key_hmac` (32 bytes), `key_version`, `created_at`.

Its indexes are `(tenant_id, key_hmac)` for the erasure lookup, and `inbox_event_id` to back the foreign key. On PostgreSQL it gets the same row-level security policy as every other table, and `hookr_app` gets `SELECT, INSERT` on it.

Each source can list `SubjectKeyPaths`, which are JSON field paths. Each value found is hashed once per event with HMAC-SHA256 over its exact UTF-8 bytes, with no normalization. The current key version is recorded on each row. Keys come from configuration:

- `HookR:SubjectKeys:Keys:{version}` holds a base64 key of at least 32 bytes.
- `HookR:SubjectKeys:CurrentVersion` names the version new rows use.

Startup fails if any source sets paths without a usable current key. Error messages name a version, never a value. Moving the keys to a secret store is M7, as the card says.

### 5. Problem Details

`AddHookRIngest` registers `AddProblemDetails()`. A body over the cap gets a `413` Problem Details response. The host calls `UseExceptionHandler()`, so an unhandled error is a `500` Problem Details response with no exception text. The uniform `401` stays empty.

Rejected:

- **Guessing a resource version per provider.** For example, Stripe's `data.object.updated` exists on some objects and not others.
- **Normalizing subject keys** (lower-casing emails, for example). Normalization is a business rule, and the erasure request names the exact value instead.
- **Plaintext or encrypted subject keys.** The plan requires an HMAC, so that a dump of the index reveals no subject.
- **Rejecting a request whose type cannot be stored.** Every verified event is stored, and its type falls back to `webhook`.

## Status

Accepted. Jeff confirmed the event type names on December 29, 2026, and [ADR 0008](0008-subscriptions-routing-and-destinations.md) matches on them. Answers [ADR 0003](0003-storage-schema-and-data-access.md), open question 2.

## Consequences

- Routing patterns (M5) match on `{provider type}` after the source prefix. For example, `github:pull_request.*` matches `github.pull_request.opened`.
- An erasure request must send the value exactly as the provider sent it.
- A retired key version must stay configured until no stored row uses it. M7 adds retirement.
- The JSON body is parsed once for each reader: dedup, metadata, subject keys, the resource version, and the card detector. That is acceptable under the 1 MiB default cap. A shared parse is a possible later optimization.
