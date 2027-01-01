// Copyright © 2019-2027 Sergii Artemenko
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
///     The pairs of the storages. That the caller may use the partition is decided before. What is guarded here is the
///     order of the check points: one that does not follow the last one is not written. A caller sees its tenant only.
/// </summary>
internal sealed partial class PairStore(NpgsqlDataSource dataSource, ILogger<PairStore> logger)
{
	/// <summary>The storage as it is now.</summary>
	public async Task<StorageSnapshot> Read(Caller caller,
											string partition,
											string? section,
											string key,
											CancellationToken token)
	{
		var connection = await dataSource.OpenConnectionAsync(token);
		NpgsqlTransaction? transaction = null;
		StorageSnapshot? snapshot = null;

		try
		{
			// One snapshot for all: nobody waits for a host that reads slowly.
			transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);

			var rows = await transaction.Command(
											sql: @"select id, check_point from storage where tenant_id = @tenant and partition = @partition and section = @section and key = @key",
											(@"tenant", TenantOf(caller)), (@"partition", partition), (@"section", SectionOf(section)), (@"key", key))
										.Read(static reader => (Id: reader.GetInt64(0), CheckPoint: reader.GetGuid(1)), token);

			snapshot = rows.Count > 0 ? new StorageSnapshot(transaction, rows[0].Id, rows[0].CheckPoint) : new StorageSnapshot(transaction, storageId: null, CheckPoint.None);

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
	/// <returns><c>false</c>: the storage has a last check point this one may not follow, somebody else wrote.</returns>
	public async Task<bool> Write(Caller caller,
								  string partition,
								  string? section,
								  string key,
								  CheckPoint checkPoint,
								  CheckPointChanges changes,
								  CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		var (storageId, last) = await LockStorage(transaction, caller, partition, section, key, token);

		if (!checkPoint.MayFollow(last))
		{
			LogAnotherWriter(logger, caller.Name, caller.TenantId, partition, section, key, last);

			return false;
		}

		if (changes.RemovedRanges is { Firsts.Length: > 0 } removed)
		{
			await transaction.Command(
								 sql: @"delete from pair using unnest(@firsts, @ends) as removed(first_name, end_name)
				  where storage_id = @storage and name >= first_name and name < end_name",
								 (@"storage", storageId), (@"firsts", removed.Firsts), (@"ends", removed.Ends))
							 .Execute(token);
		}

		if (changes.RemovedNames is { Length: > 0 } removedNames)
		{
			await transaction.Command(sql: @"delete from pair where storage_id = @storage and name = any(@names)", (@"storage", storageId), (@"names", removedNames)).Execute(token);
		}

		if (changes.SetPairs is { Names.Length: > 0 } set)
		{
			await transaction.Command(
								 sql: @"insert into pair (storage_id, name, value) select @storage, * from unnest(@names, @values)
				  on conflict (storage_id, name) do update set value = excluded.value",
								 (@"storage", storageId), (@"names", set.Names), (@"values", set.Values))
							 .Execute(token);
		}

		await transaction.Command(sql: @"update storage set check_point = @checkPoint, updated_at = now() where id = @storage", (@"storage", storageId), (@"checkPoint", checkPoint.Id)).Execute(token);
		await transaction.CommitAsync(token);

		return true;
	}

	/// <summary>Whether there is anything that <see cref="Remove" /> would remove.</summary>
	public async Task<bool> Has(Caller caller,
								string partition,
								string? section,
								string? key,
								CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		var (condition, parameters) = Matching(caller, partition, section, key);

		return await transaction.Command(@$"select exists (select from storage where {condition})", parameters).Scalar(token) is true;
	}

	/// <summary>
	///     Removes the storage; without a <paramref name="key" /> all of the section, and without a
	///     <paramref name="section" /> too all of the partition with its sections.
	/// </summary>
	public async Task Remove(Caller caller,
							 string partition,
							 string? section,
							 string? key,
							 CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		var (condition, parameters) = Matching(caller, partition, section, key);
		var count = await transaction.Command(@$"delete from storage where {condition}", parameters).Execute(token);
		await transaction.CommitAsync(token);

		LogRemoved(logger, caller.Name, caller.TenantId, key ?? @"*", partition, section, count);
	}

	/// <summary>What the database has for the tenant: a unique key takes no null.</summary>
	private static string TenantOf(Caller caller) => caller.TenantId ?? string.Empty;

	/// <summary>What the database has for a storage in the partition itself.</summary>
	private static string SectionOf(string? section) => section ?? string.Empty;

	/// <summary>The storages a removal is about: one, those of a section, or those of the partition.</summary>
	private static (string Condition, (string, object?)[] Parameters) Matching(Caller caller,
																			   string partition,
																			   string? section,
																			   string? key)
	{
		var condition = @"tenant_id = @tenant and partition = @partition";
		List<(string, object?)> parameters = [(@"tenant", TenantOf(caller)), (@"partition", partition)];

		if (section is not null || key is not null)
		{
			condition += @" and section = @section";
			parameters.Add((@"section", SectionOf(section)));
		}

		if (key is not null)
		{
			condition += @" and key = @key";
			parameters.Add((@"key", key));
		}

		return (condition, [.. parameters]);
	}

	/// <summary>The storage, locked until the transaction ends. A new one is there only when the transaction is committed.</summary>
	private static async Task<(long Id, Guid CheckPoint)> LockStorage(NpgsqlTransaction transaction,
																	  Caller caller,
																	  string partition,
																	  string? section,
																	  string key,
																	  CancellationToken token)
	{
		(string, object?)[] parameters = [(@"tenant", TenantOf(caller)), (@"partition", partition), (@"section", SectionOf(section)), (@"key", key), (@"none", CheckPoint.None)];

		while (true)
		{
			var rows = await transaction.Command(
											sql: @"select id, check_point from storage where tenant_id = @tenant and partition = @partition and section = @section and key = @key for update",
											parameters[..4])
										.Read(static reader => (reader.GetInt64(0), reader.GetGuid(1)), token);

			if (rows.Count > 0)
			{
				return rows[0];
			}

			await transaction.Command(
								 sql: @"insert into storage (tenant_id, partition, section, key, check_point) values (@tenant, @partition, @section, @key, @none) on conflict do nothing", parameters)
							 .Execute(token);
		}
	}

	[LoggerMessage(
		EventId = 34201, Level = LogLevel.Error,
		Message =
			"The host {Host} writes the storage {Key} of the section {Section} of the partition {Partition} of the tenant {Tenant}, but its last check point {CheckPoint} is none the host knows: the write is refused.")]
	private static partial void LogAnotherWriter(ILogger logger,
												 string host,
												 string? tenant,
												 string partition,
												 string? section,
												 string key,
												 Guid checkPoint);

	[LoggerMessage(
		EventId = 34202, Level = LogLevel.Debug,
		Message = "The host {Host} removed the storage {Key} of the section {Section} of the partition {Partition} of the tenant {Tenant}: {Count} were there.")]
	private static partial void LogRemoved(ILogger logger,
										   string host,
										   string? tenant,
										   string key,
										   string partition,
										   string? section,
										   int count);
}
