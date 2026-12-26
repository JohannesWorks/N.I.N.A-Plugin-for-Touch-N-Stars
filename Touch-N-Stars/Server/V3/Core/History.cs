using System;
using System.Collections.Generic;

namespace TouchNStars.Server.V3.Core;

/// <summary>What has happened since the start, numbered from 1. Only the newest entries are kept.</summary>
internal sealed class History<T>(int maximum)
{
    private readonly object gate = new();
    private readonly List<T> entries = new();
    private long last;

    public int Maximum => maximum;

    /// <param name="create">Gets the number of the entry.</param>
    public void Add(Func<long, T> create)
    {
        lock (gate)
        {
            entries.Add(create(++last));
            // Not one by one: every removal moves all the others
            if (entries.Count > maximum + maximum / 10) entries.RemoveRange(0, entries.Count - maximum);
        }
    }

    /// <summary>The entries after this number, the oldest first, and how many there are in all.</summary>
    public (IReadOnlyList<T> Entries, int Count) After(long number)
    {
        lock (gate)
        {
            int count = Math.Min(entries.Count, maximum);
            int newer = (int)Math.Clamp(last - number, 0, count);
            return (entries.GetRange(entries.Count - newer, newer), count);
        }
    }
}
