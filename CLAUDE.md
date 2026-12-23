# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the
project, [CONTRIBUTING.md](CONTRIBUTING.md) covers setup, tests, pull requests and releases, and
[docs/architecture](docs/architecture/README.md) holds the rules behind the code.

## What this repository is

A workflow-graph engine in two halves: four npm packages (`@reeve-iot/workflow-*`) that model and edit a graph, and
the `ReeveWorkflow.*` NuGet packages that compile and run one. It is a library, not an application. Anything that
assumes a particular product (devices, rooms, users, tenants) belongs to the host, which supplies it through the
port-type registry and the host seams.

## Build and test

```bash
npm install && npm run build
npm test
npx tsc -p tsconfig.tests.json
npm run lint
dotnet build dotnet/ReeveWorkflow.slnx
dotnet test dotnet/ReeveWorkflow.slnx --filter "Category!=Docker" -m:1
```

[CONTRIBUTING.md](CONTRIBUTING.md) covers the Docker-backed tests, the React 18 run and the end-to-end suite. Lint is
not a CI job, so run it before opening a pull request. Read the .NET pass counts, not only the exit code.

## Rules to read before changing code

[docs/architecture/README.md](docs/architecture/README.md) holds the rules. The ones that decide most changes:

- `core` is headless and never fetches. No design-system imports, no HTTP. Lint enforces the import boundaries
  between the four packages.
- The port-type vocabulary stays open: domain types are registered by the host, never added to the built-ins. Port-type
  names are stored inside saved graphs, so renaming a canonical name breaks them. Unknown port types pass through
  the editor unchanged, so a graph saved by a newer host round-trips through an older editor; do not turn that into
  a refusal.
- Every exported symbol is public API, because hosts pin exact versions. A breaking change needs a major version and
  a `CHANGELOG.md` entry with the steps an adopter must take.
- The library owns its PostgreSQL schema and its migrations. Never edit a merged migration; a schema change is a new
  one. See [upgrading](docs/operations/upgrading.md). The npm and NuGet packages share one version number
  ([releasing](CONTRIBUTING.md#releasing)).
- Most files in `contracts/` are read by both the C# and the TypeScript tests so the halves agree. Change a rule in
  both halves in the same pull request, and never edit generated files by hand.

## Engineering principles

Refuse rare cases instead of building mechanisms for them. The code does not have to survive every misuse: whoever
sets out to break an installation will manage it, and what matters is that the damage is noticed early and named in
plain words. Before adding a fallback, recovery path, retry, second check, compatibility shim or tolerant reader, ask
how often the case really occurs. If it is extremely rare, or only hand-crafted input reaches it, detect it, refuse it
with a clear error that says what the operator can do, and document the refusal. Stopping is a valid outcome; the
system does not have to recover from everything. When the choice is between a cheap detection with a refusal and heavy
machinery or a hopeful rescue, choose the refusal.

Source code carries no comments. Do not add any, including the explanatory comments a generated change tends to
carry: names, types and tests carry the meaning, and the documentation carries what code cannot show.
The exceptions are tool and compiler directives and doc comments on the public API
([CONTRIBUTING.md](CONTRIBUTING.md#code-style)).

When review finds a serious defect, fix its cause and every other place that relies on the same assumption, not only
the line that showed it. When a plan disagrees with the code, the code wins.

Never claim a build or a test passed without the output that shows it. If you could not run something, say so.

## Tests

A test proves behaviour, never a value: assert what the code does, not that a constant holds its literal or that a
file contains a line. A test for a refusal pins the specific failure. Never write a test that reads source or project
files and matches a pattern. No fixed sleeps and no wall-clock assertions; use fake time or an awaited signal.
Behaviour that depends on PostgreSQL or Redis is tested against the real servers in
containers, PostgreSQL in `dotnet/tests/ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests`. The test stack is
vitest for TypeScript and xUnit v3 with AwesomeAssertions for .NET; the rest is in [CONTRIBUTING.md](CONTRIBUTING.md).

## Documentation

Update the documentation a change affects in the same pull request. Describe the system as it is now, without
history. Use no internal hostnames, private addresses, home paths or credentials, in docs or anywhere else in a diff.
Do not commit plans, task lists, notes or scratch files.

## Pull requests

Open a pull request against `main` when the branch is finished and its tests pass, and keep it to one concern
([CONTRIBUTING.md](CONTRIBUTING.md#pull-requests)). Push follow-up commits rather than force-pushing during
review. Leave the Claude Code session link out of pull request
descriptions, comments and reviews, and end a description written by Claude with:

`🤖 Generated with [Claude Code](https://claude.com/claude-code)`
