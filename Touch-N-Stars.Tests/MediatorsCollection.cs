using System.Reflection;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>For tests that replace the static <see cref="TouchNStars.Mediators"/>: they run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class MediatorsCollection
{
    public const string Name = "Mediators";
}

/// <summary>Replaces <see cref="TouchNStars.Mediators"/> until disposed; services not given are null.</summary>
internal sealed class MediatorsScope : IDisposable
{
    private static readonly PropertyInfo Property = typeof(TouchNStars).GetProperty(nameof(TouchNStars.Mediators))!;
    private readonly object? previous = Property.GetValue(null);

    public MediatorsScope(params object[] services) => Property.SetValue(null, Create(services));
    public MediatorsScope(Mediators mediators) => Property.SetValue(null, mediators);

    /// <summary>Mediators with these services; those not given are null.</summary>
    public static Mediators Create(params object[] services)
    {
        object?[] arguments = typeof(Mediators).GetConstructors().Single().GetParameters()
            .Select(p => services.FirstOrDefault(p.ParameterType.IsInstanceOfType)).ToArray();
        return (Mediators)Activator.CreateInstance(typeof(Mediators), arguments)!;
    }

    public void Dispose() => Property.SetValue(null, previous);
}
