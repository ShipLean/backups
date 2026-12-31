# Working on ShipLean.Backups

The package holds the backup engine of ShipLean, for any .NET 10 app to use.

## Commands

You need the .NET 10 SDK and Docker.

| What | Command |
|---|---|
| Everything, before you hand in work | `bash tests/run.sh` |
| One test class, while you work | `timeout 300 dotnet test tests/ShipLean.Backups.Tests --filter "FullyQualifiedName~BackupsOptionsTests"` |
| Both packages | `dotnet pack Backups.slnx -c Release -o artifacts` |

Timings of `tests/run.sh` in a fresh clone on a 16-core machine, with the images and NuGet packages already there: 17 s the first run, 6 s the second.

## Layout

| Folder | What is there |
|---|---|
| `src/ShipLean.Backups/` | The package, one folder per area. `Contracts/` holds what every area builds on; `Registration/` wires the areas together |
| `src/ShipLean.Backups.Testing/` | The second package: contract tests and in-memory doubles for apps |
| `tests/ShipLean.Backups.Tests/` | NUnit and Shouldly |
| `tests/tools/` | `pg_dump` and `pg_restore` that run in Docker |

## Rules

- One public type per file. Test names are `Subject_WhenX_ShouldY`.
- No product name in the package: a name comes from `BackupsOptions`.
- Secrets never reach a message or a log. Log an exception you don't know by its type name only.
- The clock is the injected `TimeProvider`. No `PeriodicTimer` on it: a fake clock replays every skipped tick. Use `Task.Delay(period, clock, token)` in a loop.
- No sleeps in tests, no `[Retry]`, no `[Ignore]`.
- Warnings are errors. Fix the warning; no `#pragma warning disable` and no `NoWarn`.
- SQL is a `const` with parameters, never built from strings.
- No Dapper, EF Core or ASP.NET Core in `ShipLean.Backups`.
- Put no code in the package that only tests use.

## Test servers

`TestServers` in the test project gives each caller a database (`NewDatabaseAsync`) or a bucket (`NewBucketAsync`) of its own. It starts one Postgres 18 and one RustFS container, labelled `shiplean.backups.tests`, and leaves them running for the next run. Don't start others.

To use servers of your own instead, set `BACKUPS_TEST_PG` to an Npgsql connection string that may create databases, and `BACKUPS_TEST_S3` to `serviceUrl=http://127.0.0.1:9000;accessKey=...;secretKey=...`.

`TestServers.PgToolsPath` is the folder of `tests/tools/`. Reading it puts the folder on `PATH` when no `pg_dump` 18 is there. The wrappers share the host's network and `/tmp`, so give `pg_restore` a file under `/tmp` or pipe it in.

## Releases

Pushing a tag `v1.2.3` runs `.github/workflows/release.yml`, which publishes both packages as 1.2.3 with nuget.org's trusted publishing.
