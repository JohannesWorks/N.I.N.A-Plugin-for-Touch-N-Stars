using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json;
using NINA.Astrometry.Interfaces;
using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.Logic;
using NINA.Sequencer.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Expressions;
using NINA.Sequencer.SequenceItem.Utility;
using NINA.Sequencer.Serialization;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Utility.DateTimeProvider;
using NINA.ViewModel.Sequencer;
using NINA.ViewModel.Interfaces;
using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

[CollectionDefinition(nameof(SequenceLoadSymbolsTests), DisableParallelization = true)]
public sealed class SequenceLoadSymbolsCollection
{
}

/// <summary>
/// GET /sequence/load with the real sequencer, mediator and symbol cache: the global variables always
/// belong to the sequence that is active afterwards. The mediators and the symbol cache are static, so the
/// tests run alone.
/// </summary>
[Collection(nameof(SequenceLoadSymbolsTests))]
public sealed class SequenceLoadSymbolsTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("tns-sequence-load").FullName;
    private readonly CancellationTokenSource lifetime = new();
    private readonly WebServer server;
    private readonly HttpClient client;
    private readonly SequencerFactory factory;
    private readonly Navigation navigation;
    private readonly SequenceRootContainer active;

    public SequenceLoadSymbolsTests()
    {
        UserSymbol.SymbolCache.Clear();

        var sequenceSettings = InterfaceFake.Create<ISequenceSettings>((method, _) =>
            method.Name == "get_DefaultSequenceFolder" ? folder : null);
        var profile = InterfaceFake.Create<IProfile>((method, _) => method.Name switch
        {
            "get_SequenceSettings" => sequenceSettings,
            "get_PluginSettings" => InterfaceFake.Create<IPluginSettings>((call, args) =>
                call.Name == nameof(IPluginSettings.TryGetValue) ? false : null),
            _ => null
        });
        var profileService = InterfaceFake.Create<IProfileService>((method, _) =>
            method.Name == "get_ActiveProfile" ? profile : null);

        factory = new SequencerFactory(
            profileService,
            [new Annotation(), new GlobalVariable(), new GlobalConstant()],
            new List<ISequenceCondition>(),
            new List<ISequenceTrigger>(),
            [new SequenceRootContainer(), new StartAreaContainer(), new TargetAreaContainer(), new EndAreaContainer(), new SequentialContainer()],
            new List<IDateTimeProvider>(),
            new List<ISequenceEntityUpgrader>());

        active = Root("old", Variable("OLD_VAR", "1"), Constant("OLD_CONST", "2"));
        navigation = new Navigation(factory, new NINA.Sequencer.Sequencer(active));
        var mediator = new SequenceMediator();
        mediator.RegisterSequenceNavigation(navigation);
        SetMediators(profileService, mediator);

        int port = InternalGuiderApiHost.FreePort();
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController(() => new SequenceController()));
        _ = server.RunAsync(lifetime.Token);
        client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/"), Timeout = TimeSpan.FromSeconds(20) };

        Assert.Equal(["OLD_CONST", "OLD_VAR"], GlobalNames());
    }

    public void Dispose()
    {
        lifetime.Cancel();
        client.Dispose();
        server.Dispose();
        typeof(TouchNStars).GetProperty(nameof(TouchNStars.Mediators))!.SetValue(null, null);
        UserSymbol.SymbolCache.Clear();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task ATruncatedFile_LeavesTheActiveSequenceItsSymbols()
    {
        string json = NewSequenceJson();

        Assert.Equal(500, await Load(json[..(json.Length / 2)]));

        AssertOldSequenceIsIntact();
    }

    [Fact]
    public async Task AFileWithNull_LeavesTheActiveSequenceItsSymbols()
    {
        Assert.Equal(400, await Load("null"));

        AssertOldSequenceIsIntact();
    }

    /// <param name="customJsonDefaults">
    /// NINA registers the symbols of a loaded sequence at the end, but while reading when a plugin has set
    /// JsonConvert.DefaultSettings. Then the new variables are there already when the wrong value is read.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWrongValueAtTheEndOfTheFile_LeavesNoSymbolsOfTheNewSequence(bool customJsonDefaults)
    {
        // One of the new variables has the name of an old one: the old one must come back
        string json = Json(Root("new", Variable("NEW_VAR", "3"), Variable("SAME_NAME", "4"))).Replace("SAME_NAME", "OLD_VAR");
        int last = json.LastIndexOf("\"Attempts\": 1", StringComparison.Ordinal);
        json = json[..last] + "\"Attempts\": \"wrong\"" + json[(last + "\"Attempts\": 1".Length)..];
        var previousDefaults = JsonConvert.DefaultSettings;
        try
        {
            if (customJsonDefaults)
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings();

            // What a failed read leaves behind, looked at with the active sequence's symbols set aside
            UserSymbol.SymbolCache.TryRemove(UserSymbol.GlobalSymbols, out var symbols);
            Assert.ThrowsAny<Exception>(() => new SequenceJsonConverter(factory).Deserialize(json));
            Assert.Equal(customJsonDefaults, GlobalNames().Contains("NEW_VAR"));
            UserSymbol.SymbolCache.Clear();
            UserSymbol.SymbolCache[UserSymbol.GlobalSymbols] = symbols!;

            Assert.Equal(500, await Load(json));
        }
        finally
        {
            JsonConvert.DefaultSettings = previousDefaults;
        }

        AssertOldSequenceIsIntact();
    }

    [Fact]
    public async Task AFailedSwitch_LeavesTheActiveSequenceItsSymbols()
    {
        navigation.BeforeSwitch = () => throw new InvalidOperationException("no switch");

        Assert.Equal(500, await Load(NewSequenceJson()));

        AssertOldSequenceIsIntact();
    }

    [Fact]
    public async Task AListenerThatFailsAfterTheSwitch_LeavesTheNewSequenceItsSymbols()
    {
        navigation.AfterSwitch = () => throw new InvalidOperationException("listener");

        Assert.Equal(500, await Load(NewSequenceJson()));

        Assert.NotSame(active, navigation.Sequence2VM.Sequencer.MainContainer);
        Assert.Equal(["NEW_VAR"], GlobalNames());
    }

    [Fact]
    public async Task ALoadedSequence_BringsItsOwnSymbolsOnly()
    {
        Assert.Equal(200, await Load(NewSequenceJson()));

        Assert.NotSame(active, navigation.Sequence2VM.Sequencer.MainContainer);
        Assert.Equal("file", navigation.Sequence2VM.Sequencer.MainContainer.SequenceTitle);
        Assert.Equal(["NEW_VAR"], GlobalNames());
        Assert.NotNull(UserSymbol.FindGlobalSymbol("NEW_VAR"));
        Assert.Null(UserSymbol.FindGlobalSymbol("OLD_VAR"));
    }

    private void AssertOldSequenceIsIntact()
    {
        Assert.Same(active, navigation.Sequence2VM.Sequencer.MainContainer);
        Assert.Equal(["OLD_CONST", "OLD_VAR"], GlobalNames());
        Assert.Same(active, UserSymbol.FindGlobalSymbol("OLD_VAR")?.Parent.Parent);
        Assert.Same(active, UserSymbol.FindGlobalSymbol("OLD_CONST")?.Parent.Parent);
        Assert.All(UserSymbol.SymbolCache.Keys, scope => Assert.Same(UserSymbol.GlobalSymbols, scope));
    }

    private async Task<int> Load(string json)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "file.json"), json);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await client.GetAsync("sequence/load?filePath=file.json");
                return (int)response.StatusCode;
            }
            catch (HttpRequestException) when (attempt < 30)
            {
                // The listener may not be up yet.
                await Task.Delay(100);
            }
        }
    }

    /// <summary>A sequence file as NINA saves it; building it leaves the symbols of the active sequence as they are.</summary>
    private string NewSequenceJson() => Json(Root("new", Variable("NEW_VAR", "3")));

    private string Json(ISequenceRootContainer root)
    {
        string json = new SequenceJsonConverter(factory).Serialize(root);
        foreach (var item in ((ISequenceContainer)root.Items[0]).Items.ToList())
        {
            item.Detach();
        }

        return json;
    }

    private static SequenceRootContainer Root(string name, params ISequenceItem[] items)
    {
        var root = new SequenceRootContainer { Name = name };
        var start = new StartAreaContainer();
        root.Add(start);
        root.Add(new TargetAreaContainer());
        root.Add(new EndAreaContainer());
        foreach (var item in items)
        {
            start.Add(item);
        }

        return root;
    }

    private static GlobalVariable Variable(string name, string value) => new(name, value, null!);

    private static GlobalConstant Constant(string name, string value)
    {
        var constant = new GlobalConstant { Identifier = name };
        constant.Expr = new Expression(value, constant);
        return constant;
    }

    private static string[] GlobalNames() =>
        UserSymbol.SymbolCache.TryGetValue(UserSymbol.GlobalSymbols, out var symbols) ? [.. symbols.Keys.Order()] : [];

    private static void SetMediators(IProfileService profileService, SequenceMediator mediator)
    {
        var constructor = typeof(Mediators).GetConstructors().Single();
        var arguments = constructor.GetParameters().Select(parameter =>
            parameter.ParameterType == typeof(IProfileService) ? profileService
            : parameter.ParameterType.IsInstanceOfType(mediator) ? (object)mediator
            : null).ToArray();
        typeof(TouchNStars).GetProperty(nameof(TouchNStars.Mediators))!.SetValue(null, constructor.Invoke(arguments));
    }

    /// <summary>What the controller reads from NINA's SequenceNavigationVM: the sequencer and its private factory field.</summary>
    public sealed class Navigation(ISequencerFactory sequencerFactory, ISequencer sequencer) : ISequenceNavigationVM
    {
        private readonly ISequencerFactory factory = sequencerFactory;

        public Action? BeforeSwitch { get; set; }
        public Action? AfterSwitch { get; set; }

        public bool Initialized => true;
        public ISequence2VM Sequence2VM { get; } = InterfaceFake.Create<ISequence2VM>((method, _) => method.Name switch
        {
            "get_Sequencer" => sequencer,
            "get_SequencerFactory" => sequencerFactory,
            _ => null
        });

        public void SetAdvancedSequence(ISequenceRootContainer container)
        {
            BeforeSwitch?.Invoke();
            Sequence2VM.Sequencer.MainContainer = container;
            AfterSwitch?.Invoke();
        }

        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public object ActiveSequencerVM { get; set; } = new();
        public ISimpleSequenceVM SimpleSequenceVM => null!;
        public ICommand AddTargetCommand => null!;
        public ICommand ImportTargetsCommand => null!;
        public ICommand LoadSequenceCommand => null!;
        public ICommand LoadTargetSetCommand => null!;
        public ICommand SwitchToAdvancedSequenceCommand => null!;
        public bool CanClose { get; set; }
        public string ContentId => "";
        public ICommand HideCommand => null!;
        public GeometryGroup ImageGeometry { get; set; } = null!;
        public bool IsClosed { get; set; }
        public bool HasSettings { get; set; }
        public bool IsVisible { get; set; }
        public bool IsTool => false;
        public string Title { get; set; } = "";
        public void Hide(object o) { }
        public void SwitchToAdvancedView() { }
        public void SwitchToOverview() { }
        public void AddSimpleTarget(IDeepSkyObject deepSkyObject) { }
        public void AddAdvancedTarget(IDeepSkyObjectContainer container) { }
        public IList<IDeepSkyObjectContainer> GetDeepSkyObjectContainerTemplates() => [];
        public void AddTargetToTargetList(IDeepSkyObjectContainer container) { }
        public IList<IDeepSkyObjectContainer> GetAllTargetsInSimpleSequence() => [];
        public IList<IDeepSkyObjectContainer> GetAllTargetsInAdvancedSequence() => [];
    }
}
