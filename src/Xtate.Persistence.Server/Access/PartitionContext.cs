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

using System.Text;
using Microsoft.AspNetCore.Http;

namespace Xtate.Persistence.Server;

/// <summary>
///     The question whether a host may use a partition. The handler answers with <see cref="Allow" /> or
///     <see cref="Refuse" />; without an answer the call is refused.
/// </summary>
public sealed class PartitionContext
{
	private readonly Caller _caller;

	internal PartitionContext(Caller caller, string partition, CancellationToken token)
	{
		_caller = caller;
		Partition = partition;
		CancellationToken = token;
	}

	/// <summary>The call; its <c>RequestServices</c> are the services of the application.</summary>
	public HttpContext HttpContext => _caller.HttpContext;

	/// <summary>The token of the host; <c>null</c>: it sent none. A secret.</summary>
	public string? Bearer => _caller.Bearer;

	/// <summary>The host <see cref="BearerContext.Accept" /> named.</summary>
	public string Host => _caller.Name;

	/// <summary>The tenant <see cref="BearerContext.Accept" /> named; <c>null</c>: none.</summary>
	public string? TenantId => _caller.TenantId;

	/// <summary>The partition, as the host names it.</summary>
	public string Partition { get; }

	/// <summary>Cancelled when the call is given up.</summary>
	public CancellationToken CancellationToken { get; }

	internal bool IsAllowed { get; private set; }

	internal string? OwnerAddress { get; private set; }

	/// <summary>The host may use the partition in this call.</summary>
	public void Allow()
	{
		IsAllowed = true;
		OwnerAddress = null;
	}

	/// <summary>The host may not use the partition.</summary>
	/// <param name="ownerAddress">
	///     The address of the host that may, which the caller is told; <c>null</c>: none may, or it is not known.
	///     Printable ASCII characters only.
	/// </param>
	public void Refuse(string? ownerAddress = null)
	{
		IsAllowed = false;

		if (ownerAddress is not null && (!Ascii.IsValid(ownerAddress) || ownerAddress.Any(char.IsControl)))
		{
			throw new ArgumentException(Resources.Exception_OwnerAddressIsNotPrintable, nameof(ownerAddress));
		}

		OwnerAddress = ownerAddress;
	}
}
