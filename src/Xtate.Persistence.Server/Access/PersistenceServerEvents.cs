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

namespace Xtate.Persistence.Server;

/// <summary>
///     The two questions about access that the server leaves to the application. Both handlers are required. A handler that
///     gives no answer refuses the call; after one that throws, the call ends with <c>UNAVAILABLE</c>, and the host may
///     repeat it.
/// </summary>
public sealed class PersistenceServerEvents
{
	/// <summary>
	///     Whose bearer token it is: the handler checks it and calls <see cref="BearerContext.Accept" />. Asked at the start of
	///     every call, before anything of its content is read; the server remembers no answer.
	/// </summary>
	public Func<BearerContext, Task>? OnBearer { get; set; }

	/// <summary>
	///     Whether the host may read and write what a state machine keeps: the handler calls <see cref="SessionContext.Open" />
	///     or <see cref="SessionContext.Refuse" />. Asked at every read, and at a write or a removal only when the tree of the
	///     state machine is not open for the host. It may be asked again in the same call.
	/// </summary>
	public Func<SessionContext, Task>? OnSession { get; set; }
}
