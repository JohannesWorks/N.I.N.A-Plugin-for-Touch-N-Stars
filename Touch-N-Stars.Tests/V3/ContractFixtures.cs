using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The JSON examples of the contract, from docs/rebuild/fixtures in the app repository.</summary>
internal static class ContractFixtures
{
#if PINS
    public const string Platform = "pins";
#else
    public const string Platform = "nina";
#endif

    private static readonly string Folder = System.IO.Path.GetFullPath(typeof(ContractFixtures).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TnsContractFixtures").Value!);

    public static string Path(string name) => System.IO.Path.Combine(Folder, name);

    public static JsonNode Read(string name)
    {
        string path = Path(name);
        Assert.True(File.Exists(path),
            $"Contract fixture not found: {path}. The fixtures live in docs/rebuild/fixtures of the Touch-N-Stars app " +
            "repository. Check it out next to this repository, or build the tests with -p:TnsContractFixtures=<folder> " +
            "(or an environment variable of that name).");
        return JsonNode.Parse(File.ReadAllText(path))!;
    }

    /// <summary>Same fields and values; the order of the fields does not matter.</summary>
    public static void AssertMatches(string name, string json)
    {
        JsonNode expected = Read(name);
        JsonNode actual = JsonNode.Parse(json)!;
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Does not match {name}.\nExpected: {expected.ToJsonString()}\nActual:   {json}");
    }
}
