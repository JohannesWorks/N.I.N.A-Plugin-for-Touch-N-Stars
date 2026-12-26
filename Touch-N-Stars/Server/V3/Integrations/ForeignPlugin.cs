using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Integrations;

/// <summary>A plugin of somebody else as the topic <c>plugins</c> shows it.</summary>
internal sealed record PluginInfo(
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("status")] string Status)
{
    public const string Ready = "ready";
    public const string Untested = "untested";
    public const string Incompatible = "incompatible";
    public const string NotInstalled = "notInstalled";

    /// <summary>What is missing, for logs. Only with <see cref="Incompatible"/>.</summary>
    [JsonPropertyName("message")] public string Message { get; init; }

    [JsonIgnore] public bool IsUsable => Status is Ready or Untested;
}

/// <summary>The loaded assembly of a plugin.</summary>
internal sealed record ForeignAssembly(Assembly Assembly, Version Version)
{
    /// <summary>NINA never unloads a plugin.</summary>
    private static readonly ConcurrentDictionary<string, ForeignAssembly> known = new(StringComparer.OrdinalIgnoreCase);

    public static ForeignAssembly Find(string name)
    {
        if (known.TryGetValue(name, out ForeignAssembly found)) return found;
        Assembly assembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(loaded => string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
        return assembly == null ? null : known.GetOrAdd(name, new ForeignAssembly(assembly, assembly.GetName().Version));
    }
}

/// <summary>
/// The adapter of a plugin that is not ours: everything we know about it is in the class derived from this one. Another
/// plugin needs such a class and its place in the list of <see cref="PluginsSource"/>.
/// </summary>
/// <param name="name">In the topic <c>plugins</c>.</param>
/// <param name="tested">The newest version we have seen working.</param>
/// <param name="find">Only for tests.</param>
internal abstract class ForeignPlugin(string name, string assemblyName, Version tested, Func<string, ForeignAssembly> find)
{
    private readonly Func<string, ForeignAssembly> find = find ?? ForeignAssembly.Find;

    public string Name => name;

    /// <summary>Throws if anything we need is missing. Only looks, changes nothing.</summary>
    protected abstract void Check(Assembly assembly);

    public PluginInfo Read()
    {
        if (find(assemblyName) is not { } found) return new PluginInfo(false, null, PluginInfo.NotInstalled);
        string version = found.Version?.ToString();
        try
        {
            Check(found.Assembly);
        }
        catch (Exception ex)
        {
            return new PluginInfo(true, version, PluginInfo.Incompatible) { Message = ex.Message };
        }
        return new PluginInfo(true, version, found.Version > tested ? PluginInfo.Untested : PluginInfo.Ready);
    }

    /// <summary>The answer to a command while the plugin cannot be used, null if it can.</summary>
    public CommandResult Refuse()
    {
        PluginInfo info = Read();
        return info.Status switch
        {
            PluginInfo.NotInstalled => CommandResult.Failed(501, "plugin.notInstalled", $"The plugin {name} is not installed"),
            PluginInfo.Incompatible => CommandResult.Failed(501, "plugin.incompatible", $"The plugin {name} {info.Version} is not supported: {info.Message}"),
            _ => null
        };
    }
}

/// <summary>Public members of objects whose types we do not know when compiling.</summary>
internal static class Foreign
{
    public static object Get(object owner, string property) => Property(owner.GetType(), property).GetValue(owner);

    public static T Get<T>(object owner, string property) =>
        Get(owner, property) is T value ? value : throw new MissingMemberException($"{owner.GetType().Name}.{property} is no {typeof(T).Name}");

    public static PropertyInfo Property(Type type, string name) => type.GetProperty(name) ?? throw Missing(type, name);

    public static MissingMemberException Missing(Type type, string member) => new($"{type.Name} has no {member}");
}
