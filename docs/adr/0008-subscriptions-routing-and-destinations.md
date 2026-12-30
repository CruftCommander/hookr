# 8. Subscriptions, routing, and destinations

## Context

HookR stores events and can claim and retry deliveries, but nothing decides which events go where. `IngestEndpoint` passes an empty list of subscriptions to `AcceptAsync`, so no event gets an outbox row, and no `IDeliverySink` exists.

A subscription is the missing piece: it names a source, the events it wants from that source, and a destination. Saved subscriptions depend on the names and shapes below, so changing them later means rewriting stored rows. That makes this a design-review gate. This record adds types to `HookR.Core` and no behavior: the table, the matcher, the router, and the sinks each come with their own card.

It builds on the event type names in [ADR 0006](0006-envelope-and-erasure-index.md), section 2, and on the `subscriptions` table in [`docs/schema.md`](../schema.md#subscriptions-m5).

## Decision

An event moves from ingest to a sink like this:

```mermaid
flowchart LR
    ingest["Ingest"] -->|"source name"| reader["ISubscriptionReader"]
    reader -->|"the source's subscriptions"| match["Match type and attributes"]
    match -->|"matching ids"| accept["AcceptAsync:<br/>inbox row and outbox rows"]
    accept -->|"claimed row"| dispatcher["Dispatcher<br/>(unchanged)"]
    dispatcher -->|"IDeliverySink.DeliverAsync"| router["Destination router"]
    router -->|"claimed row"| content["IDeliveryContentReader"]
    content -->|"DestinationMessage"| router
    router -->|"message, by kind"| sink["IDestinationSink"]
```

### 1. Event type patterns

A subscription has a source and at least one pattern. It wants an event when the source is the same and any pattern matches the event type.

A pattern is matched against the part of the type after the `{source}.` prefix, by exact case:

| Pattern | Matches | Example on a `github` or `stripe` source |
| --- | --- | --- |
| `pull_request.opened` | That type only | `github.pull_request.opened` |
| `customer.*` | Anything below `customer.`, at any depth, but not `customer` itself | `stripe.customer.created` and `stripe.customer.subscription.created` |
| `*` | Every type from the source, including `webhook`, the fallback for an event the provider does not name | `github.push` |

A `*` anywhere else, such as `*.created`, `customer.*.created`, or `pull*`, is invalid. So is an empty pattern, or one with whitespace or a control character, because no stored type can hold them.

Rejected:

- **Patterns over the whole type** (`github.pull_request.*`). The subscription already has a source, so the name would be stored twice and the two could disagree. ADR 0006 writes `github:pull_request.*` for a source and a pattern together; they are two separate fields.
- **`*` for one level only,** with a second symbol for any depth. Stripe has both `customer.created` and `customer.subscription.created`, so `customer.*` would leave out half of what a reader expects, with no error.
- **Regular expressions or general globs.** They are harder to check when a subscription is saved, and a badly written one can slow the request path.

### 2. Attribute filter

A filter is a set of attribute names, each with one value. Every entry must match, by exact equality. A name is `datacontenttype` or an extension name such as `resourceversion`. An event that lacks the attribute does not match. An empty filter matches everything, and it is stored as null.

The other CloudEvents attributes are not filter names. `type` and `source` have their own fields, `id` and `time` differ for each event, and no reader sets `subject`.

Rejected:

- **Prefix, list, or numeric comparison.** Nothing needs them yet, and each can be added later without changing what a stored filter means.
- **Filtering on fields inside the payload.** That moves toward acting on what an event means, which HookR never does.

### 3. Matching at ingest

Matching runs on the request path, after the card-number check and before `AcceptAsync`. It takes one read, `ISubscriptionReader.ListAsync(source)`, on an index of `tenant_id` and `source`. There is no cache. The matching ids go to `AcceptAsync`, which already writes the event and one outbox row for each id in one transaction.

- A paused subscription still matches. Its rows wait until it is resumed.
- A deleted subscription never matches.
- An event stored before a subscription exists is never sent to it. A replay does not send it either, because a replay goes only to subscriptions the event already went to. When the provider sends the same event again, it is a duplicate and writes nothing.

Rejected:

- **Matching in the background, after the event is stored.** It keeps the read off the request path. But it needs a "not routed yet" state on every event, a second claim loop, and an answer for which subscriptions count when the event waited.
- **A cache.** It saves one small read. But each HookR instance would hold its own copy, so for a while after a change some would route by the old subscriptions, and events accepted then would be missed for good.

### 4. One router behind `IDeliverySink`

`IDeliverySink` and its `DeliverAsync(OutboxDelivery, CancellationToken)` stay as they are, and so does `Dispatcher`. One class, the router, implements the port. For each attempt it:

1. Reads a `DestinationMessage` through `IDeliveryContentReader`: the stored envelope, the current destination, the idempotency key, and the attempt number.
2. Picks the `IDestinationSink` whose `Kind` equals the destination's kind.
3. Returns that sink's `DeliveryAttemptResult`.

A destination is a kind and its settings as JSON. Each kind brings one `IDestinationSink` and one `IDestinationValidator`, and only those two read its settings. The kind is text and not an enum. Adding one is therefore two new classes and their registration, with no change to an existing class. The planned kinds are `http`, `sqs`, `sns`, and `handler` (code inside the host).

The destination is read for each attempt. A change to it applies to the next attempt, including for rows that were already waiting.

Rejected:

- **Putting the destination and the payload on `OutboxDelivery`.** The claim would then load every payload while it holds row locks, and every new sink need would change the claim on both databases.
- **A typed settings class for each kind in Core.** Core would change with every new kind, and it would hold AWS and HTTP settings it never uses.
- **One interface that both sends and validates.** The admin API would then need every sink's HTTP or AWS client only to check a URL.

### 5. Types

All of them are in `HookR.Core` and use no package.

| Namespace | Type | Used by | Purpose |
| --- | --- | --- | --- |
| `HookR.Core.Routing` | `Subscription` | Ingest, admin | One subscription: source, patterns, filter, destination, limits, and whether it is paused |
| `HookR.Core.Routing` | `SubscriptionDestination` | Router, sinks, admin | A kind plus settings as JSON |
| `HookR.Core.Storage` | `ISubscriptionReader` | Ingest | Lists one source's subscriptions |
| `HookR.Core.Storage` | `ISubscriptionStore` | Admin | Adds create, read, update, and delete to the reader |
| `HookR.Core.Storage` | `IDeliveryContentReader` | Router | Builds the message for one claimed row |
| `HookR.Core.Delivery` | `DestinationMessage` | Sinks | Envelope, destination, idempotency key, and attempt |
| `HookR.Core.Delivery` | `IDestinationSink` | Router | Sends to one kind of destination |
| `HookR.Core.Delivery` | `IDestinationValidator` | Admin | Checks a subscription against one kind's rules before it is saved |

Choices inside them:

- **The settings are a `JsonElement`,** not a string, so a value that is not JSON cannot get that far. PostgreSQL's `jsonb` also rewrites spacing and key order, so the stored text would differ between the two databases.
- **A validator gets the whole subscription,** because a kind can have a rule about more than its settings.
- **`CreatedAt` and `UpdatedAt` come from the application's `TimeProvider`.** Nothing compares them with a lease or a retry time, so they do not need the database clock.
- **`UpdateAsync` replaces the whole subscription, and the last write wins.** Pausing is an update too.

Rejected:

- **One subscription port for ingest and admin.** Ingest would depend on writes it never makes.
- **A separate pause method.** It would stop an edit from undoing a pause made at the same moment. That is rare with one operator, and the method can be added later without changing the others.

## Open questions

This record settles neither of these.

1. **Where outbound signing secrets live** ([ADR 0003](0003-storage-schema-and-data-access.md), open question 6). It is still Jeff's decision. No type here holds a secret or a reference to one, and a secret must never go in the destination settings. The card that builds outbound signing adds what the answer needs to `Subscription` and `DestinationMessage`.
2. **Whether two subscriptions to one URL share a circuit and a concurrency cap** (ADR 0003, open question 3). Until that is decided, the M4 answer stands: each subscription is its own destination, and `destination_key` holds `DestinationCircuit.KeyFor` of the subscription's id.

## Status

Proposed. Accepted when this record merges after Jeff's review. The portfolio plan was not available when it was written. If the plan defines patterns, destination kinds, or the subscription row differently, this record changes before it merges.

## Consequences

- **Every accepted event costs one more database read** before the `202`. If that read fails, the event is not stored and the sender must send it again.
- **A pattern that includes the source, such as `github.push` on a `github` source, is valid but matches nothing.** The admin API should point this out when a subscription is saved.
- **The filter is only useful for `datacontenttype` today.** The two extensions HookR writes, `traceparent` and `resourceversion`, are different on nearly every event. The filter compares by exact case, although media types ignore case, so `Application/JSON` does not match `application/json`.
- **A subscription can be deleted between the read and the write.** The event then gets a `Pending` row for a deleted subscription. The claim must skip such a row, and a later sweep must cancel it. `IDeliveryContentReader` returns null for a deleted subscription, so nothing is sent even if one is claimed.
- **Changing a subscription's patterns does not touch deliveries already written.** They still go out.
- **The router reads the payload from the database on every attempt.** A retry costs a read of up to the source's body limit.
- **Destination settings must stay out of logs.** A record prints all its fields, and a URL's query can hold a token, so no code logs a `Subscription`, a `SubscriptionDestination`, or a `DestinationMessage` whole.
