using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>For tests that see what the application shows: on PINS it is static and any other test may add to it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class HostCollection
{
    public const string Name = "Host";
}
