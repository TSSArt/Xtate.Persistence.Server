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

using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Xtate.Persistence.Protocol;
using PersistenceBase = Xtate.Persistence.Protocol.Persistence.PersistenceBase;

namespace Xtate.Persistence.Server;

/// <summary>
///     The gRPC interface for the hosts: checks what a host sends, has the application asked whether the host may use
///     the partition, and turns a refusal into the status of the call. The contract is in <c>persistence.proto</c>
///     and the README.
/// </summary>
internal sealed partial class PersistenceEndpoint(
	PairStore store,
	AccessQuestions questions,
	TimeProvider timeProvider,
	ILogger<PersistenceEndpoint> logger) : PersistenceBase
{
	/// <summary>The largest check point, as the host sends it.</summary>
	public const int MaxCheckPointSize = 64 * 1024 * 1024;

	/// <summary>About how much one part of an answer has.</summary>
	private const int PartSize = 64 * 1024;

	private const int CheckPointIdSize = 16;

	private const int MaxKeyLength = 64;

	/// <summary>How much of the check points that are not committed yet is held in memory, of all hosts together.</summary>
	private const long MaxHeldSize = 1024L * 1024 * 1024;

	/// <summary>How long a call may take. What a host sends ahead is held in memory, and what it reads holds a connection.</summary>
	private static readonly TimeSpan CallTime = TimeSpan.FromMinutes(1);

	private long _heldSize;

	public override async Task Read(StorageId request, IServerStreamWriter<ReadPart> responseStream, ServerCallContext context)
	{
		Require(request);

		await Limited(
			context, async token =>
					 {
						 await questions.RequireAllowed(CallerOf(context), request.Partition, token);

						 await using var snapshot = await store.Read(CallerOf(context), request.Partition, SectionOf(request), request.Key, token);
						 await Send(snapshot, responseStream, token);
					 });
	}

	public override async Task<Done> Write(IAsyncStreamReader<WritePart> requestStream, ServerCallContext context)
	{
		var size = 0L;

		try
		{
			await Limited(
				context, async token =>
						 {
							 var storage = (await ReadPart(requestStream, token)).Start ?? throw Invalid(nameof(WritePart.Start));
							 Require(storage);

							 var changes = new CheckPointChanges();
							 WritePart part;

							 while ((part = await ReadPart(requestStream, token)).KindCase == WritePart.KindOneofCase.Changes)
							 {
								 var partSize = part.CalculateSize();
								 size += partSize;
								 var isFull = Interlocked.Add(ref _heldSize, partSize) > MaxHeldSize;

								 if (size > MaxCheckPointSize)
								 {
									 LogTooLarge(logger, CallerOf(context).Name, storage.Partition, SectionOf(storage), storage.Key, MaxCheckPointSize);

									 throw Invalid(nameof(WritePart.Changes));
								 }

								 if (isFull)
								 {
									 LogFull(logger, CallerOf(context).Name, MaxHeldSize);

									 throw new RpcException(new Status(StatusCode.ResourceExhausted, Resources.ErrorMessage_TooManyWrites));
								 }

								 foreach (var change in part.Changes.Items)
								 {
									 Add(changes, change);
								 }
							 }

							 await Write(context, storage, CheckPointOf(part.Commit ?? throw Invalid(nameof(WritePart.Commit))), changes, token);
						 });
		}
		finally
		{
			Interlocked.Add(ref _heldSize, -size);
		}

		return new Done();
	}

	/// <summary>What is not there is removed already, whoever asks: also when the answer about its removal was lost.</summary>
	public override async Task<Done> Remove(RemoveRequest request, ServerCallContext context)
	{
		RequireId(request.Partition, Identifier.MaxPartitionLength, nameof(request.Partition));

		if (request.HasSection)
		{
			RequireId(request.Section, Identifier.MaxSectionLength, nameof(request.Section));
		}

		if (request.HasKey)
		{
			RequireId(request.Key, MaxKeyLength, nameof(request.Key));
		}

		var section = request.HasSection ? request.Section : null;
		var key = request.HasKey ? request.Key : null;

		await Limited(
			context, async token =>
					 {
						 if (await store.Has(CallerOf(context), request.Partition, section, key, token))
						 {
							 await questions.RequireAllowed(CallerOf(context), request.Partition, token);
							 await store.Remove(CallerOf(context), request.Partition, section, key, token);
						 }
					 });

		return new Done();
	}

	/// <summary>Asks only now, when all of it is here: a host that lost the partition meanwhile may not write.</summary>
	private async Task Write(ServerCallContext context,
							 StorageId storage,
							 CheckPoint checkPoint,
							 CheckPointChanges changes,
							 CancellationToken token)
	{
		await questions.RequireAllowed(CallerOf(context), storage.Partition, token);

		if (!await store.Write(CallerOf(context), storage.Partition, SectionOf(storage), storage.Key, checkPoint, changes, token))
		{
			throw new RpcException(new Status(StatusCode.Aborted, Resources.ErrorMessage_CheckPointFollowsAnotherOne));
		}
	}

	private static async Task Send(StorageSnapshot snapshot, IServerStreamWriter<ReadPart> responseStream, CancellationToken token)
	{
		var part = new ReadPart { CheckPoint = snapshot.CheckPoint == CheckPoint.None ? ByteString.Empty : ByteString.CopyFrom(snapshot.CheckPoint.ToByteArray(bigEndian: true)) };
		var size = 0;

		await foreach (var (name, value) in snapshot.ReadPairs(token))
		{
			part.Pairs.Add(new Pair { Name = UnsafeByteOperations.UnsafeWrap(name), Value = UnsafeByteOperations.UnsafeWrap(value) });
			size += name.Length + value.Length;

			if (size >= PartSize)
			{
				await responseStream.WriteAsync(part, token);

				part = new ReadPart();
				size = 0;
			}
		}

		await responseStream.WriteAsync(part, token);
	}

	/// <summary>
	///     Does the work of a call in <see cref="CallTime" />: after it nothing is written any more, and nothing is held for a
	///     host that is slow or gone.
	/// </summary>
	private async Task Limited(ServerCallContext context, Func<CancellationToken, Task> work)
	{
		using var limit = new CancellationTokenSource(CallTime, timeProvider);
		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, limit.Token);

		try
		{
			await work(cancellation.Token);
		}
		catch (Exception) when (limit.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
		{
			LogGivenUp(logger, CallerOf(context).Name, context.Method, CallTime.TotalSeconds);

			throw new RpcException(new Status(StatusCode.DeadlineExceeded, Resources.ErrorMessage_CallTookTooLong));
		}
	}

	private static async Task<WritePart> ReadPart(IAsyncStreamReader<WritePart> requestStream, CancellationToken token) =>
		await requestStream.MoveNext(token) ? requestStream.Current : throw Invalid(nameof(WritePart.Commit));

	private static Caller CallerOf(ServerCallContext context) => AccessQuestions.CallerOf(context.GetHttpContext());

	private static void Add(CheckPointChanges changes, Change change)
	{
		switch (change.KindCase)
		{
			case Change.KindOneofCase.Set when change.Set.Value.IsEmpty:
				changes.Remove(NameOf(change.Set.Name));

				break;

			case Change.KindOneofCase.Set:
				changes.Set(NameOf(change.Set.Name), change.Set.Value.ToByteArray());

				break;

			case Change.KindOneofCase.RemoveAll when change.RemoveAll.Length <= CheckPointChanges.MaxNameLength:
				changes.RemoveAll(change.RemoveAll.ToByteArray());

				break;

			default: throw Invalid(nameof(Change));
		}
	}

	private static byte[] NameOf(ByteString name) => name.Length is > 0 and <= CheckPointChanges.MaxNameLength ? name.ToByteArray() : throw Invalid(nameof(Pair.Name));

	private static CheckPoint CheckPointOf(Commit commit)
	{
		var checkPoint = new CheckPoint(IdOf(commit.CheckPoint), [.. commit.After.Select(static id => id.IsEmpty ? CheckPoint.None : IdOf(id))]);

		return checkPoint.After.Count > 0 && !checkPoint.MayFollow(checkPoint.Id) ? checkPoint : throw Invalid(nameof(Commit.After));
	}

	private static Guid IdOf(ByteString id) =>
		id.Length == CheckPointIdSize && new Guid(id.Span, bigEndian: true) is var value && value != CheckPoint.None ? value : throw Invalid(nameof(Commit.CheckPoint));

	private static void Require(StorageId storage)
	{
		RequireId(storage.Partition, Identifier.MaxPartitionLength, nameof(storage.Partition));
		RequireId(storage.Key, MaxKeyLength, nameof(storage.Key));

		if (storage.HasSection)
		{
			RequireId(storage.Section, Identifier.MaxSectionLength, nameof(storage.Section));
		}
	}

	/// <summary><see langword="null" /> for a storage in the partition itself.</summary>
	private static string? SectionOf(StorageId storage) => storage.HasSection ? storage.Section : null;

	private static void RequireId(string id, int maxLength, string name)
	{
		if (!Identifier.IsValid(id, maxLength))
		{
			throw Invalid(name);
		}
	}

	private static RpcException Invalid(string name) => new(new Status(StatusCode.InvalidArgument, Res.Format(Resources.ErrorMessage_InvalidValue, name)));

	[LoggerMessage(EventId = 34301, Level = LogLevel.Information, Message = "The call {Method} of the host {Host} is given up: it is not done after {Seconds} seconds.")]
	private static partial void LogGivenUp(ILogger logger,
										   string host,
										   string method,
										   double seconds);

	[LoggerMessage(EventId = 34303, Level = LogLevel.Error, Message = "A check point of the host {Host} is refused for now: those that are not committed yet have {MaxSize} bytes together.")]
	private static partial void LogFull(ILogger logger, string host, long maxSize);

	[LoggerMessage(
		EventId = 34302, Level = LogLevel.Error,
		Message = "The host {Host} writes a check point of the storage {Key} of the section {Section} of the partition {Partition} that is larger than {MaxSize} bytes: it is refused.")]
	private static partial void LogTooLarge(ILogger logger,
											string host,
											string partition,
											string? section,
											string key,
											int maxSize);
}
