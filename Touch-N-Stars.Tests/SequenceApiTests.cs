using System.Net.Http;
using System.Reflection;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using NINA.Core.Enum;
using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Logic;
using NINA.Sequencer.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Expressions;
using NINA.Sequencer.SequenceItem.Utility;
using NINA.Sequencer.Serialization;
using NINA.ViewModel.Sequencer;
using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>Load, clear and reset-status over HTTP, on NINA's own sequence classes behind a fake navigation.</summary>
[Collection(MediatorsCollection.Name)]
public sealed class SequenceApiTests : IDisposable
{
    /// <summary>GetFactory reads the navigation's non-public field "factory".</summary>
    public class NavigationFake : InterfaceFake
    {
        internal ISequencerFactory? factory;
    }

    private readonly string folder = Directory.CreateTempSubdirectory("tns-sequence-").FullName;
    private readonly TemplateLinkResolver library = new();
    private readonly ISymbolBroker broker = InterfaceFake.Create<ISymbolBroker>((_, _) => null);
    private readonly ISequencerFactory factory;
    private readonly MediatorsScope mediators;
    private readonly Action<Action> uiThread = SequenceController.OnUiThread;
    private readonly CancellationTokenSource stop = new();
    private readonly WebServer server;
    private readonly HttpClient client;
    private ISequenceRootContainer current;

    public SequenceApiTests()
    {
        UserSymbol.SymbolCache.Clear();
        current = Root();
        factory = InterfaceFake.Create<ISequencerFactory>((method, _) => method switch
        {
            { Name: "get_Upgraders" } => new List<ISequenceEntityUpgrader>(),
            { IsGenericMethod: true } => New(method.GetGenericArguments()[0]),
            _ => null
        });
        var sequencer = InterfaceFake.Create<ISequencer>((m, _) => m.Name == "get_MainContainer" ? current : null);
        var sequence2 = InterfaceFake.Create<ISequence2VM>((m, _) => m.Name == "get_Sequencer" ? sequencer : null);
        var navigation = DispatchProxy.Create<ISequenceNavigationVM, NavigationFake>();
        ((NavigationFake)(object)navigation).factory = factory;
        ((NavigationFake)(object)navigation).Handler = (method, args) =>
        {
            if (method.Name == "SetAdvancedSequence")
            {
                current = (ISequenceRootContainer)args![0]!;
                switched?.Invoke();
            }
            return method.Name switch { "get_Initialized" => true, "get_Sequence2VM" => sequence2, _ => null };
        };
        var mediator = new SequenceMediator();
        mediator.RegisterSequenceNavigation(navigation);
        var settings = InterfaceFake.Create<ISequenceSettings>((m, _) => m.Name == "get_DefaultSequenceFolder" ? folder : null);
        var active = InterfaceFake.Create<IProfile>((m, _) => m.Name == "get_SequenceSettings" ? settings : null);
        var profile = InterfaceFake.Create<IProfileService>((m, _) => m.Name == "get_ActiveProfile" ? active : null);
        mediators = new MediatorsScope(mediator, profile);
        Profile = profile;
        SequenceController.OnUiThread = action => action();

        int port = TestPort.Free();
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController(() => new SequenceController()));
        _ = server.RunAsync(stop.Token);
        client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/sequence/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    private IProfileService Profile { get; }

    // ── Load ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task LoadReplacesTheGlobalSymbols()
    {
        AddGlobal(current, "old");
        var next = Root();
        AddGlobal(next, "night");
        string file = Save(next);

        var (status, _) = await Load(file);

        Assert.Equal(200, status);
        Assert.Equal(["night"], GlobalNames());
        Assert.True(UserSymbol.FindGlobalSymbol("night")!.Parent == current);
    }

    [Fact]
    public async Task LoadNamesTheFileToWhatIsRead()
    {
        // NINA hands the path on in the serialization context; a plugin's entity may depend on it
        string file = Write($$"""{ "$type": "{{typeof(PathProbe).AssemblyQualifiedName}}" }""");
        PathProbe.Path = null;

        await Load(file);

        Assert.Equal(Path.GetFullPath(Path.Combine(folder, file)), PathProbe.Path);
    }

    [Fact]
    public async Task LoadRefreshesLinkedTemplates()
    {
        // Reading and validating resolve links as well. The explicit refresh is for a library that is
        // ready only once the file is read, and a plugin's container that does not validate its content.
        switched = () => UpdateLibrary("Item");
        var plugin = new QuietContainer();
        plugin.Add(Link());
        var next = Root();
        next.Add(plugin);
        string file = Save(next);

        var (status, _) = await Load(file);

        Assert.Equal(200, status);
        var link = Assert.IsType<LinkedTemplateContainer>(Assert.Single(Assert.IsType<QuietContainer>(Assert.Single(current.Items)).Items));
        Assert.Equal(TemplateLinkState.Resolved, link.LinkState);
    }

