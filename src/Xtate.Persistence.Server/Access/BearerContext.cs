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

using Microsoft.AspNetCore.Http;

namespace Xtate.Persistence.Server;

/// <summary>The question whose bearer token a call has.</summary>
public sealed class BearerContext
{
	internal BearerContext(HttpContext httpContext, string? bearer, string? tenantId)
	{
		HttpContext = httpContext;
		Bearer = bearer;
		TenantId = tenantId;
	}

	/// <summary>The call; its <c>RequestServices</c> are the services of the application.</summary>
	public HttpContext HttpContext { get; }

	/// <summary>
	///     The token, as the host sent it: nothing of it is checked but its characters. <c>null</c>: the host sent none, and
	///     the handler decides whether it needs one. A secret.
	/// </summary>
	public string? Bearer { get; }

	/// <summary>
	///     The tenant the host says it works for. Nobody checked that. <c>null</c>: it names none, and the handler decides
	///     whether it has to.
	/// </summary>
	public string? TenantId { get; }

	/// <summary>Cancelled when the host gave the call up. How long the check may take is for the handler to limit.</summary>
	public CancellationToken CancellationToken => HttpContext.RequestAborted;

	internal Caller? Caller { get; private set; }

	/// <summary>
	///     The host may call. When it names a tenant, it has to be the one that is accepted: otherwise the call is refused.
	/// </summary>
	/// <param name="host">The name of the host, always the same for the same host. At most 128 characters.</param>
	/// <param name="tenantId">
	///     The tenant whose data the host uses: it sees those of no other one. <c>null</c>: the data of no tenant. At most 128
	///     characters.
	/// </param>
	public void Accept(string host, string? tenantId) =>
		Caller = new Caller(
			HttpContext, Bearer, Identifier.Require(host, Identifier.MaxNameLength, nameof(host)),
			tenantId is null ? null : Identifier.Require(tenantId, Identifier.MaxNameLength, nameof(tenantId)));
}
