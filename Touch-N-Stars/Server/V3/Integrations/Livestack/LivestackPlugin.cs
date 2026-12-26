using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using NINA.Plugin.Interfaces;
using NINA.Profile.Interfaces;

namespace TouchNStars.Server.V3.Integrations.Livestack;

/// <summary>What Livestack is doing, and its tabs in their order.</summary>
internal sealed record LivestackRun(bool IsRunning, bool IsStopping, IReadOnlyList<LivestackTab> Tabs);

/// <summary>
/// Livestack by Stefan Berg, seen in 1.1.5.1 (NINA) and 1.1.3.0 (NINA and the fork for PINS).
/// <para>
/// Starting and stopping are messages of NINA's broker, version 1: <c>Livestack_LivestackDockable_StartLiveStack</c> and
/// <c>…_StopLiveStack</c>. Everything else goes by public types: <c>LivestackMediator.LiveStackDockable</c> with
/// <c>StartLiveStackCommand</c>, <c>Tabs</c> and <c>RemoveTabCommand</c>, and the tabs <c>LiveStackTab</c> and
/// <c>ColorCombinationTab</c>. There are messages for that too, <c>…_StatusBroadcast</c> and <c>…_StackUpdateBroadcast</c>,
/// but none of them tells of a tab that was removed or of what there was before we listened. The messages to reset and to
/// combine colors exist only in some versions of the fork.
/// </para>
/// </summary>
internal sealed class LivestackPlugin(IMessageBroker broker, Func<string, ForeignAssembly> find = null)
    : ForeignPlugin("livestack", AssemblyName, new Version(1, 1, 5, 1), find)
{
    private const string AssemblyName = "nina.plugin.livestack";
    private const string StartMessage = "Livestack_LivestackDockable_StartLiveStack";
    private const string StopMessage = "Livestack_LivestackDockable_StopLiveStack";

    private readonly Func<string, ForeignAssembly> find = find ?? ForeignAssembly.Find;

    /// <summary>All members we need, looked up together.</summary>
    private sealed record Members(PropertyInfo Dockable, Type ColorTab, ConstructorInfo NewColorTab);

    /// <summary>Livestack ignores it if it runs already.</summary>
    public Task SendStart() => PluginMessage.Send(broker, StartMessage);

    public Task SendStop() => PluginMessage.Send(broker, StopMessage);

    protected override void Check(Assembly assembly) => _ = FindDockable(MembersOf(assembly));

    private (Assembly Assembly, Members Members) known;

    /// <summary>Looked up once. What is missing is looked for again, which costs only those who have such a version.</summary>
    private Members MembersOf(Assembly assembly)
    {
        (Assembly of, Members members) = known;
        if (of == assembly) return members;
        members = FindMembers(assembly);
        known = (assembly, members);
        return members;
    }

    private static Members FindMembers(Assembly assembly)
    {
        PropertyInfo dockable = Foreign.Property(Find("LivestackMediator"), "LiveStackDockable");
        foreach (string name in (string[])["StartLiveStackCommand", "Tabs", "RemoveTabCommand"]) Foreign.Property(dockable.PropertyType, name);

        Type stackTab = Find("LivestackDockables.LiveStackTab"), colorTab = Find("LivestackDockables.ColorCombinationTab");
        foreach (string name in LivestackTab.Common.Append("StackCount")) Foreign.Property(stackTab, name);
        foreach (string name in LivestackTab.Common.Concat(["StackCountRed", "StackCountGreen", "StackCountBlue", "NeedsRefresh"])) Foreign.Property(colorTab, name);
        if (colorTab.GetMethod("Refresh", [typeof(CancellationToken)]) == null) throw Foreign.Missing(colorTab, "Refresh");
        return new Members(dockable, colorTab, colorTab.GetConstructor([typeof(IProfileService), stackTab, stackTab, stackTab, typeof(bool)])
            ?? throw Foreign.Missing(colorTab, "constructor of three stacks"));

        Type Find(string name) => assembly.GetType($"NINA.Plugin.Livestack.{name}") ?? throw new TypeLoadException($"There is no {name}");
    }

    private static object FindDockable(Members members) =>
        members.Dockable.GetValue(null) ?? throw new InvalidOperationException("NINA has not loaded the plugin");

    private (Members Members, object Dockable) Open()
    {
        Members members = MembersOf((find(AssemblyName) ?? throw new InvalidOperationException("The plugin is not installed")).Assembly);
        return (members, FindDockable(members));
    }

    public LivestackRun ReadRun()
    {
        (Members members, object dockable) = Open();
        object start = Foreign.Get(dockable, "StartLiveStackCommand");
        bool isRunning = Foreign.Get<bool>(start, "IsRunning");
        return new LivestackRun(isRunning, isRunning && Foreign.Get<bool>(start, "IsCancellationRequested"),
            Copy(TabsOf(dockable)).Select(tab => new LivestackTab(tab, members.ColorTab.IsInstanceOfType(tab))).ToArray());
    }

    private static IList TabsOf(object dockable) => Foreign.Get<IList>(dockable, "Tabs");

    /// <summary>The stacker adds to the list from its own thread, and the list does not protect itself.</summary>
    private static object[] Copy(IList tabs)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var copy = new List<object>();
                foreach (object tab in tabs) copy.Add(tab);
                return copy.ToArray();
            }
            catch (InvalidOperationException) when (attempt < 20)
            {
                // Changed meanwhile
            }
        }
    }

    /// <summary>As the button on the tab does. Waits while the stacker works on it.</summary>
    public Task RemoveAsync(LivestackTab tab)
    {
        object remove = Foreign.Get(Open().Dockable, "RemoveTabCommand");
        MethodInfo execute = remove.GetType().GetMethod("ExecuteAsync", [typeof(object)]) ?? throw Foreign.Missing(remove.GetType(), "ExecuteAsync");
        // The command tells its button that it runs
        Task removing = null;
        void Execute() => removing = (Task)execute.Invoke(remove, [tab.Tab]);
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher) dispatcher.Invoke(Execute);
        else Execute();
        return removing;
    }

    /// <summary>A tab that is not in the list yet and has no picture.</summary>
    /// <param name="areAligned">The three colors of one color camera are, and must not be moved against each other.</param>
    public LivestackTab Combine(IProfileService profile, LivestackTab red, LivestackTab green, LivestackTab blue, bool areAligned) =>
        new(Open().Members.NewColorTab.Invoke([profile, red.Tab, green.Tab, blue.Tab, areAligned]), true);

    public void Add(LivestackTab tab) => TabsOf(Open().Dockable).Add(tab.Tab);
}