    public static TheoryData<string, string> BrokenFiles => new()
    {
        { "cut off", """{ "$type": "NINA.Sequencer.Container.SequenceRootContainer, NINA.Sequencer", "Items": """ },
        { "empty", "null" },
        // Both variables have registered by the time the wrong value ends the load
        { "wrong value at the end", """
            { "$id": "1", "$type": "NINA.Sequencer.Container.SequenceRootContainer, NINA.Sequencer", "Items": [
              { "$type": "NINA.Sequencer.SequenceItem.Expressions.GlobalVariable, NINA.Sequencer", "Parent": { "$ref": "1" }, "Identifier": "stray" },
              { "$type": "NINA.Sequencer.SequenceItem.Expressions.Variable, NINA.Sequencer", "Parent": { "$ref": "1" }, "Identifier": "local" } ],
              "IsExpanded": "maybe" }
            """ }
    };

    [Theory]
    [MemberData(nameof(BrokenFiles))]
    public async Task AFailedLoadLeavesTheOldSequenceAndItsSymbols(string damage, string content)
    {
        var old = current;
        var night = AddGlobal(current, "night");
        var user = new SequentialContainer();
        current.Add(user);
        var expression = new Expression("night + 1", user) { SymbolBroker = broker };
        expression.Evaluate();
        Assert.Equal(43, expression.Value);
        var scopes = UserSymbol.SymbolCache.Keys.ToHashSet();

        var (status, _) = await Load(Write(content));

        Assert.True(status is 400 or 500, $"{damage}: {status}");
        Assert.Same(old, current);
        Assert.Same(night, UserSymbol.FindGlobalSymbol("night"));
        Assert.Equal(["night"], GlobalNames());
        Assert.Equal(scopes, UserSymbol.SymbolCache.Keys.ToHashSet());
        expression.Refresh();
        Assert.Equal(43, expression.Value);
    }

    [Fact]
    public async Task AFailedSwitchLeavesTheOldSymbolsToo()
    {
        var night = AddGlobal(current, "night");
        // A template cannot be put into a new sequence when NINA offers no target area
        string file = Save(new SequentialContainer { Name = "Template" });
        missing = typeof(TargetAreaContainer);

        var (status, _) = await Load(file);

        Assert.Equal(500, status);
        Assert.Same(night, UserSymbol.FindGlobalSymbol("night"));
    }

    [Fact]
    public async Task AFailedLoadLeavesNoSymbolsWhenThereWereNone()
    {
        var (status, _) = await Load(Write((string)BrokenFiles.Last()[1]));

        Assert.True(status is 400 or 500, $"{status}");
        Assert.Empty(GlobalNames());
    }

    [Fact]
    public async Task AnErrorAfterTheSwitchLeavesTheNewSequenceItsSymbols()
    {
        AddGlobal(current, "old");
        var next = Root();
        AddGlobal(next, "night");
        string file = Save(next);
        switched = () => throw new InvalidOperationException("listener");

        var (status, _) = await Load(file);

        Assert.Equal(500, status);
        Assert.Equal(["night"], GlobalNames());
        Assert.True(UserSymbol.FindGlobalSymbol("night")!.Parent == current);
    }

    // ── Clear ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ClearRemovesTheGlobalSymbols()
    {
        var old = current;
        AddGlobal(current, "old");

        var (status, _) = await Send(HttpMethod.Post, "clear");

        Assert.Equal(200, status);
        Assert.NotSame(old, current);
        Assert.Empty(GlobalNames());
    }

    [Fact]
    public async Task AFailedClearLeavesTheOldSequenceAndItsSymbols()
    {
        var old = current;
        var night = AddGlobal(current, "night");
        missing = typeof(TargetAreaContainer);

        var (status, _) = await Send(HttpMethod.Post, "clear");

        Assert.Equal(500, status);
        Assert.Same(old, current);
        Assert.Same(night, UserSymbol.FindGlobalSymbol("night"));
    }

    // ── Reset status ───────────────────────────────────────────────────────

    [Fact]
    public async Task ResetStatusResetsOnlyTheOneItem()
    {
        ISequenceItem before = Item("before"), item = Item("item"), after = Item("after");
        var block = Block("block", before, item, after);
        var next = Block("next", Item("later"));
        current.Add(block);
        current.Add(next);

        var (status, _) = await ResetStatus("item");

        Assert.Equal(200, status);
        Assert.Equal(SequenceEntityStatus.CREATED, item.Status);
        Assert.Equal(SequenceEntityStatus.FINISHED, before.Status);
        Assert.Equal(SequenceEntityStatus.FINISHED, after.Status);
        Assert.Equal(SequenceEntityStatus.FINISHED, next.Status);
        Assert.Equal(SequenceEntityStatus.FINISHED, next.Items[0].Status);
        // The block has to run again to reach the item
        Assert.Equal(SequenceEntityStatus.CREATED, block.Status);
    }

    [Fact]
    public async Task ResetStatusOfAContainerResetsItsContent()
    {
        var inner = Block("inner", Item("deep"));
        var block = Block("block", Item("item"), inner);
        var next = Block("next", Item("later"));
        current.Add(block);
        current.Add(next);

        var (status, _) = await ResetStatus("block");

        Assert.Equal(200, status);
        Assert.All([block, block.Items[0], inner, inner.Items[0]], i => Assert.Equal(SequenceEntityStatus.CREATED, i.Status));
        Assert.All([next, next.Items[0]], i => Assert.Equal(SequenceEntityStatus.FINISHED, i.Status));
    }

