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
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Xtate.Persistence.Server.Test;

/// <summary>The smallest application with the server, on a free port of this machine, with a clock the test moves.</summary>
internal sealed class TestServer : IAsyncDisposable
{
	private readonly WebApplication _app;

	private readonly TestDatabase _database;

	private TestServer(TestDatabase database, WebApplication app, TestAccess access, FakeTimeProvider clock, TestLog log)
	{
		_database = database;
		_app = app;
		Access = access;
		Clock = clock;
		Log = log;
		A = new TestHostClient(CreateHandler(), TestAccess.KeyOf("a"), Url);
		B = new TestHostClient(CreateHandler(), TestAccess.KeyOf("b"), Url);
		Other = new TestHostClient(CreateHandler(), TestAccess.KeyOf("other"), Url);
	}

	public TestAccess Access { get; }

	public FakeTimeProvider Clock { get; }

	public TestLog Log { get; }

	public TestHostClient A { get; }

	public TestHostClient B { get; }

	public TestHostClient Other { get; }

	public string Url => _app.Urls.Single();

#region Interface IAsyncDisposable

	public async ValueTask DisposeAsync()
	{
		A.Dispose();
		B.Dispose();
		Other.Dispose();

		await _app.StopAsync();
		await _app.DisposeAsync();
		await _database.DisposeAsync();
	}

#endregion

	public static async Task<TestServer> Start()
	{
		var database = await TestDatabase.Create();
		var access = new TestAccess();
		var clock = new FakeTimeProvider(new DateTimeOffset(year: 2026, month: 12, day: 30, hour: 12, minute: 0, second: 0, TimeSpan.Zero));
		var log = new TestLog();

		var builder = WebApplication.CreateBuilder();
		builder.WebHost.ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, port: 0, static endpoint => endpoint.Protocols = HttpProtocols.Http2));
		builder.Logging.ClearProviders().AddProvider(log);
		builder.Services.AddSingleton<TimeProvider>(clock);
		builder.Services.AddSingleton(database.Runtime);
		builder.Services.AddPersistenceServer(events =>
											  {
												  events.OnBearer = access.OnBearer;
												  events.OnSession = access.OnSession;
											  });

		var app = builder.Build();
		app.MapPersistenceServer();
		await app.StartAsync();

		return new TestServer(database, app, access, clock, log);
	}

	public HttpMessageHandler CreateHandler() => new SocketsHttpHandler();

	/// <summary>The number of rows of the table.</summary>
	public Task<long> Count(string table) => _database.Count(table);
}