/// <summary>A stack of one filter, or a color combination of three of them.</summary>
internal sealed class LivestackTab(object tab, bool isColor)
{
    public static readonly string[] Common = ["Target", "Filter", "Locked", "StackImage"];

    /// <summary>The object of Livestack.</summary>
    public object Tab => tab;
    public bool IsColor => isColor;
    public string Target => Foreign.Get(tab, "Target") as string ?? "";
    public string Filter => Foreign.Get(tab, "Filter") as string ?? "";

    /// <summary>The stacker works on it, or the picture is being made.</summary>
    public bool IsLocked => Foreign.Get<bool>(tab, "Locked");

    /// <summary>Stretched as set in Livestack, another object after every change, and frozen. Null as long as there is none.</summary>
    public BitmapSource Image => Foreign.Get(tab, "StackImage") as BitmapSource;
    public int Count => Foreign.Get<int>(tab, "StackCount");
    public int RedCount => Foreign.Get<int>(tab, "StackCountRed");
    public int GreenCount => Foreign.Get<int>(tab, "StackCountGreen");
    public int BlueCount => Foreign.Get<int>(tab, "StackCountBlue");

    /// <summary>One of the stacks of a color combination has got another frame since its picture was made.</summary>
    public bool NeedsRefresh => Foreign.Get<bool>(tab, "NeedsRefresh");

    /// <summary>Livestack swallows what goes wrong, and the old picture stays.</summary>
    public Task RefreshAsync(CancellationToken token) =>
        (Task)tab.GetType().GetMethod("Refresh", [typeof(CancellationToken)])!.Invoke(tab, [token]);
}
