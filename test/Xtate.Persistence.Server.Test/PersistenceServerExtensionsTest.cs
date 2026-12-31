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
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Xtate.Persistence.Server.Test;

/// <summary>An application that is not complete does not start.</summary>
[TestClass]
public class PersistenceServerExtensionsTest
{
	private static readonly Func<BearerContext, Task> OnBearer = static _ => Task.CompletedTask;

	private static readonly Func<PartitionContext, Task> OnPartition = static _ => Task.CompletedTask;

	[TestMethod]
	[DataRow(false, false)]
	[DataRow(true, false)]
	[DataRow(false, true)]
	public void EventWithoutAHandler_IsRefused(bool hasOnBearer, bool hasOnPartition) =>
		Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddPersistenceServer(events =>
																										   {
																											   events.OnBearer = hasOnBearer ? OnBearer : null;
																											   events.OnPartition = hasOnPartition ? OnPartition : null;
																										   }));

	[TestMethod]
	public async Task NoDatabase_IsRefusedWhenTheServerIsMapped()
	{
		var builder = WebApplication.CreateBuilder();
		builder.Services.AddPersistenceServer(static events =>
											  {
												  events.OnBearer = OnBearer;
												  events.OnPartition = OnPartition;
											  });
		await using var app = builder.Build();

		Assert.ThrowsExactly<InvalidOperationException>(() => app.MapPersistenceServer());
	}
}
