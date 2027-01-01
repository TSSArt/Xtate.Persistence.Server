# Xtate.Persistence.Server

[![NuGet](https://img.shields.io/nuget/v/Xtate.Persistence.Server.svg)](https://www.nuget.org/packages/Xtate.Persistence.Server)
[![CodeQL](https://github.com/TSSArt/Xtate.Persistence.Server/actions/workflows/codeql.yml/badge.svg)](https://github.com/TSSArt/Xtate.Persistence.Server/actions/workflows/codeql.yml)
[![License: AGPL-3.0-or-later](https://img.shields.io/badge/license-AGPL--3.0--or--later-blue.svg)](LICENSE)

What it does: makes an application of ASP.NET Core a persistence server. That is a gRPC service that keeps what the state machines of
several hosts store, as pairs of a name and a value, in PostgreSQL. Any number of instances of the application may run.

A storage has a partition, a key and, if the host wants to remove a part of the partition as a whole, a section between them. It holds pairs.
The library does not know who may use what: it asks the application by two events. It
knows nothing of the engine either: what a partition stands for is the business of the application, and names and values are bytes. The contract is
[persistence.proto](src/Xtate.Persistence.Server/Protos/persistence.proto); the client
[Xtate.Persistence.Client](https://github.com/TSSArt/Xtate.Persistence.Client) has a copy of it.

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
			context.Accept(host.Name, host.Tenant);
		}
	};
	events.OnPartition = async context =>
	{
		if (await MayUse(context.Host, context.Partition, context.CancellationToken))
		{
			context.Allow();
		}
	};
});

var app = builder.Build();
app.MapPersistenceServer();
app.Run();
```

`FindHost` and `MayUse` are the application's, for example questions to a central repository. The services of the application are in
`context.HttpContext.RequestServices`.

gRPC needs HTTP/2: without TLS the endpoint of Kestrel takes HTTP/2 only (`Protocols: Http2`). Give hosts on other machines `https`, because
their tokens are in every call.

## The events

Both handlers are required: without one the application does not start.

| Event | Asked | The handler answers |
| --- | --- | --- |
| `OnBearer` | At the start of every call, before the server reads what the call brings | `Accept(host, tenantId)`: who calls, and whose data it uses |
| `OnPartition` | Once in every call: at a read before it, at a write after all of it arrived, at a removal when there is something to remove | `Allow()`: the host may use the partition now. `Refuse(ownerAddress)`: it may not, and who may, when that is known |

- **No answer is a refusal:** `UNAUTHENTICATED` after `OnBearer`, `FAILED_PRECONDITION` after `OnPartition`.
- **The bearer token and the tenant are optional for a host, and the application decides whether it needs them.** `OnBearer` is asked without them too:
  `Bearer` and `TenantId` are `null` then. An application that accepts everybody has a server that is open to everybody.
- **A malformed or repeated token or tenant** is refused with `UNAUTHENTICATED`, and nobody is asked.
- **The tenant a host names is only its claim.** What separates the data is the tenant in `Accept`: the same partition of two tenants is two
  partitions, and `null` is the data of no tenant. A host that names another tenant than the accepted one is refused.
- **A handler that throws** ends the call with `UNAVAILABLE`, which the host may repeat. The exception is logged and not sent to the host.
- **A host that may read a partition may write it.**
- **The server remembers no answer.** An application that asks somebody else about a token decides itself how long an answer is good.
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
| Storage | The pairs under one key of a partition, or of a section in it |
| Partition | What a host may use as a whole or not at all, for example all that a tree of state machines keeps |
| Section | A part of a partition that can be removed apart, for example what one invoked state machine keeps. `OnPartition` does not tell it: who may use the partition may use its sections |
| Tenant | Whose partitions they are. Nobody sees those of another one |
| Pair | A name and a value, both bytes. A pair with an empty value does not exist |
| Check point | A set of changes that is written as a whole; it has an id |

The database has the dates of a storage: `created_at`, and `updated_at` of its last check point. A state machine that waits writes nothing, so an
old date alone is no sign that nobody needs the storage.

## Rules

- **A check point is written as a whole or not at all,** and the answer comes after the commit of the database.
- **A storage remembers the id of its last check point.** A write names the check points it may follow: the last one the host knows
  of and its attempts without an answer. The last one of the storage must be among them, otherwise somebody else wrote, and
  nothing is written.
- **A host that loses a partition** is refused at its next call. One whose call was allowed a moment before may still write. Then the rule
  above holds: when the next host has read already, the first of the two check points wins and the other one is refused with `ABORTED`.
  That is so for each storage alone: of several storages in the partition one may be left by the earlier host and another one by the next.
- **A removal** takes one storage, a section, or the partition with all its sections. A storage without a section is in the partition itself; to
  remove all of those alone, name each key.
- **What is not there is removed already:** its removal asks nobody. So a host the application accepts can find out that a partition of its
  tenant does not exist.

## Who is responsible for what

| Object | Responsibility |
| --- | --- |
| `PersistenceServerEvents`, `BearerContext`, `PartitionContext` | The two questions, and what the application may answer |
| `AccessQuestions` | Reads the token and the tenant and asks the application; without a clear answer the call is refused |
| `PersistenceEndpoint` | The gRPC calls: checks what comes in, limits the time and the memory, turns a refusal into a status |
| `PairStore` | The pairs and the check points in the database |
| `CheckPoint`, `CheckPointChanges` | What one write brings, and the net change of it |
| `PersistenceDatabase` | The tables: creates them and knows whether they are those of this version |

## Limits

They are constants, no settings.

| What | At most |
| --- | --- |
| A check point | 64 MiB |
| A name of a pair; a key of a storage; a section; a partition | 2048 bytes; 64 characters; 512 characters; 576 characters |
| A tenant; a name of a host | 128 characters each |
| A call | 1 minute. The host repeats a check point as a whole |
| What all hosts together have sent to one instance and not committed | 1 GiB, then `RESOURCE_EXHAUSTED` |

## What it does not do

- **It deletes nothing by itself.** When a removal never arrives, because the host ended first, the rows stay.
- It does not know what a partition or a section stands for, nor which host wrote it last.
- It gives no list of what it keeps.

## Building from source

```shell
git clone https://github.com/TSSArt/Xtate.Persistence.Server.git
cd Xtate.Persistence.Server
dotnet restore
dotnet build Xtate.Persistence.Server.sln
dotnet test Xtate.Persistence.Server.sln
```

The tests need an installed PostgreSQL (`winget install PostgreSQL.PostgreSQL.19`) and nothing else: no service, database, role or variable.
`TestPostgres` finds its programs in `PATH` or in the usual directories and starts a server for the run, with its data in the temporary
files; the end of the run removes it, and the next run what a killed one left. Each test has a schema `xs_<random>`. Without an
installed PostgreSQL the tests of the database are inconclusive, which is not a pass.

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
| 34200–34299 | `PairStore` |
| 34300–34399 | `PersistenceEndpoint` |
| 34400–34499 | `PersistenceDatabase` |

## Contributing

Contributions are welcome. Read the [repository guide](.agents/AGENTS.md), follow `.editorconfig`, and add focused tests for a changed
behaviour.

Use [GitHub Issues](https://github.com/TSSArt/Xtate.Persistence.Server/issues) for bug reports and feature requests.

## License

Xtate.Persistence.Server is licensed under the [GNU Affero General Public License v3.0 or later](LICENSE).
