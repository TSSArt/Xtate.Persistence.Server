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
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Xtate.Persistence.Server.Test.TestHostClient;

namespace Xtate.Persistence.Server.Test;

/// <summary>Which host may use what a state machine keeps: the one the application names.</summary>
[TestClass]
public class AccessTest
{
	private const string Root = "root";

	private static readonly Guid Never = Guid.Empty;

	[TestMethod]
	public async Task StateMachineOfAnotherHost_IsRefused_AndTheOwnerIsNamed()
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
	public async Task StateMachineNobodyHas_IsRefused()
	{
		await using var server = await TestServer.Start();

		Assert.AreEqual((StatusCode.FailedPrecondition, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, await server.Count("tree"));
	}

	[TestMethod]
	public async Task HostTakesTheTreeOver_TheOldOneIsRefusedFromThenOn()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));

		server.Access.Register(host: "b", Root);
		Assert.AreEqual((first, "a=1"), await server.B.Read(Root));

		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => server.A.Write(Root, first, Set(name: "a", value: "2"))));
		await server.B.Write(Root, first, Set(name: "a", value: "3"));
		Assert.AreEqual(expected: "a=3", (await server.B.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task AnswerIsLate_ItDoesNotTakeTheTreeBack()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);

		// While the answer "it is yours" is on its way to the first host, the second one gets the tree and opens it.
		server.Access.BeforeAnswer = async () =>
										 {
											 server.Access.Register(host: "b", Root);
											 await server.B.Write(Root, Never, Set(name: "a", value: "b"));
										 };

		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => server.A.Write(Root, Never, Set(name: "a", value: "a"))));
		Assert.AreEqual(expected: "a=b", (await server.B.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task AnswerIsLateAndTheOwnerHasTheTreeAgain_ItStaysWithTheOwner()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "b", Root);
		var first = await server.B.Write(Root, Never, Set(name: "a", value: "1"));
		server.Access.Register(host: "a", Root);

		// The answer names the first host, but it is the second one's again when the answer arrives.
		server.Access.BeforeAnswer = async () =>
										 {
											 server.Access.Register(host: "b", Root);
											 await server.B.Read(Root);
										 };

		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => server.A.Read(Root)));

		server.Access.IsAway = true;
		await server.B.Write(Root, first, Set(name: "a", value: "2"));
	}

	[TestMethod]
	public async Task WritesToAnOpenStorage_AskNobody()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		await server.A.Read(Root);

		server.Access.IsAway = true;
		var first = await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		await server.A.Write(Root, first, Set(name: "a", value: "2"));
		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
	}

	[TestMethod]
	[DataRow("a")]
	[DataRow("b")]
	public async Task RemovalOfAnEndedTreeDidNotArrive_TheNextTreeWithItsRootIsEmpty(string nextHost)
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.Register(host: "a", session: "child", Root);
		await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		await server.A.Write(session: "child", Never, Set(name: "a", value: "1"));

		server.Access.End(host: "a", Root);
		server.Access.Register(nextHost, Root);

		var next = nextHost == "a" ? server.A : server.B;
		Assert.AreEqual((Never, ""), await next.Read(Root));
		await next.Write(Root, Never, Set(name: "a", value: "2"));
		Assert.AreEqual(expected: "a=2", (await next.Read(Root)).Pairs);
		Assert.AreEqual(expected: 1, await server.Count("storage"));
	}

	[TestMethod]
	public async Task AnswerAboutAnEndedTreeIsLate_TheNextTreeWithItsRootStays()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		await server.A.Read(Root);

		server.Access.BeforeAnswer = async () =>
										 {
											 await server.A.Remove(Root, key: null);
											 server.Access.End(host: "a", Root);
											 server.Access.Register(host: "b", Root);
											 await server.B.Write(Root, Never, Set(name: "a", value: "b"));
										 };

		Assert.AreEqual((StatusCode.FailedPrecondition, TestAccess.AddressOf("b")), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: "a=b", (await server.B.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task SameSessionInTwoTenants_AreTwoStateMachines()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.Register(host: "other", Root);

		await server.A.Write(Root, Never, Set(name: "a", value: "1"));
		await server.Other.Write(Root, Never, Set(name: "a", value: "2"));
		await server.Other.Remove(Root, key: null);

		Assert.AreEqual(expected: "a=1", (await server.A.Read(Root)).Pairs);
	}

	[TestMethod]
	public async Task UnknownStateMachine_IsRemovedAlready_AndNobodyIsAsked()
	{
		await using var server = await TestServer.Start();

		await server.A.Remove(session: "unknown", key: null);

		Assert.AreEqual(expected: 0, server.Access.SessionQuestions);
	}

	[TestMethod]
	public async Task ApplicationSaysNothingAboutTheSession_IsRefused()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.SessionAnswer = static _ => { };

		Assert.AreEqual((StatusCode.FailedPrecondition, null), await Refusal(() => server.A.Read(Root)));
	}

	[TestMethod]
	[DataRow("")]
	[DataRow("Bearer ")]
	[DataRow("Basic key-of-a")]
	[DataRow("Bearer key of a")]
	[DataRow("Bearer key-of-nobody")]
	public async Task CallWithoutAGoodToken_IsRefused_AndNobodyIsAskedAboutTheSession(string authorization)
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		using var stranger = new TestHostClient(server.CreateHandler(), new Metadata { { "authorization", authorization } }, server.Url);

		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Read(Root)));
		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Write(Root, Never, Set(name: "a", value: "1"))));
		Assert.AreEqual((StatusCode.Unauthenticated, null), await Refusal(() => stranger.Remove(Root, key: null)));
		Assert.AreEqual(expected: 0, server.Access.SessionQuestions);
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
	public async Task ApplicationCannotSayWhoHasTheSession_IsLogged()
	{
		await using var server = await TestServer.Start();
		server.Access.IsAway = true;

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		CollectionAssert.Contains(server.Log.EventIds, element: 34004);
	}

	[TestMethod]
	[DataRow("", "a")]
	[DataRow("one", "")]
	[DataRow("one\0", "a")]
	public async Task ApplicationNamesAHostTheDatabaseCannotKeep_IsRefused(string tenant, string host)
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = context => context.Accept(tenant, host);

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
	}

	[TestMethod]
	public async Task ApplicationAcceptsTheTokenAndThenFails_IsRefused()
	{
		await using var server = await TestServer.Start();
		server.Access.Register(host: "a", Root);
		server.Access.BearerAnswer = static context =>
									 {
										 context.Accept(tenant: "one", host: "a");

										 throw new TimeoutException("Nobody answers.");
									 };

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, server.Access.SessionQuestions);
	}

	[TestMethod]
	public async Task ApplicationOpensTheTreeAndThenFails_NothingIsOpened()
	{
		await using var server = await TestServer.Start();
		server.Access.SessionAnswer = static context =>
									  {
										  context.Open(Root, Guid.NewGuid());

										  throw new TimeoutException("Nobody answers.");
									  };

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, await server.Count("tree"));
	}

	[TestMethod]
	public async Task ApplicationOpensTheTreeAndThenRefuses_TheRefusalCounts()
	{
		await using var server = await TestServer.Start();
		server.Access.SessionAnswer = static context =>
									  {
										  context.Open(Root, Guid.NewGuid());
										  context.Refuse();
									  };

		Assert.AreEqual((StatusCode.FailedPrecondition, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, await server.Count("tree"));
	}

	[TestMethod]
	public async Task ApplicationOpensATreeWithoutAnId_IsRefused()
	{
		await using var server = await TestServer.Start();
		server.Access.SessionAnswer = static context => context.Open(Root, Guid.Empty);

		Assert.AreEqual((StatusCode.Unavailable, null), await Refusal(() => server.A.Read(Root)));
		Assert.AreEqual(expected: 0, await server.Count("tree"));
	}
}
