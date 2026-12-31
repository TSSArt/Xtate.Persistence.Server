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

using System;
using System.Linq;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xtate.Persistence.Protocol;
using static Xtate.Persistence.Server.Test.TestHostClient;

namespace Xtate.Persistence.Server.Test;

/// <summary>What the server keeps of the check points.</summary>
[TestClass]
public class StorageTest
{
	private const string Root = "root";

	private static readonly Guid Never = Guid.Empty;

	[TestMethod]
	public async Task NothingWritten_ReadsAsEmpty()
	{
		await using var server = await StartWithRoot();

		Assert.AreEqual((Never, ""), await server.A.Read(Root));
	}

	[TestMethod]
	public async Task CheckPoints_AreReadAsTheirLastState()
	{
		await using var server = await StartWithRoot();

		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"), Set(name: "b", value: "2"), Set(name: "c", value: "3"));
		var second = await server.A.Write(Root, first, Set(name: "a", value: "4"), Remove("b"), Set(name: "d", value: "5"));

		Assert.AreEqual((second, "a=4,c=3,d=5"), await server.A.Read(Root));
	}

	[TestMethod]
	public async Task ChangesOfOneCheckPoint_CountInTheirOrder()
	{
		await using var server = await StartWithRoot();
		var first = await server.A.Write(Root, Never, Set(name: "a1", value: "x"), Set(name: "a2", value: "x"), Set(name: "b", value: "x"), Set(name: "c", value: "x"));

		await server.A.Write(
			Root, first, Set(name: "a3", value: "lost"), RemoveAll("a"), Set(name: "a2", value: "new"), Set(name: "c", value: "lost"), Remove("c"), Remove("b"), Set(name: "b", value: "back"));

		Assert.AreEqual(expected: "a2=new,b=back", (await server.A.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task RemoveAllWithoutPrefix_RemovesEveryName()
	{
		await using var server = await StartWithRoot();
		var longest = Set(ByteString.CopyFrom([.. Enumerable.Repeat(byte.MaxValue, count: 2048)]), ByteString.CopyFromUtf8("x"));
		var first = await server.A.Write(Root, Never, longest, Set(name: "a", value: "x"));

		await server.A.Write(Root, first, RemoveAll(""));

		Assert.AreEqual(expected: 0, await server.Count("pair"));
	}

	[TestMethod]
	public async Task RemoveAll_WithThePrefixOfHighBytes_RemovesOnlyItsNames()
	{
		await using var server = await StartWithRoot();
		var value = ByteString.CopyFromUtf8("x");
		var first = await server.A.Write(Root, Never, Set(ByteString.CopyFrom(1, 0xFF), value), Set(ByteString.CopyFrom(1, 0xFF, 0xFF), value), Set(ByteString.CopyFrom(2), value));

		await server.A.Write(Root, first, new Change { RemoveAll = ByteString.CopyFrom(1, 0xFF) });

		Assert.AreEqual(expected: "\u0002=x", (await server.A.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task WithoutTheCommit_NothingIsWritten()
	{
		await using var server = await StartWithRoot();

		using (var call = await server.A.Begin(Root, Set(name: "a", value: "1")))
		{
			await call.RequestStream.CompleteAsync();
			Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => call.ResponseAsync));
		}

		Assert.AreEqual((Never, ""), await server.A.Read(Root));
	}

	[TestMethod]
	public async Task CheckPointAfterAnotherOne_IsRefused_AndNothingChanges()
	{
		await using var server = await StartWithRoot();
		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));

		Assert.AreEqual((StatusCode.Aborted, null), await Refusal(() => server.A.Write(Root, Never, Set(name: "a", value: "2"))));
		Assert.AreEqual((StatusCode.Aborted, null), await Refusal(() => server.A.Write(Root, Guid.NewGuid(), Set(name: "a", value: "2"))));
		Assert.AreEqual((first, "a=1"), await server.A.Read(Root));
	}

	[TestMethod]
	[DataRow(true)]
	[DataRow(false)]
	public async Task AttemptWithoutAnAnswer_TheNextOneFollowsWhetherItWasWrittenOrNot(bool isWritten)
	{
		await using var server = await StartWithRoot();
		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		var attempt = isWritten ? await server.A.Write(Root, first, Set(name: "a", value: "2")) : Guid.NewGuid();

		await server.A.Write(Root, [first, attempt], Set(name: "a", value: "2"));

		Assert.AreEqual(expected: "a=2", (await server.A.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task LargeCheckPoint_IsWrittenAndReadInParts()
	{
		await using var server = await StartWithRoot();
		var value = new string(c: 'x', count: 1000);

		await server.A.Write(Root, Never, [.. Enumerable.Range(start: 0, count: 5000).Select(i => Set("n" + i, value))]);

		Assert.AreEqual(expected: 5000, (await server.A.Read(Root)).Pairs.Split(',').Length);
	}

	[TestMethod]
	public async Task CheckPointOverTheLimit_IsRefused()
	{
		await using var server = await StartWithRoot();
		var value = ByteString.CopyFrom(new byte[1024 * 1024]);
		using var call = await server.A.Begin(Root);

		var refusal = await Refusal(async () =>
									{
										try
										{
											for (var i = 0; i < 65; i++)
											{
												await call.RequestStream.WriteAsync(new WritePart { Changes = new Changes { Items = { Set(ByteString.CopyFromUtf8("n" + i), value) } } });
											}
										}
										catch (Exception)
										{
											// The server ended the call: its status says why.
										}

										await call.ResponseAsync;
									});

		Assert.AreEqual((StatusCode.InvalidArgument, null), refusal);
		Assert.AreEqual(expected: 0, await server.Count("storage"));
	}

	[TestMethod]
	public async Task ValueOutOfItsRange_IsRefused()
	{
		await using var server = await StartWithRoot();

		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Write(Root, Never, Set(new string(c: 'n', count: 2049), value: "x"))));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Write(Root, Never, Set(name: "", value: "x"))));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Write(Root, after: [], Set(name: "a", value: "x"))));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Remove(Root, key: "")));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Read("")));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Read(Root, section: "")));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.WriteSection(Root, section: "", Set(name: "a", value: "x"))));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.WriteSection(Root, new string(c: 's', count: 513), Set(name: "a", value: "x"))));
		Assert.AreEqual((StatusCode.InvalidArgument, null), await Refusal(() => server.A.Remove(Root, key: null, section: "")));
	}

	[TestMethod]
	[Timeout(30000)]
	public async Task WriteThatIsNotCommittedInTime_IsGivenUp()
	{
		await using var server = await StartWithRoot();
		await server.A.Read(Root);
		using var call = await server.A.Begin(Root, Set(name: "a", value: "1"));
		var response = call.ResponseAsync;

		// The timer of the wait may begin after the clock moved: it is moved until it fires.
		while (!response.IsCompleted)
		{
			server.Clock.Advance(TimeSpan.FromMinutes(1));
			await Task.Yield();
		}

		Assert.AreEqual((StatusCode.DeadlineExceeded, null), await Refusal(() => response));
	}

	[TestMethod]
	public async Task RemovedStorage_IsEmpty_AndTheOthersStay()
	{
		await using var server = await StartWithRoot();
		await server.A.Write(Root, Never, Set(name: "a", value: "1"));

		await server.A.Remove(Root, key: "another");
		Assert.AreEqual(expected: "a=1", (await server.A.Read(Root)).Pairs);

		await server.A.Remove(Root, key: "ctx");
		Assert.AreEqual((Never, ""), await server.A.Read(Root));
		Assert.AreEqual(expected: 0, await server.Count("pair"));
	}

	[TestMethod]
	public async Task RemovedPartition_TakesItsStorages_AndLeavesTheOthers()
	{
		await using var server = await StartWithRoot();
		server.Access.Register(host: "a", partition: "another");
		await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		await server.A.Write(partition: "another", Never, Set(name: "a", value: "2"));

		await server.A.Remove(Root, key: null);
		await server.A.Remove(Root, key: null);

		Assert.AreEqual((Never, ""), await server.A.Read(Root));
		Assert.AreEqual(expected: "a=2", (await server.A.Read("another")).Pairs);
		Assert.AreEqual(expected: 1, await server.Count("storage"));
		Assert.AreEqual(expected: 1, await server.Count("pair"));
	}

	[TestMethod]
	public async Task Section_HasStoragesOfItsOwn_AndIsRemovedApart()
	{
		await using var server = await StartWithRoot();
		var longest = new string(c: 's', count: 512);
		await server.A.Write(Root, Never, Set(name: "a", value: "itself"));
		await server.A.WriteSection(Root, section: "one", Set(name: "a", value: "one"));
		await server.A.WriteSection(Root, section: longest, Set(name: "a", value: "longest"));

		Assert.AreEqual(expected: "a=itself", (await server.A.Read(Root)).Pairs);
		Assert.AreEqual(expected: "a=one", (await server.A.Read(Root, section: "one")).Pairs);
		Assert.AreEqual(expected: "a=longest", (await server.A.Read(Root, section: longest)).Pairs);

		await server.A.Remove(Root, key: null, section: "one");
		Assert.AreEqual((Never, ""), await server.A.Read(Root, section: "one"));
		Assert.AreEqual(expected: "a=longest", (await server.A.Read(Root, section: longest)).Pairs);

		await server.A.Remove(Root, key: "ctx");
		Assert.AreEqual((Never, ""), await server.A.Read(Root));
		Assert.AreEqual(expected: "a=longest", (await server.A.Read(Root, section: longest)).Pairs);

		await server.A.Remove(Root, key: "ctx", longest);
		Assert.AreEqual(expected: 0, await server.Count("storage"));
	}

	[TestMethod]
	public async Task RemovedPartition_TakesItsSections()
	{
		await using var server = await StartWithRoot();
		await server.A.WriteSection(Root, section: "one", Set(name: "a", value: "1"));
		await server.A.WriteSection(Root, section: "two", Set(name: "a", value: "2"));

		await server.A.Remove(Root, key: null);

		Assert.AreEqual(expected: 0, await server.Count("storage"));
	}

	[TestMethod]
	public async Task Storage_KnowsWhenItWasCreatedAndWrittenLast()
	{
		await using var server = await StartWithRoot();

		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		Assert.AreEqual(expected: 1, await server.Count("storage where updated_at = created_at"));

		await server.A.Write(Root, first, Set(name: "a", value: "2"));
		Assert.AreEqual(expected: 1, await server.Count("storage where updated_at > created_at"));
	}

	private static async Task<TestServer> StartWithRoot()
	{
		var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);

		return server;
	}
}
