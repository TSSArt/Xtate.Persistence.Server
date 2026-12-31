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

using System.Text;
using Microsoft.AspNetCore.Http;

namespace Xtate.Persistence.Server;

/// <summary>The question whether a host may read and write what a state machine keeps.</summary>
public sealed class SessionContext
{
	private readonly Caller _caller;

	internal SessionContext(Caller caller, string sessionId, CancellationToken token)
	{
		_caller = caller;
		SessionId = sessionId;
		CancellationToken = token;
	}

	/// <summary>The call; its <c>RequestServices</c> are the services of the application.</summary>
	public HttpContext HttpContext => _caller.HttpContext;

	/// <summary>The token of the host. A secret.</summary>
	public string Bearer => _caller.Bearer;

	/// <summary>The tenant <see cref="BearerContext.Accept" /> named.</summary>
	public string Tenant => _caller.Tenant;

	/// <summary>The host <see cref="BearerContext.Accept" /> named.</summary>
	public string Host => _caller.Name;

	/// <summary>The SCXML session id of the state machine: the root of a tree or one of the machines it invoked.</summary>
	public string SessionId { get; }

	/// <summary>Cancelled when the call is given up.</summary>
	public CancellationToken CancellationToken { get; }

	internal ConfirmedTree? Tree { get; private set; }

	internal string? OwnerAddress { get; private set; }

	/// <summary>
	///     The host has the tree of the state machine. From now on the tree is open for it, and for no other host until that one
	///     is allowed to open it.
	/// </summary>
	/// <param name="rootSessionId">The session id of the root of the tree. At most 512 characters.</param>
	/// <param name="treeId">
	///     The id of the tree. A later tree with the same root needs another one: what the earlier one kept is deleted then.
	/// </param>
	public void Open(string rootSessionId, Guid treeId)
	{
		// Without an id a later tree with the same root would read what the earlier one kept.
		if (treeId == Guid.Empty)
		{
			throw new ArgumentException(Resources.Exception_TreeHasNoId, nameof(treeId));
		}

		Tree = new ConfirmedTree(Identifier.Require(rootSessionId, Identifier.MaxSessionIdLength, nameof(rootSessionId)), treeId);
		OwnerAddress = null;
	}

	/// <summary>The host does not have the state machine.</summary>
	/// <param name="ownerAddress">
	///     The address of the host that has it, which the caller is told; <c>null</c>: none has it, or it is not known. Printable
	///     ASCII characters only.
	/// </param>
	public void Refuse(string? ownerAddress = null)
	{
		Tree = null;

		if (ownerAddress is not null && (!Ascii.IsValid(ownerAddress) || ownerAddress.Any(char.IsControl)))
		{
			throw new ArgumentException(Resources.Exception_OwnerAddressIsNotPrintable, nameof(ownerAddress));
		}

		OwnerAddress = ownerAddress;
	}
}
