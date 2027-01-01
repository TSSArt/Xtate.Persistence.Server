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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xtate.Persistence.Protocol;
using PersistenceClient = Xtate.Persistence.Protocol.Persistence.PersistenceClient;

namespace Xtate.Persistence.Server.Test;

/// <summary>Calls the server as a host does, one check point at a time, with names and values that are text.</summary>
internal sealed class TestHostClient : IDisposable
{
	private readonly GrpcChannel _channel;

	private readonly PersistenceClient _client;

	private readonly Metadata _headers;

	public TestHostClient(HttpMessageHandler handler, string key, string url) : this(handler, new Metadata { { "authorization", "Bearer " + key } }, url) { }

	public TestHostClient(HttpMessageHandler handler, Metadata headers, string url)
	{
		_channel = GrpcChannel.ForAddress(url, new GrpcChannelOptions { HttpHandler = handler, MaxReceiveMessageSize = null });
		_client = new PersistenceClient(_channel);
		_headers = headers;
	}

#region Interface IDisposable

	public void Dispose() => _channel.Dispose();

#endregion

	public static Change Set(string name, string value) => new() { Set = new Pair { Name = Bytes(name), Value = Bytes(value) } };

	public static Change Set(ByteString name, ByteString value) => new() { Set = new Pair { Name = name, Value = value } };

	public static Change Remove(string name) => Set(name, value: "");

	public static Change RemoveAll(string prefix) => new() { RemoveAll = Bytes(prefix) };

	/// <summary>The last check point and the pairs, as <c>name=value</c> in the order of the names.</summary>
	public async Task<(Guid CheckPoint, string Pairs)> Read(string partition, string key = "ctx", string? section = null)
	{
		using var call = _client.Read(Id(partition, section, key), _headers);
		var parts = new List<ReadPart>();

		await foreach (var part in call.ResponseStream.ReadAllAsync())
		{
			parts.Add(part);
		}

		var checkPoint = parts[0].CheckPoint.IsEmpty ? Guid.Empty : new Guid(parts[0].CheckPoint.Span, bigEndian: true);
		var pairs = from part in parts from pair in part.Pairs select pair.Name.ToStringUtf8() + "=" + pair.Value.ToStringUtf8();

		return (checkPoint, string.Join(separator: ",", pairs.Order(StringComparer.Ordinal)));
	}

	/// <summary>Writes a check point after the given one and returns its id.</summary>
	public Task<Guid> Write(string partition, Guid after, params Change[] changes) => Write(partition, [after], changes);

	public Task<Guid> Write(string partition, Guid[] after, params Change[] changes) => Write(Id(partition, section: null, key: "ctx"), after, changes);

	/// <summary>Writes the first check point of a storage in a section.</summary>
	public Task<Guid> WriteSection(string partition, string section, params Change[] changes) => Write(Id(partition, section, key: "ctx"), [Guid.Empty], changes);

	private async Task<Guid> Write(StorageId storage, Guid[] after, Change[] changes)
	{
		var checkPoint = Guid.NewGuid();
		using var call = _client.Write(_headers);

		// The server may refuse the call while it is still sent: only the response has the status, the write under way is
		// cancelled or never ends.
		_ = SendAll();
		await call.ResponseAsync;

		return checkPoint;

		async Task SendAll()
		{
			await Send(call, storage, changes);
			await Commit(call, checkPoint, after);
		}
	}

	/// <summary>Sends everything but the commit.</summary>
	public async Task<AsyncClientStreamingCall<WritePart, Done>> Begin(string partition, params Change[] changes)
	{
		var call = _client.Write(_headers);

		await Send(call, Id(partition, section: null, key: "ctx"), changes);

		return call;
	}

	private static async Task Send(AsyncClientStreamingCall<WritePart, Done> call, StorageId storage, Change[] changes)
	{
		await call.RequestStream.WriteAsync(new WritePart { Start = storage });

		foreach (var chunk in changes.Chunk(1000))
		{
			await call.RequestStream.WriteAsync(new WritePart { Changes = new Changes { Items = { chunk } } });
		}
	}

	/// <summary>Sends the commit and ends what is sent.</summary>
	public static async Task Commit(AsyncClientStreamingCall<WritePart, Done> call, Guid checkPoint, params Guid[] after)
	{
		await call.RequestStream.WriteAsync(new WritePart { Commit = new Commit { CheckPoint = Bytes(checkPoint), After = { after.Select(Bytes) } } });
		await call.RequestStream.CompleteAsync();
	}

	public async Task Remove(string partition, string? key, string? section = null)
	{
		var request = new RemoveRequest { Partition = partition };

		if (section is not null)
		{
			request.Section = section;
		}

		if (key is not null)
		{
			request.Key = key;
		}

		await _client.RemoveAsync(request, _headers, cancellationToken: CancellationToken.None);
	}

	/// <summary>The status the call ends with, and the address of the owner it names.</summary>
	public static async Task<(StatusCode Status, string? Owner)> Refusal(Func<Task> call)
	{
		var exception = await Assert.ThrowsExactlyAsync<RpcException>(call);

		return (exception.StatusCode, exception.Trailers.GetValue("owner-address"));
	}

	private static StorageId Id(string partition, string? section, string key)
	{
		var id = new StorageId { Partition = partition, Key = key };

		if (section is not null)
		{
			id.Section = section;
		}

		return id;
	}

	private static ByteString Bytes(string text) => ByteString.CopyFrom(text, Encoding.UTF8);

	private static ByteString Bytes(Guid id) => id == Guid.Empty ? ByteString.Empty : ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}
