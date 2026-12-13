# How this was built

HookR is built in small, reviewable steps, with AI agents doing most of the implementation and a person accountable for every line that merges.

## Who does what

- **Agents implement task cards.** Each card in the [career repository](https://github.com/CruftCommander/career/tree/main/docs/cards) describes one pull request: its inputs, the files it may touch, its behavior, and acceptance criteria that CI or a command can check. An agent works one card at a time under the rules in [`CLAUDE.md`](../CLAUDE.md), which cover scope, dependencies, secrets, architecture boundaries, and when to stop and ask.
- **Merging.** Through December 13, 2026, Jeff reviewed and merged every pull request himself. Since then, the agent reviews and merges each card, design-review gates included, once all six checks are green and every acceptance criterion is met. Jeff reviews gate designs after they merge, and merges any unplanned change to the agent rules or CI himself. No agent approves a pull request. Each pull request states its design decision, what was rejected, and which parts were AI-assisted, so a later review can check the reasoning as well as the code.
- **Design-review gates.** Cards that set a contract later cards depend on, such as the verifier interface or the storage schema, produce a design as their own pull request, recorded in an ADR. The dependent cards wait until it merges.

## What CI enforces

Six checks run on every pull request and are required on `main`:

| Check | What it enforces |
| --- | --- |
| `secret-scan` | gitleaks over the full git history |
| `ci-tooling` | Unit tests for the CI scripts, verifier test vectors that match their published values, and dependencies that are on the allowlist |
| `build-test (ubuntu-latest)` | Locked restore, Release build with warnings as errors, and every test, with coverage collected |
| `build-test (windows-latest)` | The same build, and the tests that need no containers |
| `coverage` | Per-component coverage floors and a ratchet on overall coverage |
| `architecture` | NetArchTest rules for project dependencies |

A card is done when these checks are green and every acceptance criterion is checked, not when an agent says so. Agents may not skip tests, lower a coverage floor, or weaken a check to get green.

## AI assistance by pull request

Each pull request's "AI assistance" section records which parts an agent wrote and what a person reviewed.
