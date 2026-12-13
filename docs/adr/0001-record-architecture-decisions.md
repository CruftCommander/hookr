# 1. Record architecture decisions

## Context

HookR is built card by card, mostly by AI agents working under `CLAUDE.md`, and one person reviews and merges every pull request. That reviewer must be able to explain every design choice later without the conversation that produced it. Decisions that live only in pull request threads or chat history are hard to find and easy to lose.

## Decision

HookR records each architecturally significant decision as an architecture decision record (ADR) in `docs/adr/`, using the format Michael Nygard describes: Context, Decision, Status, and Consequences. Each milestone that makes such a decision adds at least one ADR. A pull request that makes a decision links its ADR.

## Status

Accepted.

## Consequences

- A reader can find why HookR works the way it does in one folder, in the order the decisions were made.
- An accepted ADR is immutable. Changing a decision means writing a new ADR that supersedes the old one, so the history stays readable.
- Writing an ADR adds a little time to the cards that make a decision. Cards marked as design-review gates produce their ADR for approval before the work that depends on it starts.
