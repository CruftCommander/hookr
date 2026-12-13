# CLAUDE.md

Instructions for any AI agent (Claude Code, Copilot, Cursor) working in this repository. `AGENTS.md` points here. Read all of it before the first change in a session.

HookR is a generic webhook ingestion service for .NET: it verifies, stores, routes, and delivers webhooks, and it never acts on what an event means.

## Where the work is defined

| What | Where |
| --- | --- |
| Scope, design, milestones, and hours | The portfolio plan (Jeff's Claude doc; ask Jeff for the link if you do not have it) |
| Task cards, one pull request each | `CruftCommander/career`, `docs/cards/` |
| Where the build stands and what is next | `CruftCommander/career`, `docs/build-status.md` |
| Verifier test vectors | `tests/fixtures/verifiers/` and its README |

Work one card at a time, in the order of the card index. If the card and the plan disagree, stop (see Stop rules).

## Ground rules

These are absolute. Breaking one is worse than leaving a card unfinished.

1. **No employer material.** No code, names, schemas, data, screenshots, or vendor names from any current or past employer of the repository owner, anywhere: code, comments, tests, fixtures, commit messages, pull requests, or docs. Use synthetic data. Name providers only as the plan does (GitHub and Stripe lead every example).
2. **No secrets.** Never commit a secret, token, key, or connection string, including in tests and comments. Tests use generated values or the published vectors in `tests/fixtures/verifiers/`. Never log a payload body or a signing secret.
3. **No force-push, no history rewrite,** no `git push --force`, `--force-with-lease`, `reset --hard` on a pushed branch, or rebase of a pushed branch. Bring a branch up to date by merging `main` into it.
4. **Merge only a finished card** (Jeff's ruling, December 13, 2026). Merge a card's pull request yourself, as a merge commit, only when every item under Finishing a card is done, all six checks are green on the head you reviewed, the branch has no conflict, and you have reviewed the whole diff against the card. Design-review gate cards included (Jeff's choice, December 13, 2026): Jeff reviews the design after it merges. Never merge a pull request marked draft or `## Blocked`, or a change to `CLAUDE.md`, `.github/`, `eng/`, or `.devcontainer/` that its card does not name: Jeff merges those. Never approve a pull request or enable auto-merge.
5. **One card, one branch, one pull request.** Branch name `card/<card-id>-<slug>`, for example `card/M2-03-stripe-verifier`. Open the pull request against `main`, fill in `.github/pull_request_template.md`, and assign it to `CruftCommander`.
6. **Dependencies come from the allowlist only** (`eng/dependency-allowlist.txt`). Versions live in `Directory.Packages.props` (central package management); a `PackageReference` never carries its own version.
7. **No LocalStack in a required check.** It needs an auth token. AWS sinks are tested against fakes; a LocalStack job may exist only as an optional job that skips when its token is absent.
8. **Push only outside Jeff's working hours.** The window is the `Working hours` line in `docs/build-status.md` in the career repo. If that line is empty or missing, commit locally, push nothing, and stop.
9. **Plain hyphens only** in prose. No em dashes or en dashes.

## CI is the judge

A card is done when CI is green on its pull request and every acceptance criterion on the card is checked, never because an agent says so. These six checks become required on `main` once branch protection is on (planned right after this file first merges); until then, treat them as required anyway:

| Check | What it enforces |
| --- | --- |
| `secret-scan` | gitleaks over the full git history, pinned version, default rules plus `.gitleaks.toml` |
| `ci-tooling` | Unit tests for `eng/ci/`, the verifier vectors match their published values, dependencies are on the allowlist |
| `build-test (ubuntu-latest)` | Locked restore, Release build with warnings as errors, every test including Testcontainers suites, coverage collected |
| `build-test (windows-latest)` | Same build; tests without containers (`Category!=Integration`) |
| `coverage` | Per-component floors and the ratchet, `eng/ci/coverage_gate.py` |
| `architecture` | NetArchTest rules in `tests/HookR.ArchitectureTests` |

Before M1 there is no `HookR.slnx`, so the .NET jobs pass with a notice. Once the solution exists, every check is mandatory, and the architecture test project must exist.

Never weaken a check to get green: no skipped or quarantined tests, no `[Fact(Skip = ...)]`, no lowered floor, no `continue-on-error`, no edits to `.github/workflows/` unless the card says to. If CI is red and you cannot see why, stop.

## Architecture boundaries

Solution layout, from the plan:

| Project | Holds | May reference |
| --- | --- | --- |
| `HookR.Core` | CloudEvents envelope, ports (`IWebhookVerifier`, `IDeliverySink`, `IInboxStore`, `ITenantDatabaseResolver`, ...), the delivery state machine | No other HookR project; no ASP.NET Core, EF Core, AWS, or database packages |
| `HookR.Verifiers` | One verifier per provider plus Generic HMAC | `HookR.Core` |
| `HookR.Storage.Postgres`, `HookR.Storage.SqlServer` | Inbox, outbox, claims, row-level security | `HookR.Core` |
| `HookR.Sinks.Http`, `HookR.Sinks.Aws` | Delivery destinations | `HookR.Core` |
| `HookR.AspNetCore` | `app.MapWebhooks()`, the NuGet middleware | `HookR.Core`, `HookR.Verifiers` |
| `HookR.Host` | The container: composition root only | Anything; nothing references it |
| `deploy/cdk` | AWS CDK stack in C# | Nothing in `src/` |

Rules, enforced by NetArchTest where marked:

- Dependencies point inward to `HookR.Core`. No project references `HookR.Host` (NetArchTest).
- Constructor injection only. No service locator (`IServiceProvider` outside composition roots) and no `new` of a service in business logic (NetArchTest).
- Every database call goes through `ITenantDatabaseResolver`, so row-level security always applies.
- Nothing slow on the request path: ingest verifies, writes inbox and outbox in one transaction, and returns `202 Accepted`.
- HookR never acts on what an event means: no business logic, no payload transformation, no enrichment calls back to the source.
- Time comes from `TimeProvider`; tests use `FakeTimeProvider`. Never read the wall clock in logic or assert on it in tests.
- Options are validated at startup (`ValidateOnStart`), so a bad setting fails the deploy, not the first webhook.

## Coverage policy

Floors live in `eng/coverage-gates.json` and only ever go up. A component is gated as soon as `src/<component>/` exists, and fails if no test project covers it. The ratchet compares overall coverage with `eng/coverage-baseline.json` (1 percentage point of tolerance); a card that raises overall coverage may run `python3 eng/ci/coverage_gate.py coverage-merged/Cobertura.xml --update-baseline` and commit the baseline, which never moves down.

| Component | Floor |
| --- | --- |
| Overall (excluding CDK and the demo) | 80% line, 70% branch |
| `HookR.Verifiers` | 100% line and branch |
| Core pipeline (`HookR.Core`, `HookR.Storage.*`) | 90% branch |
| CDK stacks, the demo app | About 60% line, gated separately |

Every verifier has negative tests for a bad signature, a wrong secret, a missing header, and a malformed body (an empty or truncated body, which must fail as `SignatureMismatch`, never throw); a verifier whose provider signs a timestamp also tests an expired and a future timestamp. Each verifier must pass its fixtures in `tests/fixtures/verifiers/` before any test it writes for itself.

## Testing rules

- Unit tests: xUnit v3 and Shouldly. FluentAssertions is not allowed (version 8 needs a commercial license).
- Container-backed tests carry `[Trait("Category", "Integration")]` and use Testcontainers (PostgreSQL, SQL Server).
- A bug fix comes with a regression test that fails before the fix.
- Test names say the behavior: `Verify_returns_TimestampOutsideTolerance_when_timestamp_is_301_seconds_old`.

## Commands

Run these from the repository root. The dev container (`.devcontainer/`) has everything installed; it needs no secrets.

```bash
dotnet restore HookR.slnx --locked-mode
dotnet build HookR.slnx -c Release -warnaserror
dotnet test HookR.slnx -c Release --settings eng/coverage.runsettings --results-directory TestResults
dotnet test HookR.slnx -c Release --filter "Category!=Integration"      # what the Windows job runs
dotnet test tests/HookR.ArchitectureTests -c Release                    # architecture rules only

# Coverage gate, as CI runs it
dotnet tool restore
dotnet tool run reportgenerator -reports:"TestResults/**/coverage.cobertura.xml" -targetdir:coverage-merged -reporttypes:Cobertura
python3 eng/ci/coverage_gate.py coverage-merged/Cobertura.xml

# Repository checks
python3 -m unittest discover -s eng/ci/tests
python3 eng/ci/check_vectors.py
python3 eng/ci/dependency_allowlist.py
gitleaks git . --config .gitleaks.toml --redact
```

When a lock file changes (`packages.lock.json`), say so in the pull request; never delete one to get past `--locked-mode`.

## Stop rules

Stop and ask Jeff instead of guessing when any of these happens:

1. **Spec gap.** The card or plan does not say how something must behave, or the card and plan disagree.
2. **Two failed attempts.** A test or CI check still fails after two honest fix attempts.
3. **A decision the plan does not cover,** including any public interface, schema, or naming choice that a later card depends on and the card does not spell out.
4. **Auth, secrets, or a security control** the card does not spell out: authentication, authorization, scopes, secret storage or loading, row-level security, the SSRF guard, or `.gitleaks.toml`.
5. **A new dependency** or a widened allowlist line, a new .NET tool, or a new GitHub Action.
6. **Lowering anything:** a coverage floor, a baseline, a test, or a CI check.
7. **Scope beyond the card:** files the card does not list, more than about 4 hours of work, or a change to `CLAUDE.md`, `.github/`, `eng/`, or `.devcontainer/` that the card does not name. Two exceptions: `Directory.Packages.props` and `packages.lock.json` files may change to add an allowlisted package the card needs, and `eng/coverage-baseline.json` may rise through `--update-baseline`.
8. **Employer doubt.** Anything that might resemble an employer's code, data, or vendor.
9. **Environment trouble:** a host that cannot be reached, a container that will not start, or a flaky test.

How to stop:

1. Commit what you have on the card branch and push it, within the working-hours rule.
2. Open the pull request as a draft, or update it, with a `## Blocked` section: what you tried, what failed (paste the error), and the exact question.
3. Set the card to `blocked` in `docs/build-status.md` in the career repo, with a one-line reason and the pull request link.
4. End the session. Do not start the next card.

## Finishing a card

1. Every acceptance criterion on the card is checked and CI is green.
2. The pull request description follows the template, including the design decision, what was rejected, and which parts were AI-assisted.
3. The pull request is assigned to `CruftCommander`.
4. Review the whole diff against the card, then merge it under ground rule 4, or leave it for Jeff when that rule says so.
5. In the career repo, update `docs/build-status.md`: the card's state, the pull request link, and the next card. Commit it straight to the career repo's `main`, with no pull request (Jeff's ruling, December 13, 2026). That commit touches only that file; a commit to career `main` that touches anything else breaks this rule.
