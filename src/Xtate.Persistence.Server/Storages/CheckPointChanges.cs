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

namespace Xtate.Persistence.Server;

/// <summary>
///     The changes of one check point, taken in the order the host made them and folded: whole groups of names are removed
///     first, and then every other name is set or removed once. What a later change undoes is not in it any more.
/// </summary>
internal sealed class CheckPointChanges
{
	/// <summary>The longest name, in bytes.</summary>
	public const int MaxNameLength = 2048;

	private readonly SortedSet<Entry> _entries = [];

	private readonly List<byte[]> _removedPrefixes = [];

	/// <summary>
	///     The ranges of names that are removed before anything is set: each from its first name to the one before its end.
	/// </summary>
	public (byte[][] Firsts, byte[][] Ends) RemovedRanges => ([.. _removedPrefixes], [.. _removedPrefixes.Select(EndOf)]);

	public byte[][] RemovedNames => [.. from entry in _entries where entry.Value is null select entry.Name];

	public (byte[][] Names, byte[][] Values) SetPairs
	{
		get
		{
			var set = _entries.Where(static entry => entry.Value is not null).ToArray();

			return ([.. set.Select(static entry => entry.Name)], [.. set.Select(static entry => entry.Value!)]);
		}
	}

	public void Set(byte[] name, byte[] value) => Put(new Entry(name, value));

	public void Remove(byte[] name) => Put(new Entry(name, Value: null));

	/// <summary>Removes every name that starts with <paramref name="prefix" />; an empty one: all names.</summary>
	public void RemoveAll(byte[] prefix)
	{
		var first = new Entry(prefix, Value: null);

		// Such names stand next to each other in the order, and none of them is before the prefix itself.
		if (_entries.Max is { } last && first.CompareTo(last) <= 0)
		{
			foreach (var entry in _entries.GetViewBetween(first, last).TakeWhile(entry => entry.Name.AsSpan().StartsWith(prefix)).ToArray())
			{
				_entries.Remove(entry);
			}
		}

		_removedPrefixes.Add(prefix);
	}

	/// <summary>What stands in the order right after all names with the prefix.</summary>
	private static byte[] EndOf(byte[] prefix)
	{
		var last = prefix.AsSpan().LastIndexOfAnyExcept(byte.MaxValue);

		if (last < 0)
		{
			// No name is so long: this stands after all of them.
			var afterAll = new byte[MaxNameLength + 1];
			Array.Fill(afterAll, byte.MaxValue);

			return afterAll;
		}

		var end = prefix[..(last + 1)];
		end[last]++;

		return end;
	}

	private void Put(Entry entry)
	{
		_entries.Remove(entry);
		_entries.Add(entry);
	}

	/// <param name="Name">The name; two entries of one name are equal.</param>
	/// <param name="Value">The last value of the name; <c>null</c>: it is removed.</param>
	private sealed record Entry(byte[] Name, byte[]? Value) : IComparable<Entry>
	{
	#region Interface IComparable<Entry>

		public int CompareTo(Entry? other) => Name.AsSpan().SequenceCompareTo(other?.Name);

	#endregion
	}
}
