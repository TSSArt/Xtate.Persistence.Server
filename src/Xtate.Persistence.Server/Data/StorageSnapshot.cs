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

using System.Runtime.CompilerServices;
using Npgsql;

namespace Xtate.Persistence.Server;

/// <summary>A storage as it is after one of its check points, whatever is written while it is read.</summary>
/// <param name="transaction">The transaction whose snapshot is read. This object ends it with its connection.</param>
/// <param name="storageId">The storage; <c>null</c>: it was never written.</param>
/// <param name="checkPoint">Its last check point.</param>
internal sealed class StorageSnapshot(NpgsqlTransaction transaction, long? storageId, Guid checkPoint) : IAsyncDisposable
{
	private readonly NpgsqlConnection _connection = transaction.Connection!;

	/// <summary>The last check point; <see cref="CheckPoint.None" />: it was never written.</summary>
	public Guid CheckPoint => checkPoint;

#region Interface IAsyncDisposable

	public async ValueTask DisposeAsync()
	{
		await transaction.DisposeAsync();
		await _connection.DisposeAsync();
	}

#endregion

	public async IAsyncEnumerable<(byte[] Name, byte[] Value)> ReadPairs([EnumeratorCancellation] CancellationToken token)
	{
		if (storageId is null)
		{
			yield break;
		}

		await using var command = transaction.Command(sql: @"select name, value from pair where storage_id = @storage", (@"storage", storageId));
		await using var reader = await command.ExecuteReaderAsync(token);

		while (await reader.ReadAsync(token))
		{
			yield return (reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1));
		}
	}
}
