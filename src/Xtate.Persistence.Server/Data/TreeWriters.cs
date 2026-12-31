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

using Microsoft.Extensions.Logging;
using Npgsql;

namespace Xtate.Persistence.Server;

/// <summary>
///     Knows for which host each tree is open. Only that host reads, writes and removes what the tree keeps; it changes
///     when the application allows another one to open it.
/// </summary>
internal sealed partial class TreeWriters(NpgsqlDataSource dataSource, AccessQuestions questions, ILogger<TreeWriters> logger)
{
	/// <summary>
	///     Whether the tree of the state machine is open for the host; it stays so until the transaction ends.
	/// </summary>
	/// <returns><c>null</c>: the state machine is not known.</returns>
	public static async Task<bool?> IsOpen(NpgsqlTransaction transaction, Caller caller, string sessionId, CancellationToken token) =>
		await transaction.Command(
			@"select host = @host from tree where tenant_id = @tenant and root_id = (select root_id from machine where tenant_id = @tenant and session_id = @session) for share",
			(@"tenant", caller.Tenant), (@"session", sessionId), (@"host", caller.Name)).Scalar(token) as bool?;

	/// <summary>
	///     Opens the tree of the state machine for the host, when the application allows it. The answer may be
	///     out of date when it arrives: it counts only when nobody changed the tree since the question was asked.
	///     <para>What an earlier tree with the same root left behind is deleted: its removal did not arrive.</para>
	/// </summary>
	/// <returns>The answer; without a tree the host may not use the state machine.</returns>
	/// <exception cref="Grpc.Core.RpcException">There is no answer now.</exception>
	public async Task<SessionContext> Open(Caller caller, string sessionId, CancellationToken token)
	{
		string? root = null;

		while (true)
		{
			var seenVersion = await VersionOf(caller, sessionId, root, token);
			var answer = await questions.Ask(caller, sessionId, token);

			if (answer.Tree is not { } tree)
			{
				LogRefused(logger, caller.Name, sessionId, answer.OwnerAddress);

				return answer;
			}

			if (await TryOpen(caller, sessionId, tree, seenVersion, token))
			{
				return answer;
			}

			// Of a state machine that was not known, the version of its tree could not be seen the first time.
			root = tree.Root;
			LogAskedAgain(logger, root, caller.Name);
		}
	}

	/// <summary>The version of the tree of the state machine, or, when that is not known, of the tree with the root.</summary>
	private async Task<Guid?> VersionOf(Caller caller, string sessionId, string? root, CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		return await transaction.Command(
			@"select version from tree where tenant_id = @tenant and root_id = coalesce(@root, (select root_id from machine where tenant_id = @tenant and session_id = @session))",
			(@"tenant", caller.Tenant), (@"session", sessionId), (@"root", (object?)root ?? DBNull.Value)).Scalar(token) as Guid?;
	}

	/// <returns><c>false</c>: the tree is another one than the question was about.</returns>
	private async Task<bool> TryOpen(Caller caller,
									 string sessionId,
									 ConfirmedTree tree,
									 Guid? seenVersion,
									 CancellationToken token)
	{
		await using var connection = await dataSource.OpenConnectionAsync(token);
		await using var transaction = await connection.BeginTransactionAsync(token);

		(string, object?)[] parameters = [(@"tenant", caller.Tenant), (@"root", tree.Root), (@"tree", tree.TreeId), (@"host", caller.Name)];

		var isAdded = seenVersion is null &&
					  await transaction.Command(@"insert into tree (tenant_id, root_id, tree_id, host) values (@tenant, @root, @tree, @host) on conflict do nothing", parameters).Execute(token) > 0;

		var rows = await transaction.Command(@"select tree_id, host, version from tree where tenant_id = @tenant and root_id = @root for update", parameters[..2])
									.Read(static reader => (TreeId: reader.GetGuid(0), Host: reader.GetString(1), Version: reader.GetGuid(2)), token);

		if (rows.Count == 0)
		{
			return false;
		}

		var current = rows[0];
		var isLeftOver = current.TreeId != tree.TreeId;
		var isChanged = isLeftOver || current.Host != caller.Name;

		if (isChanged && current.Version != seenVersion)
		{
			return false;
		}

		if (isLeftOver)
		{
			await transaction.Command(@"delete from machine where tenant_id = @tenant and root_id = @root", parameters[..2]).Execute(token);
		}

		// The version is new also when the answer confirms what the row says: an older answer that says otherwise is still
		// on its way perhaps.
		await transaction.Command(@"update tree set tree_id = @tree, host = @host, version = gen_random_uuid() where tenant_id = @tenant and root_id = @root", parameters).Execute(token);

		(string, object?)[] machine = [(@"tenant", caller.Tenant), (@"root", tree.Root), (@"session", sessionId)];

		// A session that was in another tree is a new state machine now.
		await transaction.Command(@"delete from machine where tenant_id = @tenant and session_id = @session and root_id <> @root", machine).Execute(token);
		await transaction.Command(@"insert into machine (tenant_id, session_id, root_id) values (@tenant, @session, @root) on conflict do nothing", machine).Execute(token);
		await transaction.CommitAsync(token);

		if (isLeftOver)
		{
			LogLeftOver(logger, tree.Root, caller.Name);
		}

		if (isAdded || isChanged)
		{
			LogOpened(logger, tree.Root, caller.Name);
		}

		return true;
	}

	[LoggerMessage(EventId = 34101, Level = LogLevel.Debug, Message = "The tree {RootScxmlSessionId} is open for the host {Host}.")]
	private static partial void LogOpened(ILogger logger, string rootScxmlSessionId, string host);

	[LoggerMessage(EventId = 34102, Level = LogLevel.Warning, Message = "The host {Host} may not use what the state machine {ScxmlSessionId} keeps: the owner is {Owner}.")]
	private static partial void LogRefused(ILogger logger, string host, string scxmlSessionId, string? owner);

	[LoggerMessage(EventId = 34103, Level = LogLevel.Information, Message = "The tree {RootScxmlSessionId} changed while it was asked about for the host {Host}: it is asked again.")]
	private static partial void LogAskedAgain(ILogger logger, string rootScxmlSessionId, string host);

	[LoggerMessage(EventId = 34104, Level = LogLevel.Warning, Message = "The host {Host} has a new tree {RootScxmlSessionId}: what an earlier one with this root left behind is deleted.")]
	private static partial void LogLeftOver(ILogger logger, string rootScxmlSessionId, string host);
}
