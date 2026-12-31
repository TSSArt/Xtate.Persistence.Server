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

/// <summary>The place of a check point in the history of its storage.</summary>
/// <param name="Id">Its id. The host makes a new one for each attempt to write.</param>
/// <param name="After">
///     The check points it may follow: the last one the host knows to be written and its attempts that got no answer.
/// </param>
internal sealed record CheckPoint(Guid Id, IReadOnlyCollection<Guid> After)
{
	/// <summary>The last check point of a storage that was never written.</summary>
	public static readonly Guid None = Guid.Empty;

	/// <summary>Whether nobody but the host itself wrote since the state it goes on from.</summary>
	public bool MayFollow(Guid last) => After.Contains(last);
}
