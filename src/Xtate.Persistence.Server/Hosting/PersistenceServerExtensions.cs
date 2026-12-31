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

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Xtate.Persistence.Server;

/// <summary>Makes an application of ASP.NET Core a persistence server.</summary>
public static class PersistenceServerExtensions
{
	/// <summary>
	///     Registers the server. The application registers the <see cref="Npgsql.NpgsqlDataSource" /> of the database with
	///     <see cref="PersistenceDatabase">its tables</see> and says in the two events who may use what. Adds a health check
	///     with the tag <c>ready</c>.
	/// </summary>
	/// <exception cref="InvalidOperationException">An event has no handler.</exception>
	public static IServiceCollection AddPersistenceServer(this IServiceCollection services, Action<PersistenceServerEvents> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var events = new PersistenceServerEvents();
		configure(events);

		if (events is not { OnBearer: { } onBearer, OnSession: { } onSession })
		{
			throw new InvalidOperationException(Resources.Exception_EventHasNoHandler);
		}

		services.TryAddSingleton(TimeProvider.System);
		services.AddSingleton(provider => new AccessQuestions(onBearer, onSession, provider.GetRequiredService<ILogger<AccessQuestions>>()));
		services.AddSingleton<PersistenceDatabase>();
		services.AddSingleton<TreeWriters>();
		services.AddSingleton<PairStore>();
		services.AddSingleton<PersistenceEndpoint>();
		services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>(name: @"persistence", tags: [@"ready"]);
		services.AddGrpc().AddServiceOptions<PersistenceEndpoint>(static options =>
																  {
																	  options.MaxReceiveMessageSize = PersistenceEndpoint.MaxCheckPointSize;
																	  options.MaxSendMessageSize = null;
																  });

		return services;
	}

	/// <summary>
	///     Maps the gRPC service. It checks every call itself, by the events. An application that authorizes its endpoints
	///     says on the result what else it wants; one that denies what says nothing has to allow it here.
	/// </summary>
	public static IEndpointConventionBuilder MapPersistenceServer(this IEndpointRouteBuilder endpoints)
	{
		ArgumentNullException.ThrowIfNull(endpoints);

		// What the application forgot to register shows here, and not at the first call.
		endpoints.ServiceProvider.GetRequiredService<PersistenceEndpoint>();
		var questions = endpoints.ServiceProvider.GetRequiredService<AccessQuestions>();

		var service = endpoints.MapGrpcService<PersistenceEndpoint>();

		service.Add(endpoint =>
					{
						var call = endpoint.RequestDelegate!;
						endpoint.RequestDelegate = context => questions.Identify(context, call);
					});

		return service;
	}
}
