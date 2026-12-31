// Copyright © 2019-2026 Sergii Artemenko
// 
// This file is part of the Xtate project. <https://xtate.net/>
// 
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published
// by the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// 
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
// 
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Xtate.Persistence.Server;

/// <summary>
///     The pairs of the storages. Every call checks in its own transaction that the tree is open for the host, so what
///     one host wrote before another one takes the tree over is there for the other one, and nothing comes later. Every
///     transaction locks the tree first, then the storage.
/// </summary>
internal sealed partial class PairStore(NpgsqlDataSource dataSource, ILogger<PairStore> logger)
{
	/// <returns>The storage as it is now; <c>null</c>: the tree is not open for the host.</returns>
	public async Task<StorageSnapshot?> Read(Caller caller, string sessionId, string key, CancellationToken token)
	{
		var connection = await dataSource.OpenConnectionAsync(token);
		NpgsqlTransaction? transaction = null;
		StorageSnapshot? snapshot = null;

		try
		{
			// One snapshot for all: nobody waits for a host that reads slowly.
			transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);

			var rows = await transaction.Command(
				@"select s.id, s.check_point from machine m
				  join tree t on t.tenant_id = m.tenant_id and t.root_id = m.root_id
				  left join storage s on s.tenant_id = m.tenant_id and s.session_id = m.session_id and s.key = @key
				  where m.tenant_id = @tenant and m.session_id = @session and t.host = @host",
				(@"tenant", caller.Tenant), (@"session", sessionId), (@"key", key), (@"host", caller.Name)).Read(
				static reader => (Id: reader.GetFieldValue<long?>(0), CheckPoint: reader.GetFieldValue<Guid?>(1)), token);

			if (rows.Count > 0)
			{
				snapshot = new StorageSnapshot(transaction, rows[0].Id, rows[0].CheckPoint ?? CheckPoint.None);
			}

			return snapshot;
		}
		finally
		{
			if (snapshot is null)
			{
				if (transaction is not null)
				{
					await transaction.DisposeAsync();
				}

				await connection.DisposeAsync();
			}
		}
	}

	/// <summary>Writes the check point as a whole, or nothing.</summary>
	public async Task<WriteOutcome> Write(Caller caller,
										  string sessionId,
										  string key,
										  CheckPoint checkPoint,
										  CheckPointChanges changes,
										  CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		if (await TreeWriters.IsOpen(transaction, caller, sessionId, token) is not true)
		{
			return WriteOutcome.NotOpen;
		}

		var (storageId, last) = await LockStorage(transaction, caller, sessionId, key, token);

		if (!checkPoint.MayFollow(last))
		{
			LogAnotherWriter(logger, caller.Name, sessionId, key, last);

			return WriteOutcome.AnotherWriter;
		}

		if (changes.RemovedRanges is { Firsts.Length: > 0 } removed)
		{
			await transaction.Command(
				@"delete from pair using unnest(@firsts, @ends) as removed(first_name, end_name)
				  where storage_id = @storage and name >= first_name and name < end_name",
				(@"storage", storageId), (@"firsts", removed.Firsts), (@"ends", removed.Ends)).Execute(token);
		}

		if (changes.RemovedNames is { Length: > 0 } removedNames)
		{
			await transaction.Command(@"delete from pair where storage_id = @storage and name = any(@names)", (@"storage", storageId), (@"names", removedNames)).Execute(token);
		}

		if (changes.SetPairs is { Names.Length: > 0 } set)
		{
			await transaction.Command(
				@"insert into pair (storage_id, name, value) select @storage, * from unnest(@names, @values)
				  on conflict (storage_id, name) do update set value = excluded.value",
				(@"storage", storageId), (@"names", set.Names), (@"values", set.Values)).Execute(token);
		}

		await transaction.Command(@"update storage set check_point = @checkPoint where id = @storage", (@"storage", storageId), (@"checkPoint", checkPoint.Id)).Execute(token);
		await transaction.CommitAsync(token);

		return WriteOutcome.Written;
	}

	/// <summary>
	///     Removes the storage; without a <paramref name="key" /> all of the state machine, and with a root its whole tree.
	/// </summary>
	/// <returns><c>false</c>: the tree is not open for the host. What is not known is removed already.</returns>
	public async Task<bool> Remove(Caller caller, string sessionId, string? key, CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		// The writes of the tree hold it shared: none of them is under way while its row goes.
		await transaction.Command(@"select from tree where tenant_id = @tenant and root_id = @session for update", (@"tenant", caller.Tenant), (@"session", sessionId)).Execute(token);

		if (await TreeWriters.IsOpen(transaction, caller, sessionId, token) is not { } isOpen)
		{
			return true;
		}

		if (!isOpen)
		{
			return false;
		}

		(string, object?)[] parameters = [(@"tenant", caller.Tenant), (@"session", sessionId), (@"key", key)];

		if (key is not null)
		{
			await transaction.Command(@"delete from storage where tenant_id = @tenant and session_id = @session and key = @key", parameters).Execute(token);
		}
		else if (await transaction.Command(@"delete from tree where tenant_id = @tenant and root_id = @session", parameters[..2]).Execute(token) == 0)
		{
			await transaction.Command(@"delete from machine where tenant_id = @tenant and session_id = @session", parameters[..2]).Execute(token);
		}

		await transaction.CommitAsync(token);
		LogRemoved(logger, caller.Name, key ?? @"*", sessionId);

		return true;
	}

	/// <summary>The storage, locked until the transaction ends. A new one is there only when the transaction is committed.</summary>
	private static async Task<(long Id, Guid CheckPoint)> LockStorage(NpgsqlTransaction transaction,
																	 Caller caller,
																	 string sessionId,
																	 string key,
																	 CancellationToken token)
	{
		(string, object?)[] parameters = [(@"tenant", caller.Tenant), (@"session", sessionId), (@"key", key), (@"none", CheckPoint.None)];

		while (true)
		{
			var rows = await transaction.Command(@"select id, check_point from storage where tenant_id = @tenant and session_id = @session and key = @key for update", parameters[..3])
										.Read(static reader => (reader.GetInt64(0), reader.GetGuid(1)), token);

			if (rows.Count > 0)
			{
				return rows[0];
			}

			await transaction.Command(@"insert into storage (tenant_id, session_id, key, check_point) values (@tenant, @session, @key, @none) on conflict do nothing", parameters).Execute(token);
		}
	}

	[LoggerMessage(
		EventId = 34201, Level = LogLevel.Error,
		Message = "The host {Host} writes the storage {Key} of the state machine {ScxmlSessionId}, but its last check point {CheckPoint} is none the host knows: the write is refused.")]
	private static partial void LogAnotherWriter(ILogger logger,
												 string host,
												 string scxmlSessionId,
												 string key,
												 Guid checkPoint);

	[LoggerMessage(EventId = 34202, Level = LogLevel.Debug, Message = "The host {Host} removed the storage {Key} of the state machine {ScxmlSessionId}.")]
	private static partial void LogRemoved(ILogger logger, string host, string key, string scxmlSessionId);
}
