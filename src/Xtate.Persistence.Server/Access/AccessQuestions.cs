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

using System.Buffers;
using System.Net;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Xtate.Persistence.Server;

/// <summary>
///     Asks the application who calls and what the caller may use. Without a clear answer the call is refused.
/// </summary>
internal sealed partial class AccessQuestions(Func<BearerContext, Task> onBearer, Func<PartitionContext, Task> onPartition, ILogger<AccessQuestions> logger)
{
	private const string BearerPrefix = @"Bearer ";

	/// <summary>The header with the tenant the host says it works for.</summary>
	private const string TenantIdHeader = @"tenant-id";

	/// <summary>The trailer with the address of the host that may use the partition.</summary>
	private const string OwnerAddressTrailer = @"owner-address";

	// The b64token of RFC 6750, section 2.1.
	private static readonly SearchValues<char> TokenCharacters = SearchValues.Create(@"+-./0123456789=ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz~");

	/// <summary>The caller of a call that <see cref="Identify" /> let pass.</summary>
	public static Caller CallerOf(HttpContext context) => context.Features.GetRequiredFeature<Caller>();

	/// <summary>
	///     Finds out who calls, and only then goes on: a stranger cannot make the server read what it sends. A refused
	///     call has no gRPC answer but a status of HTTP, which a client of gRPC takes for <c>UNAUTHENTICATED</c> or
	///     <c>UNAVAILABLE</c>.
	/// </summary>
	public async Task Identify(HttpContext context, RequestDelegate next)
	{
		if (!TryReadBearer(context.Request, out var bearer) || !TryReadTenantId(context.Request, out var tenantId))
		{
			LogMalformed(logger, context.Request.Path.Value, context.Connection.RemoteIpAddress);
			Refuse(context);

			return;
		}

		var question = new BearerContext(context, bearer, tenantId);

		try
		{
			await onBearer(question);
		}
		catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
		{
			LogNoAnswerAboutBearer(logger, ex, context.Connection.RemoteIpAddress);
			context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;

			return;
		}

		if (question.Caller is not { } caller)
		{
			LogStranger(logger, context.Request.Path.Value, context.Connection.RemoteIpAddress);
			Refuse(context);

			return;
		}

		if (tenantId is not null && tenantId != caller.TenantId)
		{
			LogAnotherTenant(logger, caller.Name, context.Request.Path.Value);
			Refuse(context);

			return;
		}

		context.Features.Set(caller);

		await next(context);
	}

	/// <summary>Returns only when the host may use the partition.</summary>
	/// <exception cref="RpcException">It may not, or the application has no answer now.</exception>
	public async Task RequireAllowed(Caller caller, string partition, CancellationToken token)
	{
		var question = new PartitionContext(caller, partition, token);

		try
		{
			await onPartition(question);
		}
		catch (Exception ex) when (!token.IsCancellationRequested)
		{
			LogNoAnswerAboutPartition(logger, ex, caller.Name, caller.TenantId, partition);

			throw new RpcException(new Status(StatusCode.Unavailable, Resources.ErrorMessage_AccessIsNotKnown));
		}

		if (!question.IsAllowed)
		{
			LogPartitionRefused(logger, caller.Name, caller.TenantId, partition, question.OwnerAddress);

			var trailers = question.OwnerAddress is { } address ? new Metadata { { OwnerAddressTrailer, address } } : [];

			throw new RpcException(new Status(StatusCode.FailedPrecondition, Resources.ErrorMessage_PartitionIsRefused), trailers);
		}
	}

	private static void Refuse(HttpContext context)
	{
		context.Response.StatusCode = StatusCodes.Status401Unauthorized;
		context.Response.Headers.WWWAuthenticate = @"Bearer";
	}

	/// <returns><c>false</c>: what is there is not exactly one bearer token.</returns>
	private static bool TryReadBearer(HttpRequest request, out string? bearer)
	{
		bearer = null;

		if (request.Headers.Authorization is not { Count: > 0 } headers)
		{
			return true;
		}

		if (headers is [{ } header] && header.Length > BearerPrefix.Length && header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase) &&
			!header.AsSpan(BearerPrefix.Length).ContainsAnyExcept(TokenCharacters))
		{
			bearer = header[BearerPrefix.Length..];

			return true;
		}

		return false;
	}

	/// <returns><c>false</c>: what is there is not exactly one tenant of printable ASCII characters.</returns>
	private static bool TryReadTenantId(HttpRequest request, out string? tenantId)
	{
		tenantId = null;

		if (!request.Headers.TryGetValue(TenantIdHeader, out var headers))
		{
			return true;
		}

		if (headers is [{ } header] && Identifier.IsValid(header, Identifier.MaxNameLength) && !header.AsSpan().ContainsAnyExceptInRange(lowInclusive: '!', highInclusive: '~'))
		{
			tenantId = header;

			return true;
		}

		return false;
	}

	[LoggerMessage(EventId = 34001, Level = LogLevel.Warning, Message = "The call {Path} from {RemoteAddress} is refused: its bearer token or its tenant id is malformed, or it has several.")]
	private static partial void LogMalformed(ILogger logger, string? path, IPAddress? remoteAddress);

	[LoggerMessage(EventId = 34002, Level = LogLevel.Warning, Message = "The call {Path} from {RemoteAddress} is refused: the application does not accept its bearer token and its tenant id.")]
	private static partial void LogStranger(ILogger logger, string? path, IPAddress? remoteAddress);

	[LoggerMessage(EventId = 34003, Level = LogLevel.Warning, Message = "Who makes a call from {RemoteAddress} is not known, the application failed to say it: the call is refused for now.")]
	private static partial void LogNoAnswerAboutBearer(ILogger logger, Exception exception, IPAddress? remoteAddress);

	[LoggerMessage(
		EventId = 34004, Level = LogLevel.Warning,
		Message = "Whether the host {Host} may use the partition {Partition} of the tenant {Tenant} is not known, the application failed to say it: the call is refused for now.")]
	private static partial void LogNoAnswerAboutPartition(ILogger logger,
														  Exception exception,
														  string host,
														  string? tenant,
														  string partition);

	[LoggerMessage(EventId = 34005, Level = LogLevel.Warning, Message = "The host {Host} may not use the partition {Partition} of the tenant {Tenant}: the owner is {Owner}.")]
	private static partial void LogPartitionRefused(ILogger logger,
													string host,
													string? tenant,
													string partition,
													string? owner);

	[LoggerMessage(EventId = 34006, Level = LogLevel.Warning, Message = "The call {Path} of the host {Host} is refused: it names another tenant than the one the application accepts.")]
	private static partial void LogAnotherTenant(ILogger logger, string host, string? path);
}