    [Theory]
    [InlineData("item")]
    [InlineData("block")]
    public async Task ResetStatusRefusesWhatIsRunning(string name)
    {
        ISequenceItem done = Item("done"), item = Item("item");
        var block = Block("block", done, item);
        current.Add(block);
        item.Status = SequenceEntityStatus.RUNNING;

        var (status, _) = await ResetStatus(name);

        Assert.Equal(409, status);
        Assert.Equal(SequenceEntityStatus.RUNNING, item.Status);
        Assert.Equal(SequenceEntityStatus.FINISHED, done.Status);
        Assert.Equal(SequenceEntityStatus.FINISHED, block.Status);
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private Type? missing;
    private Action? switched;

    private object? New(Type type)
    {
        if (type == missing) return null;
        if (type == typeof(LinkedTemplateContainer)) return new LinkedTemplateContainer(library);
        // Like NINA's factory: a clone, which has the expressions a new one lacks
        return ((ICloneable)Activator.CreateInstance(type)!).Clone();
    }

    private static SequenceRootContainer Root() => new() { Name = "Sequence" };

    private GlobalVariable AddGlobal(ISequenceContainer root, string name)
    {
        var global = new GlobalVariable { SymbolBroker = broker };
        global.Expr = new Expression("42", global) { SymbolBroker = broker };
        global.OriginalExpr = new Expression("42", global) { SymbolBroker = broker };
        global.Identifier = name;
        global.Executed = true;
        root.Add(global);
        return global;
    }

    private static IEnumerable<string> GlobalNames() =>
        UserSymbol.SymbolCache.TryGetValue(UserSymbol.GlobalSymbols, out var symbols) ? symbols.Keys.Order() : [];

    private static ISequenceItem Item(string name) => new Annotation { Name = name, Status = SequenceEntityStatus.FINISHED };

    private static SequentialContainer Block(string name, params ISequenceItem[] items)
    {
        var block = new SequentialContainer { Name = name };
        foreach (var item in items) block.Add(item);
        block.Status = SequenceEntityStatus.FINISHED;
        return block;
    }

    private static TemplateReference Reference() => new()
    {
        SourceKind = TemplateReferenceSourceKind.User,
        RelativePath = "Night.template.json",
        DisplayName = "Night"
    };

    private LinkedTemplateContainer Link() => new(library) { TemplateReference = Reference() };

    private void UpdateLibrary(string itemName)
    {
        var content = new SequentialContainer { Name = "Night" };
        content.Add(new Annotation { Name = itemName });
        library.UpdateTemplates(
            [new TemplatedSequenceContainer(Profile, "LblTemplate_UserTemplates", content, Reference(), null)], true, null);
    }

    /// <summary>Writes the sequence as NINA saves it; its symbols do not stay registered.</summary>
    private string Save(ISequenceContainer sequence)
    {
        string file = Write(new SequenceJsonConverter(factory).Serialize(sequence));
        foreach (var item in sequence.Items.ToList()) sequence.Remove(item);
        return file;
    }

    private string Write(string content)
    {
        File.WriteAllText(Path.Combine(folder, "next.json"), content);
        return "next.json";
    }

    private Task<(int Status, JToken Json)> Load(string file) => Send(HttpMethod.Get, $"load?filePath={file}");

    private async Task<(int Status, JToken Json)> ResetStatus(string name)
    {
        var (_, sequence) = await Send(HttpMethod.Get, "current");
        string id = ((JContainer)sequence).DescendantsAndSelf().OfType<JObject>()
            .First(o => (o.Value<string>("Name") ?? "").Split('_')[0] == name).Value<string>("Id")!;
        return await Send(HttpMethod.Post, $"reset-status?id={id}");
    }

    private async Task<(int Status, JToken Json)> Send(HttpMethod method, string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, path);
                using HttpResponseMessage response = await client.SendAsync(request);
                return ((int)response.StatusCode, JToken.Parse(await response.Content.ReadAsStringAsync()));
            }
            catch (HttpRequestException) when (attempt < 30)
            {
                // The listener may not be up yet.
                await Task.Delay(100);
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        client.Dispose();
        server.Dispose();
        stop.Dispose();
        SequenceController.OnUiThread = uiThread;
        mediators.Dispose();
        UserSymbol.SymbolCache.Clear();
        Directory.Delete(folder, true);
    }
}

/// <summary>A container that does not validate its content.</summary>
public class QuietContainer : SequentialContainer
{
    public override bool Validate() => true;

    public override object Clone() => new QuietContainer();
}

/// <summary>A container that remembers the path its file was read from.</summary>
public class PathProbe : SequentialContainer
{
    public static string? Path { get; set; }

    public override object Clone() => new PathProbe();

    [System.Runtime.Serialization.OnDeserialized]
    public void Remember(System.Runtime.Serialization.StreamingContext context) => Path = context.Context as string;
}
