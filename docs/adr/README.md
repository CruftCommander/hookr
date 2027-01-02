# Architecture decision records

HookR records each significant design decision as an ADR in this folder, in the format Michael Nygard describes in [Documenting Architecture Decisions](https://cognitect.com/blog/2011/11/15/documenting-architecture-decisions): Context, Decision, Status, and Consequences.

## Rules

- One decision per file, named `NNNN-short-title.md`, numbered in the order the decisions are made.
- An accepted ADR is never edited to change its decision. A later ADR supersedes it, and the old one's status links to the new one.
- A pull request that makes a decision an ADR covers links the ADR in its "Design decision" section.

## Index

| ADR | Title | Status |
| --- | --- | --- |
| [0001](0001-record-architecture-decisions.md) | Record architecture decisions | Accepted |
| [0002](0002-verifier-contract.md) | Verifier contract | Accepted |
| [0003](0003-storage-schema-and-data-access.md) | Storage schema and data access | Accepted |
| [0004](0004-tenant-isolation.md) | Tenant isolation: tenant id and database roles | Accepted |
| [0005](0005-deduplication-keys.md) | Deduplication keys | Accepted |
| [0006](0006-envelope-and-erasure-index.md) | Envelope mapping, erasure index, and card-data rejections | Accepted |
| [0007](0007-card-number-detection.md) | Card-number detection | Accepted |
| [0008](0008-subscriptions-routing-and-destinations.md) | Subscriptions, routing, and destinations | Accepted |
| [0009](0009-destination-address-check.md) | Destination address check | Accepted |
| [0010](0010-admin-sign-in.md) | Admin sign-in | Accepted |
