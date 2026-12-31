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
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Xtate.Persistence.Server.Test;

/// <summary>
///     What the application says about access: hosts <c>a</c> and <c>b</c> of one tenant and <c>other</c> of another one, and
///     the trees the test registers.
/// </summary>
internal sealed class TestAccess
{
	private readonly Dictionary<(string Tenant, string Session), (string Root, string Host)> _machines = [];

	private readonly Dictionary<(string Tenant, string Root), Guid> _trees = [];

	/// <summary>Who has a state machine cannot be found out.</summary>
	public bool IsAway { get; set; }

	/// <summary>Answers whose token it is in place of this object.</summary>
	public Action<BearerContext>? BearerAnswer { get; set; }

	/// <summary>Answers who has a state machine in place of this object.</summary>
	public Action<SessionContext>? SessionAnswer { get; set; }

	/// <summary>How often it was asked who has a state machine.</summary>
	public int SessionQuestions { get; private set; }

	/// <summary>Runs once, after the next answer about a state machine is decided and before it arrives.</summary>
	public Func<Task>? BeforeAnswer { get; set; }

	public static string KeyOf(string host) => "key-of-" + host;

	public static string AddressOf(string host) => $"http://{host}.test/";

	/// <summary>From now on the host has the state machine.</summary>
	public void Register(string host, string session, string? root = null)
	{
		_machines[(TenantOf(host), session)] = (root ?? session, host);
		_trees.TryAdd((TenantOf(host), root ?? session), Guid.NewGuid());
	}

	/// <summary>The tree of the root ended: the next one with this root is another one.</summary>
	public void End(string host, string root)
	{
		_machines.Remove((TenantOf(host), root));
		_trees.Remove((TenantOf(host), root));
	}

	public Task OnBearer(BearerContext context)
	{
		if (BearerAnswer is not null)
		{
			BearerAnswer(context);
		}
		else if (context.Bearer is "key-of-a" or "key-of-b" or "key-of-other")
		{
			var name = context.Bearer["key-of-".Length..];
			context.Accept(TenantOf(name), name);
		}

		return Task.CompletedTask;
	}

	public async Task OnSession(SessionContext context)
	{
		SessionQuestions++;

		if (IsAway)
		{
			throw new TimeoutException("Nobody answers.");
		}

		if (SessionAnswer is not null)
		{
			SessionAnswer(context);

			return;
		}

		if (!_machines.TryGetValue((context.Tenant, context.SessionId), out var machine))
		{
			context.Refuse();
		}
		else if (machine.Host == context.Host)
		{
			context.Open(machine.Root, _trees[(context.Tenant, machine.Root)]);
		}
		else
		{
			context.Refuse(AddressOf(machine.Host));
		}

		if (BeforeAnswer is { } beforeAnswer)
		{
			BeforeAnswer = null;
			await beforeAnswer();
		}
	}

	private static string TenantOf(string host) => host == "other" ? "two" : "one";
}
