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
using System.Threading.Tasks;

namespace Xtate.Persistence.Server.Test;

/// <summary>
///     What the application says about access: there are the hosts <c>a</c> and <c>b</c>, and the partitions the test
///     registers.
/// </summary>
internal sealed class TestAccess
{
	private readonly Dictionary<string, string> _hosts = [];

	/// <summary>Who may use a partition cannot be found out.</summary>
	public bool IsAway { get; set; }

	/// <summary>Answers whose token it is in place of this object.</summary>
	public Action<BearerContext>? BearerAnswer { get; set; }

	/// <summary>Answers who may use a partition in place of this object.</summary>
	public Action<PartitionContext>? PartitionAnswer { get; set; }

	/// <summary>How often it was asked who may use a partition.</summary>
	public int PartitionQuestions { get; private set; }

	/// <summary>Runs once, after the next answer about a partition is decided and before it arrives.</summary>
	public Func<Task>? BeforeAnswer { get; set; }

	public static string KeyOf(string host) => "key-of-" + host;

	public static string AddressOf(string host) => $"http://{host}.test/";

	/// <summary>From now on the host may use the partition, and no other one.</summary>
	public void Register(string host, string partition) => _hosts[partition] = host;

	public Task OnBearer(BearerContext context)
	{
		if (BearerAnswer is not null)
		{
			BearerAnswer(context);
		}
		else if (context.Bearer is "key-of-a" or "key-of-b")
		{
			context.Accept(context.Bearer["key-of-".Length..], tenantId: null);
		}

		return Task.CompletedTask;
	}

	public async Task OnPartition(PartitionContext context)
	{
		PartitionQuestions++;

		if (IsAway)
		{
			throw new TimeoutException("Nobody answers.");
		}

		if (PartitionAnswer is not null)
		{
			PartitionAnswer(context);

			return;
		}

		if (!_hosts.TryGetValue(context.Partition, out var host))
		{
			context.Refuse();
		}
		else if (host == context.Host)
		{
			context.Allow();
		}
		else
		{
			context.Refuse(AddressOf(host));
		}

		if (BeforeAnswer is { } beforeAnswer)
		{
			BeforeAnswer = null;
			await beforeAnswer();
		}
	}
}
