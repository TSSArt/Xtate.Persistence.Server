# Xtate.Persistence.Server repository guide

Use this guide as the first source of repository context. The terms and the rules of the server are in the [README](../README.md).

## Project purpose

Xtate.Persistence.Server makes an application of ASP.NET Core a gRPC server that keeps what state machines store in PostgreSQL.

| Path | Purpose |
| --- | --- |
| `src/Xtate.Persistence.Server/Xtate.Persistence.Server.csproj` | Library and NuGet package |
| `test/Xtate.Persistence.Server.Test/Xtate.Persistence.Server.Test.csproj` | MSTest tests |
| `Xtate.Persistence.Server.sln` | Repository solution |

The library and the tests target `net11.0` and `net10.0`.

## Architecture

- `Hosting/PersistenceServerExtensions.cs` is the composition root: `AddPersistenceServer` and `MapPersistenceServer`.
- `Access` holds the two events and `AccessQuestions`, which asks them. Who may use what is the decision of the application, never of the library.
- `Endpoints/PersistenceEndpoint.cs` is the gRPC service of `Protos/persistence.proto`. It checks what comes in and turns refusals into statuses.
- `Data` holds the SQL: `PairStore` (the pairs), `PersistenceDatabase` (the tables).
- `Storages` holds what one write brings, free of SQL and gRPC.

The library depends on the ASP.NET Core framework, gRPC and Npgsql only: on no other library of Xtate, and not on the engine.
Public are the events with their contexts, the two extension methods and `PersistenceDatabase`. Everything else is internal.

## Code conventions and hazards

- Follow `.editorconfig`: tabs, nullable annotations, analyzer rules, and existing naming/style.
- The container is that of ASP.NET Core with constructor injection, and the log is `Microsoft.Extensions.Logging` with `[LoggerMessage]`.
- No `ConfigureAwait(false)`: ASP.NET Core has no synchronization context.
- Fail closed: no answer, an unknown answer and a failed handler all refuse the call.
- Every statement on `storage` names the tenant of the caller.
- Never log a bearer token, a name or a value of a pair.
- Never change a script that was released: add the next one. Its checksum is in every database.
- The folder is `Scripts`, not `Sql`: `.gitignore` ignores every `sql/` folder.
- An event id is from the range of its class in the README.
- Treat `Directory.Build.props` and `Global.Packages.props` as generated; keep package versions in `Directory.Packages.props`.
- Ignore `bin`, `obj`, `TestResults`, and IDE metadata.

Path-specific rules in `.github/instructions` take precedence for matching files.

## Build and test

```powershell
dotnet restore
dotnet build Xtate.Persistence.Server.sln
dotnet test Xtate.Persistence.Server.sln
```

The tests of the database need the two connection strings of the README; without them they are inconclusive, which is not a pass.

## Change checklist

1. Decide whether the change belongs to the library or to the application that answers the events.
2. Add a focused test; what a host sees is tested through the network with the client of the contract.
3. Build and test both targets.
4. Make a change of the contract in every `Protos/persistence.proto`: of the library, its tests and Xtate.Persistence.Client; build that too.
5. Keep generated files and unrelated existing work untouched.
6. Update the README when an event, a rule, a limit, a table or an event id changes.
