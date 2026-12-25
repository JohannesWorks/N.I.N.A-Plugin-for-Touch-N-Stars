using System.Reflection;
using NINA.Plugin.ManifestDefinition;
using Xunit;

namespace TouchNStars.Tests;

public class MinimumApplicationVersionTests
{
    [Theory]
    [InlineData("3.1.2.9001", false)]
    [InlineData("3.2.0.9001", false)]
    [InlineData("3.3.0.1073", true)] // PINS
    [InlineData("3.3.0.1075", true)] // NINA
    [InlineData("3.3.0.9001", true)]
    public void HostAcceptsThePluginFrom33On(string host, bool accepted)
    {
        string minimum = typeof(TouchNStars).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "MinimumApplicationVersion").Value!;

        Assert.Equal(accepted, PluginVersion.IsPluginCompatible(new PluginVersion(minimum), new Version(host)));
    }
}
