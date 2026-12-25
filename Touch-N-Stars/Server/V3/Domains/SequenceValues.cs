using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NINA.Sequencer.Conditions;
using TouchNStars.Server.Controllers;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// Reads the values of items, triggers and conditions that change while a sequence runs. They are found by name, because
/// plugins bring entities of their own. Made for being asked twice a second: what a class has is looked up once, and
/// nothing changes just because time passes.
///
/// Not for more than one thread at a time.
/// </summary>
internal sealed class SequenceValues(TimeProvider time)
{
    private const int MaximumLength = 200;

    /// <summary>NINA adds an hourglass to a time while it calculates it again, which it does all the time.</summary>
    private const char Hourglass = '\u231B';

    /// <summary>The end of a countdown is not calculated to the same millisecond every time.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1.5);

    private sealed record Countdown(TimeSpan Remaining, DateTime End, DateTime? Until);

    // What belongs to the current value of another field, and is only of use together with it
    private static readonly (string Name, string With)[] Companions = [("Iterations", "CompletedIterations"), ("TargetAltitude", "CurrentAltitude")];

    private readonly Dictionary<Type, PropertyInfo[]> properties = new();
    private readonly Dictionary<Type, PropertyInfo> dataProperties = new();
    private Dictionary<object, Countdown> countdowns = new(ReferenceEqualityComparer.Instance);
    private Dictionary<object, Countdown> next = new(ReferenceEqualityComparer.Instance);

    /// <summary>Between two passes through a sequence, so that what is gone is forgotten.</summary>
    public void NextPass()
    {
        countdowns = next;
        next = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary>Null if it has none. A value that cannot be read is left out, as is NaN.</summary>
    public IReadOnlyDictionary<string, object> Read(object entity)
    {
        Dictionary<string, object> values = null;
        Add(entity, entity, ref values);
        // NINA's altitude items and conditions keep theirs in a WaitLoopData
        if (Value(DataProperty(entity.GetType()), entity) is { } data) Add(entity, data, ref values);
        return values;
    }

    private void Add(object entity, object owner, ref Dictionary<string, object> values)
    {
        foreach (PropertyInfo property in Properties(owner.GetType()))
        {
            object value = Value(property, owner);
            if (property.Name == "RemainingTime" && value is TimeSpan remaining)
            {
                if (Until(entity, remaining) is { } until) Set(ref values, "remainingUntil", until);
                else Set(ref values, property.Name, Text(remaining));
            }
            else if (property.Name == "ExpectedDateTime")
            {
                // Once it is reached NINA moves it along with the clock
                if (value is DateTime expected && expected.ToUniversalTime() is var at && at > time.GetUtcNow().UtcDateTime)
                {
                    Set(ref values, "expectedAt", new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc));
                }
            }
            else if (Simple(property.Name, value) is { } simple)
            {
                Set(ref values, property.Name, simple);
            }
        }
    }

    private static void Set(ref Dictionary<string, object> values, string name, object value) => (values ??= new()).TryAdd(name, value);

    /// <summary>In hours, also if it is more than a day.</summary>
    private static string Text(TimeSpan span) =>
        FormattableString.Invariant($"{(span < TimeSpan.Zero ? "-" : "")}{Math.Abs((long)span.TotalHours):00}{span:\\:mm\\:ss}");

    private static object Simple(string name, object value) => value switch
    {
        float number => Simple(name, (double)number),
        double number when !double.IsFinite(number) => null,
        // An altitude moves all the time; the app shows one decimal
        double number => Math.Round(number, name.StartsWith("Current", StringComparison.Ordinal) || name == "TargetAltitude" ? 1 : 4),
        string text when name.StartsWith("ExpectedTime", StringComparison.Ordinal) && text.EndsWith(Hourglass) => Simple(name, text.TrimEnd(Hourglass)),
        string { Length: 0 } when name.StartsWith("ExpectedTime", StringComparison.Ordinal) => null,
        string text => text.Length <= MaximumLength ? text : text[..MaximumLength],
        TimeSpan span => Text(span),
        Enum word => word.ToString(),
        bool or int or long or short or byte or uint or decimal or DateTime => value,
        _ => null
    };

    /// <summary>
    /// The end of a countdown that is going on, null for one that stands still. NINA only tells the time that is left,
    /// which would be a change every second.
    /// </summary>
    private DateTime? Until(object entity, TimeSpan remaining)
    {
        DateTime end = time.GetUtcNow().UtcDateTime + remaining;
        countdowns.TryGetValue(entity, out Countdown before);
        DateTime? until = null;
        if (remaining > TimeSpan.Zero)
        {
            // A time of the day comes closer from the beginning. Anything else has to be seen moving.
            bool moves = before != null && before.Remaining != remaining && (before.End - end).Duration() < Tolerance;
            if (before?.Until is { } same && (same - end).Duration() < Tolerance) until = same;
            else if (moves || entity is TimeCondition) until = Rounded(end);
        }
        next[entity] = new Countdown(remaining, end, until);
        return until;
    }

    private static DateTime Rounded(DateTime at) =>
        new((at.Ticks + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private PropertyInfo[] Properties(Type type)
    {
        if (properties.TryGetValue(type, out PropertyInfo[] known)) return known;
        IEnumerable<string> names = SequenceController.RuntimeFieldNames.Append("ExpectedDateTime")
            .Concat(Companions.Where(c => Property(type, c.With) != null).Select(c => c.Name));
        return properties[type] = names.Select(name => Property(type, name)).Where(property => property != null).ToArray();
    }

    private PropertyInfo DataProperty(Type type)
    {
        if (!dataProperties.TryGetValue(type, out PropertyInfo known)) dataProperties[type] = known = Property(type, "Data");
        return known;
    }

    private static PropertyInfo Property(Type type, string name)
    {
        try
        {
            PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return property?.GetMethod?.IsPublic == true && property.GetIndexParameters().Length == 0 ? property : null;
        }
        catch (AmbiguousMatchException)
        {
            return null;
        }
    }

    private static object Value(PropertyInfo property, object owner)
    {
        try
        {
            return property?.GetValue(owner);
        }
        catch (TargetInvocationException)
        {
            // An entity of a plugin that is not ready must not take the whole sequence with it
            return null;
        }
    }
}
