# Xtate.Persistence.Server

[![NuGet](https://img.shields.io/nuget/v/Xtate.Persistence.Server.svg)](https://www.nuget.org/packages/Xtate.Persistence.Server)
[![CodeQL](https://github.com/TSSArt/Xtate.Persistence.Server/actions/workflows/codeql.yml/badge.svg)](https://github.com/TSSArt/Xtate.Persistence.Server/actions/workflows/codeql.yml)
[![License: AGPL-3.0-or-later](https://img.shields.io/badge/license-AGPL--3.0--or--later-blue.svg)](LICENSE)

What it does: makes an application of ASP.NET Core a persistence server. That is a gRPC service that keeps what the state machines of
several hosts store, as pairs of a name and a value, in PostgreSQL. Any number of instances of the application may run.

The library does not know who may use what: it asks the application by two events. It knows nothing of the engine either: names and
values are bytes to it. The contract is [persistence.proto](src/Xtate.Persistence.Server/Protos/persistence.proto); a client compiles the same file.

## Installation

```shell
dotnet add package Xtate.Persistence.Server
```

The library targets .NET 11 and .NET 10.

## Usage

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddNpgsqlDataSource(connectionString);		// package Npgsql.DependencyInjection
builder.Services.AddPersistenceServer(events =>
{
	events.OnBearer = async context =>
	{
		if (await FindHost(context.Bearer, context.CancellationToken) is { } host)
		{
			context.Accept(host.Tenant, host.Name);
		}
	};
	events.OnSession = async context =>
	{
		var answer = await WhoHas(context.SessionId, context.CancellationToken);

		if (answer.Tenant == context.Tenant && answer.Host == context.Host)
		{
			context.Open(answer.RootSessionId, answer.TreeId);
		}
		else
		{
			context.Refuse();
		}
	};
});

var app = builder.Build();
app.MapPersistenceServer();
app.Run();
```

`FindHost` and `WhoHas` are the application's, for example questions to a central repository. The services of the application are in
`context.HttpContext.RequestServices`.

gRPC needs HTTP/2: without TLS the endpoint of Kestrel takes HTTP/2 only (`Protocols: Http2`). Give hosts on other machines `https`, because
their tokens are in every call.

## The events

Both handlers are required: without one the application does not start.

| Event | Asked | The handler answers |
| --- | --- | --- |
| `OnBearer` | At the start of every call, before the server reads what the call brings | `Accept(tenant, host)`: whose token it is |
| `OnSession` | At every read; at a write or a removal when the tree is not open for the host | `Open(rootSessionId, treeId)`: the host has the tree. A later tree with the same root needs another id. `Refuse(ownerAddress)`: it has not |

- **No answer is a refusal,** and so is a call without exactly one bearer token: `UNAUTHENTICATED` after `OnBearer`, `FAILED_PRECONDITION` after
  `OnSession`.
- **A handler that throws** ends the call with `UNAVAILABLE`, which the host may repeat. The exception is logged and not sent to the host.
- **The right is one for the whole tree:** a host that may read may write.
- **The server remembers no answer of `OnBearer`.** An application that asks somebody else about a token decides itself how long an answer is good.
- **`OnSession` may be asked again in the same call,** when the tree changed in the meantime.
- **The time of `OnBearer` is for the handler to limit:** the minute of a call begins after it, and its token is cancelled only when the host gives up.
- **The token is a secret.** The server writes it to no log record; a handler must not either.
- `MapPersistenceServer` returns the convention builder of the endpoint. An application that authorizes its endpoints adds its own policy
  there, and one that denies by default calls `AllowAnonymous()`: the events are asked in both cases.

## The database

The tables come from `PersistenceDatabase.Migrate`, never from a start of the server:

```csharp
await using var migrator = NpgsqlDataSource.Create(migratorConnectionString);
await app.Services.GetRequiredService<PersistenceDatabase>().Migrate(migrator, runtimeRole: "persistence_runtime", CancellationToken.None);
```

- The tables are in the schema that the search path of the connection names. The schema has to exist. Both connections name it and no
  other one (`Search Path=persistence`); a migration with several names is refused.
- The migrator owns the tables. The runtime role, with which the server connects, may only read and change their rows. It has to exist.
- It may run again and at several places at once. A script that was changed after it was applied, or one this version does not have, is an
  error, and nothing changes.
- The health check `persistence` (tag `ready`) says whether the database answers and has the tables of this version.

## Terms

| Term | Means |
| --- | --- |
| Storage | The pairs under one key of one state machine |
| Pair | A name and a value, both bytes. A pair with an empty value does not exist |
| Check point | A set of changes that is written as a whole; it has an id |
| Tree | A root state machine with all it invoked. A host has a tree as a whole |
| Tree id | The id the application gave the tree. The next tree with the same root has another one |
| Writer | The host a tree is open for: the one the application allowed to open it last |


A host has a name here, in `tree.host`: the one the application gave it in `OnBearer`.

## Rules

- **A check point is written as a whole or not at all,** and the answer comes after the commit of the database.
- **A storage remembers the id of its last check point.** A write names the check points it may follow: the last one the host knows
  of and its attempts without an answer. The last one of the storage must be among them, otherwise somebody else wrote, and
  nothing is written.
- **Every read asks the application** who has the tree. When it is the caller, the tree is open for it from then on, and for nobody
  else; otherwise the call is refused. Writes and removals of the writer ask nobody; those of any other host ask as a read does.
- **What an earlier tree with the same root left is deleted** when the application names another tree id: its removal did not arrive.
- **What the earlier writer wrote is in what the next one reads:** the tree changes its writer only between two check points.
- **A host that lost its tree may write until the next host opens its first storage,** because nobody asked yet. What it wrote is read then.
- **What is not known is removed already:** a removal of a state machine the server does not know asks nobody.
- **An old answer never replaces a newer one.** The answer of the application may be out of date when it arrives. So the row of a tree has a
  version: each answer that is taken renews it. The server reads the version, asks, and changes the host only when the version is still
  the same; otherwise it asks again.

## Who is responsible for what

| Object | Responsibility |
| --- | --- |
| `PersistenceServerEvents`, `BearerContext`, `SessionContext` | The two questions, and what the application may answer |
| `AccessQuestions` | Reads the token and asks the application; without a clear answer the call is refused |
| `PersistenceEndpoint` | The gRPC calls: checks what comes in, limits the time and the memory, turns a refusal into a status |
| `TreeWriters` | Which host a tree is open for |
| `PairStore` | The pairs and the check points in the database |
| `CheckPoint`, `CheckPointChanges` | What one write brings, and the net change of it |
| `PersistenceDatabase` | The tables: creates them and knows whether they are those of this version |

## Limits

They are constants, no settings.

| What | At most |
| --- | --- |
| A check point | 64 MiB |
| A name of a pair; a key of a storage; a session id | 2048 bytes; 64 characters; 512 characters |
| A tenant; a name of a host | 128 characters each |
| A call | 1 minute. The host repeats a check point as a whole |
| What all hosts together have sent to one instance and not committed | 1 GiB, then `RESOURCE_EXHAUSTED` |

## What it does not do

- **It deletes nothing by itself.** When the removal of an ended tree never arrives, because the host ended first, its rows stay until the
  application names another tree with the same root.
- It gives no list of what it keeps, and nobody can read it but the host that has the tree.

## Building from source

```shell
git clone https://github.com/TSSArt/Xtate.Persistence.Server.git
cd Xtate.Persistence.Server
dotnet restore
dotnet build Xtate.Persistence.Server.sln
dotnet test Xtate.Persistence.Server.sln
```

The tests need a PostgreSQL: `XTXDB_PERSISTENCE_MIGRATOR` holds the connection string of a user that may create a schema,
`XTXDB_PERSISTENCE_RUNTIME` that of a restricted one. Each test makes a schema `xs_<random>` and drops it. Without the two the tests of the
database are inconclusive.

| Path | Description |
| --- | --- |
| `src/Xtate.Persistence.Server` | Events, endpoint, tables and the contract |
| `test/Xtate.Persistence.Server.Test` | MSTest tests over the network, with a client made from the contract |
| `.github/instructions` | Path-specific guidance for coding agents |
| `.github/workflows` | Security analysis and publishing workflows |
| `.agents` | Repository guide for maintainers and coding agents |

## Event ids

The log records of this project use the event ids 34000–34999. An id belongs to one record and is used nowhere else in the solution. Each class takes the next free hundred.

| Ids | Class |
| --- | --- |
| 34000–34099 | `AccessQuestions` |
| 34100–34199 | `TreeWriters` |
| 34200–34299 | `PairStore` |
| 34300–34399 | `PersistenceEndpoint` |
| 34400–34499 | `PersistenceDatabase` |

## Contributing

Contributions are welcome. Read the [repository guide](.agents/AGENTS.md), follow `.editorconfig`, and add focused tests for a changed
behaviour.

Use [GitHub Issues](https://github.com/TSSArt/Xtate.Persistence.Server/issues) for bug reports and feature requests.

## License

Xtate.Persistence.Server is licensed under the [GNU Affero General Public License v3.0 or later](LICENSE).
