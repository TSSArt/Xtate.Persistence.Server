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

/// <summary>What the database takes as an identifier.</summary>
internal static class Identifier
{
	public const int MaxSessionIdLength = 512;

	/// <summary>The longest tenant and the longest name of a host.</summary>
	public const int MaxNameLength = 128;

	public static bool IsValid(string id, int maxLength) => id.Length > 0 && id.Length <= maxLength && !id.Contains('\0');

	/// <exception cref="ArgumentException">It is no identifier.</exception>
	public static string Require(string id, int maxLength, string name)
	{
		ArgumentNullException.ThrowIfNull(id, name);

		return IsValid(id, maxLength) ? id : throw new ArgumentException(Res.Format(Resources.Exception_InvalidIdentifier, maxLength), name);
	}
}
