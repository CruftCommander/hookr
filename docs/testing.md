# Testing

HookR's tests run in CI on every pull request, and coverage is gated per component. A card is done when CI is green, not when an agent or a person says so.

## Test stack

- xUnit v3 and Shouldly for every test project. FluentAssertions is not allowed (version 8 needs a commercial license).
- Testcontainers for PostgreSQL and SQL Server.
- NetArchTest for architecture rules, in `tests/HookR.ArchitectureTests`.
- `FakeTimeProvider` for anything that depends on time. Tests never read the wall clock.

The test projects run through VSTest (`dotnet test` in its classic mode), so `coverlet.collector` and `eng/coverage.runsettings` collect coverage.

## Coverage policy

Floors live in `eng/coverage-gates.json`, and they only ever go up.

| Component | Floor |
| --- | --- |
| Overall (excluding CDK and the demo) | 80% line, 70% branch |
| `HookR.Verifiers` | 100% line and branch |
| Core pipeline (`HookR.Core`, `HookR.Storage.*`) | 90% branch |
| CDK stacks, the demo app | About 60% line, gated separately |

`eng/ci/coverage_gate.py` reads the merged Cobertura report, in which coverlet writes one package per assembly:

- A component is gated as soon as `src/<component>/` exists. If that assembly has no coverage data, because no test project covers it, the gate fails.
- A component whose project does not exist yet prints a `skip` line.
- The CDK stacks and the demo app are gated on their own floors, so they neither dilute nor inflate the overall number.

## The ratchet

The ratchet stops overall coverage from drifting down one small pull request at a time.

- `eng/coverage-baseline.json` records overall line and branch coverage. Only overall coverage is ratcheted; component floors are not, so adding well-tested code to a small assembly never trips it.
- The gate fails when overall line or branch coverage falls more than 1 percentage point below the baseline.
- A pull request that raises overall coverage may run `python3 eng/ci/coverage_gate.py coverage-merged/Cobertura.xml --update-baseline` and commit the result. The script never lowers a value and never writes one from an empty report.
- Lowering a floor or the baseline by hand is a stop rule for agents (see `CLAUDE.md`).

## Integration tests

A test that needs a container carries `[Trait("Category", "Integration")]`. GitHub's Windows runners cannot run Linux containers, so the Windows job runs `--filter "Category!=Integration"`. The Linux job runs every test and is the one that collects coverage.

## Running the suites

Run these from the repository root. The dev container (`.devcontainer/`) has everything installed.

| Suite | Command |
| --- | --- |
| Everything, with coverage (what the Linux job runs) | `dotnet test HookR.slnx -c Release --settings eng/coverage.runsettings --results-directory TestResults` |
| Everything except containers (what the Windows job runs) | `dotnet test HookR.slnx -c Release --filter "Category!=Integration"` |
| Architecture rules only | `dotnet test tests/HookR.ArchitectureTests -c Release` |
| One test project | `dotnet test tests/HookR.Core.Tests -c Release` |
| The CI scripts' own tests | `python3 -m unittest discover -s eng/ci/tests` |
| Verifier test vectors | `python3 eng/ci/check_vectors.py` |

To check coverage the way CI does, run the first suite, then:

```bash
dotnet tool restore
dotnet tool run reportgenerator -reports:"TestResults/**/coverage.cobertura.xml" -targetdir:coverage-merged -reporttypes:Cobertura
python3 eng/ci/coverage_gate.py coverage-merged/Cobertura.xml
```
