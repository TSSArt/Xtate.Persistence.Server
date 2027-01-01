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
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Xtate.Persistence.Server.Test.TestHostClient;

namespace Xtate.Persistence.Server.Test;

/// <summary>Who may use a partition: the host the application allows, at every call.</summary>
[TestClass]
public class AccessTest
{
	private const string Root = "root";

	private static readonly Guid Never = Guid.Empty;

	[TestMethod]
	public async Task PartitionOfAnotherHost_IsRefused_AndTheOwnerIsNamed()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		await server.A.Write(Root, Never, Set(name: "a", value: "1"));

		var refusal = (StatusCode.FailedPrecondition, TestAccess.AddressOf("a"));

		Assert.AreEqual(refusal, await Refusal(() => server.B.Read(Root)));
		Assert.AreEqual(refusal, await Refusal(() => server.B.Write(Root, Never, Set(name: "a", value: "2"))));
		Assert.AreEqual(refusal, await Refusal(() => server.B.Remove(Root, key: null)));
		Assert.AreEqual(expected: "a=1", (await server.A.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task PartitionNobodyHas_IsRefused()
	{
		await using var server = await TestServer.Start();

		Assert.AreEqual((StatusCode.FailedPrecondition, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, await server.Count("storage"));
	}

	[TestMethod]
	public async Task HostTakesThePartitionOver_TheOldOneIsRefusedFromThenOn()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));

		server.Access.Register(host: "b", Root);

		// The new one did not come yet.
		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => server.A.Write(Root, first, Set(name: "a", value: "2"))));
		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => server.A.Remove(Root, key: null)));

		Assert.AreEqual((first, "a=1"), await server.B.Read(Root));
		await server.B.Write(Root, first, Set(name: "a", value: "3"));
		Assert.AreEqual(expected: "a=3", (await server.B.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task HostLosesThePartitionWhileItSendsACheckPoint_NothingIsWritten()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		using var call = await server.A.Begin(Root, Set(name: "a", value: "1"));

		server.Access.Register(host: "b", Root);
		await Commit(call, Guid.NewGuid(), Never);

		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => call.ResponseAsync));
		Assert.AreEqual(expected: 0, await server.Count("storage"));
	}

	[TestMethod]
	public async Task AnswerIsLate_TheCheckPointOfTheNewHostStays()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);

		// While the answer "you may" is on its way to the first host, the second one gets the partition and writes.
		server.Access.BeforeAnswer = async () =>
									 {
										 server.Access.Register(host: "b", Root);
										 await server.B.Write(Root, Never, Set(name: "a", value: "b"));
									 };

		Assert.AreEqual((StatusCode.Aborted, null), await Refusal(() => server.A.Write(Root, Never, Set(name: "a", value: "a"))));
		Assert.AreEqual(expected: "a=b", (await server.B.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task EveryCall_AsksTheApplicationOnce()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);

		await server.A.Read(Root);
		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		await server.A.Remove(Root, key: "ctx");
		Assert.AreEqual(expected: 3, server.Access.PartitionQuestions);

		first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));

		server.Access.IsAway = true;
		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Write(Root, first, Set(name: "a", value: "2"))));
		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Remove(Root, key: null)));

		server.Access.IsAway = false;
		Assert.AreEqual((first, "a=1"), await server.A.Read(Root));
	}

	[TestMethod]
	public async Task WhatIsNotThere_IsRemovedAlready_AndNobodyIsAsked()
	{
		await using var server = await TestServer.Start();

		await server.A.Remove(partition: "unknown", key: null);
		await server.A.Remove(partition: "unknown", key: "ctx");

		Assert.AreEqual(expected: 0, server.Access.PartitionQuestions);
	}

	[TestMethod]
	public async Task ApplicationSaysNothingAboutThePartition_IsRefused()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.PartitionAnswer = static _ => { };

		Assert.AreEqual((StatusCode.FailedPrecondition, null), await Refusal(() => server.A.Read(Root)));
	}

	[TestMethod]
	[DataRow("")]
	[DataRow("Bearer ")]
	[DataRow("Basic key-of-a")]
	[DataRow("Bearer key of a")]
	[DataRow("Bearer key-of-nobody")]
	public async Task CallWithoutAGoodToken_IsRefused_AndNobodyIsAskedAboutThePartition(string authorization)
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		using var stranger = new TestHostClient(server.CreateHandler(), new Metadata { { "authorization", authorization } }, server.Url);

		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Read(Root)));
		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Write(Root, Never, Set(name: "a", value: "1"))));
		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Remove(Root, key: null)));
		Assert.AreEqual(expected: 0, server.Access.PartitionQuestions);
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task CallWithoutATokenAndATenant_TheApplicationDecides(bool isAccepted)
	{
		await using var server = await TestServer.Start();
		using var anonymous = new TestHostClient(server.CreateHandler(), [], server.Url);
		server.Access.PartitionAnswer = static context => context.Allow();
		server.Access.BearerAnswer = context =>
									 {
										 if (isAccepted && context is { Bearer: null, TenantId: null })
										 {
											 context.Accept(host: "anonymous", tenantId: null);
										 }
									 };

		if (isAccepted)
		{
			await anonymous.Write(Root, Never, Set(name: "a", value: "1"));
			Assert.AreEqual(expected: "a=1", (await anonymous.Read(Root)).Pairs);
		}
		else
		{
			Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => anonymous.Read(Root)));
		}
	}

	[TestMethod]
	public async Task SamePartitionOfTwoTenants_IsTwoPartitions()
	{
		await using var server = await TestServer.Start();
		using var one = new TestHostClient(server.CreateHandler(), HeadersOf(host: "a", "one"), server.Url);
		using var two = new TestHostClient(server.CreateHandler(), HeadersOf(host: "a", "two"), server.Url);
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = static context => context.Accept(host: "a", context.TenantId);

		await one.Write(Root, Never, Set(name: "a", value: "1"));
		Assert.AreEqual((Never, ""), await two.Read(Root));
		Assert.AreEqual((Never, ""), await server.A.Read(Root));

		await two.Write(Root, Never, Set(name: "a", value: "2"));
		await server.A.Write(Root, Never, Set(name: "a", value: "3"));
		await two.Remove(Root, key: null);
		await server.A.Remove(Root, key: "ctx");

		Assert.AreEqual(expected: "a=1", (await one.Read(Root)).Pairs);
		Assert.AreEqual(expected: 1, await server.Count("storage"));
	}

	[TestMethod]
	[DataRow("one", "one", true)]
	[DataRow(null, "one", true)]
	[DataRow("two", "one", false)]
	[DataRow("one", null, false)]
	public async Task HostNamesATenant_OnlyTheAcceptedOneIsGood(string? named, string? accepted, bool isGood)
	{
		await using var server = await TestServer.Start();
		using var host = new TestHostClient(server.CreateHandler(), named is null ? HeadersOf("a") : HeadersOf(host: "a", named), server.Url);
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = context => context.Accept(host: "a", accepted);

		if (isGood)
		{
			Assert.AreEqual((Never, ""), await host.Read(Root));
		}
		else
		{
			Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => host.Read(Root)));
			Assert.AreEqual(expected: 0, server.Access.PartitionQuestions);
			CollectionAssert.Contains(server.Log.EventIds, element: 34006);
		}
	}

	[TestMethod]
	[DataRow("")]
	[DataRow("on e")]
	[DataRow("one", "one")]
	public async Task MalformedTenant_IsRefused_AndTheApplicationIsNotAsked(params string[] tenants)
	{
		await using var server = await TestServer.Start();
		using var host = new TestHostClient(server.CreateHandler(), HeadersOf(host: "a", tenants), server.Url);
		server.Access.BearerAnswer = static _ => Assert.Fail("Nobody asks.");

		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => host.Read(Root)));
	}

	[TestMethod]
	public async Task TwoTokens_AreRefused()
	{
		await using var server = await TestServer.Start();
		using var stranger = new TestHostClient(server.CreateHandler(), new Metadata { { "authorization", "Bearer key-of-a" }, { "authorization", "Bearer key-of-b" } }, server.Url);

		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Read(Root)));
	}

	[TestMethod]
	public async Task ApplicationCannotCheckTheToken_TheCallMayBeRepeated_AndTheTokenIsInNoRecord()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = static _ => throw new TimeoutException("Nobody answers.");

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		CollectionAssert.Contains(server.Log.EventIds, element: 34003);
		Assert.IsFalse(server.Log.Text.Contains(TestAccess.KeyOf("a"), StringComparison.Ordinal));

		server.Access.BearerAnswer = null;
		Assert.AreEqual((Never, ""), await server.A.Read(Root));
	}

	[TestMethod]
	public async Task ApplicationCannotSayWhoMayUseThePartition_IsLogged()
	{
		await using var server = await TestServer.Start();
		server.Access.IsAway = true;

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		CollectionAssert.Contains(server.Log.EventIds, element: 34004);
	}

	[TestMethod]
	[DataRow("")]
	[DataRow("a\0")]
	public async Task ApplicationNamesTheHostWrongly_IsRefused(string host)
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = context => context.Accept(host, tenantId: null);

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
	}

	[TestMethod]
	public async Task ApplicationAcceptsTheTokenAndThenFails_IsRefused()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = static context =>
									 {
										 context.Accept(host: "a", tenantId: null);

										 throw new TimeoutException("Nobody answers.");
									 };

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, server.Access.PartitionQuestions);
	}

	[TestMethod]
	public async Task ApplicationAllowsThePartitionAndThenFails_IsRefused()
	{
		await using var server = await TestServer.Start();
		server.Access.PartitionAnswer = static context =>
										{
											context.Allow();

											throw new TimeoutException("Nobody answers.");
										};

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
	}

	[TestMethod]
	public async Task ApplicationAllowsThePartitionAndThenRefuses_TheRefusalCounts()
	{
		await using var server = await TestServer.Start();
		server.Access.PartitionAnswer = static context =>
										{
											context.Allow();
											context.Refuse();
										};

		Assert.AreEqual((StatusCode.FailedPrecondition, null), await Refusal(() => server.A.Read(Root)));
	}

	private static Metadata HeadersOf(string host, params string[] tenants)
	{
		var headers = new Metadata { { "authorization", "Bearer " + TestAccess.KeyOf(host) } };

		foreach (var tenant in tenants)
		{
			headers.Add(key: "tenant-id", tenant);
		}

		return headers;
	}
}
