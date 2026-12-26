using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows.Input;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Utility;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Logic;
using NINA.Sequencer.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Utility;
using NINA.Sequencer.Serialization;
using NINA.Sequencer.Validations;
using NINA.ViewModel.Sequencer;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>An instruction that finds fault with itself.</summary>
public class DoubtfulItem : SequenceItem, IValidatable
{
    public IList<string> Issues { get; } = new List<string> { "The camera is not connected" };
    public bool Validate() => false;
    public override object Clone() => new DoubtfulItem();
    public override Task Execute(IProgress<NINA.Core.Model.ApplicationStatus> progress, CancellationToken token) => Task.CompletedTask;
}

/// <summary>The commands of the advanced sequencer over HTTP, on NINA's own containers and mediator.</summary>
[Collection(HostCollection.Name)]
public sealed class SequenceCommandTests : IAsyncLifetime
{
    public class Navigation : InterfaceFake
    {
        /// <summary>Read by its name, as in NINA.</summary>
        internal ISequencerFactory? factory;
    }

    public class Sequencer2 : InterfaceFake
    {
        /// <summary>In NINA's class, but not in its interface.</summary>
        public ICommand? SkipToEndOfSequenceCommand { get; set; }
    }

    private readonly string folder = Directory.CreateTempSubdirectory("tns-v3-sequence-").FullName;
    private readonly Action<Action> uiThread = SequenceController.OnUiThread;
    private readonly FakeCommand endButton = new();
    private readonly SequenceMediator sequence = new();
    private readonly ISequencerFactory factory = InterfaceFake.Create<ISequencerFactory>((method, _) => method switch
    {
        { Name: "get_Upgraders" } => new List<ISequenceEntityUpgrader>(),
        { IsGenericMethod: true } => Activator.CreateInstance(method.GetGenericArguments()[0]),
        _ => null
    });
    private RigApi api = null!;
    private MediatorsScope mediators = null!;
    private ISequenceRootContainer root = FakeSequencer.Empty();
    private bool initialized = true;
    private bool running;
    private int starts;
    private int cancels;

    /// <summary>What NINA does from the start to the end; by default it runs until it is canceled.</summary>
    private Func<CancellationToken, Task> run;

    /// <summary>What happens after NINA was told to start and before it can be canceled.</summary>
    private Action beginning = () => { };
    private CancellationTokenSource? cancellation;

    public SequenceCommandTests()
    {
        run = async token =>
        {
            root.Status = SequenceEntityStatus.RUNNING;
            await Task.Delay(Timeout.Infinite, token);
        };
    }

    public async Task InitializeAsync()
    {
        SequenceController.OnUiThread = action => action();
        ISequencer sequencer = InterfaceFake.Create<ISequencer>((method, _) => method.Name == "get_MainContainer" ? root : null);
        IAsyncCommand start = InterfaceFake.Create<IAsyncCommand>((method, args) => method.Name == "ExecuteAsync" ? Run((bool)args![0]!) : null);
        ICommand cancel = InterfaceFake.Create<ICommand>((method, _) =>
        {
            if (method.Name != "Execute") return null;
            cancels++;
            cancellation?.Cancel();
            return null;
        });
        ISequence2VM sequence2 = DispatchProxy.Create<ISequence2VM, Sequencer2>();
        ((Sequencer2)(object)sequence2).SkipToEndOfSequenceCommand = endButton;
        ((Sequencer2)(object)sequence2).Handler = (method, _) => method.Name switch
        {
            "get_Sequencer" => sequencer,
            "get_IsRunning" => running,
            "get_StartSequenceCommand" => start,
            "get_CancelSequenceCommand" => cancel,
            _ => null
        };
        ISequenceNavigationVM navigation = DispatchProxy.Create<ISequenceNavigationVM, Navigation>();
        ((Navigation)(object)navigation).factory = factory;
        ((Navigation)(object)navigation).Handler = (method, args) =>
        {
            if (method.Name == "SetAdvancedSequence") root = (ISequenceRootContainer)args![0]!;
            return method.Name switch
            {
                "get_Initialized" => initialized,
                "get_Sequence2VM" => sequence2,
                "GetAllTargetsInAdvancedSequence" => ((ISequenceContainer)root.Items[1]).Items.OfType<IDeepSkyObjectContainer>().ToList(),
                _ => null
            };
        };
        sequence.RegisterSequenceNavigation(navigation);

        var rig = new FakeRig(sequence);
        rig.Profiles.Active.SequenceSettings.DefaultSequenceFolder = folder;
        mediators = new MediatorsScope(rig.Mediators);
        api = await RigApi.StartAsync(rig);
        ((ISequenceContainer)root.Items[1]).Add(new Annotation());
    }

    public async Task DisposeAsync()
    {
        await api.DisposeAsync();
        mediators.Dispose();
        SequenceController.OnUiThread = uiThread;
        UserSymbol.SymbolCache.Clear();
        Directory.Delete(folder, true);
    }

    private async Task Run(bool skipsValidation)
    {
        // Otherwise NINA would show a message box
        Assert.True(skipsValidation);
        starts++;
        beginning();
        cancellation = new CancellationTokenSource();
        running = true;
        try
        {
            await run(cancellation.Token);
        }
        catch (Exception ex)
        {
            // As the button of NINA, which only logs it
            if (ex is not OperationCanceledException) api.Log.Write("ERROR", "NotifyTaskCompletion.cs", ex.Message);
        }
        finally
        {
            running = false;
        }
    }

    private Task<(int Status, JsonNode Body)> Start(bool skipValidation = true) => api.Post("sequence/start", new() { ["skipValidation"] = skipValidation });

    private void Save(string name, object container)
    {
        string file = Path.Combine(folder, name + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new SequenceJsonConverter(factory).Serialize((ISequenceContainer)container));
    }

    public static IEnumerable<object[]> Fixtures => ContractCommands.Of("sequence");

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task The_commands_match_the_fixtures(string name)
    {
        Save("M42", FakeSequencer.Empty());
        Save("Winter/Rosette", FakeSequencer.Empty());
        AddTarget();
        running = name == "sequence.skip";
        if (name == "sequence.stop") await Start();
        await ContractCommands.AssertAnswer(api, name, answer =>
        {
            if (answer["sequences"] is JsonArray names) answer["sequences"] = new JsonArray(names.Select(n => (string)n!).Order().Select(n => (JsonNode)n!).ToArray());
        });
    }

    // Start

    [Fact]
    public async Task The_start_answers_when_it_runs_and_a_second_one_is_refused()
    {
        Assert.Equal(200, (await Start()).Status);
        Assert.Equal(SequenceEntityStatus.RUNNING, root.Status);
        ContractCommands.AssertError(await Start(), 409, "sequence.running");
        ContractCommands.AssertError(await api.Post("sequence/reset"), 409, "sequence.running");
        ContractCommands.AssertError(await api.Post("sequence/load", new() { ["content"] = new JsonObject() }), 409, "sequence.running");
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task The_same_request_starts_it_once()
    {
        run = _ => { root.Status = SequenceEntityStatus.FINISHED; return Task.CompletedTask; };
        JsonObject Body() => new() { ["requestId"] = "once", ["skipValidation"] = true };
        Assert.Equal(200, (await api.Post("sequence/start", Body())).Status);
        Assert.Equal(200, (await api.Post("sequence/start", Body())).Status);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task Without_content_or_sequencer_there_is_nothing_to_start()
    {
        root = FakeSequencer.Empty();
        ContractCommands.AssertError(await Start(), 409, "sequence.empty");
        initialized = false;
        ContractCommands.AssertError(await Start(), 409, "sequence.notReady");
        ContractCommands.AssertError(await api.Post("sequence/stop"), 409, "sequence.notReady");
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task Somebody_else_at_the_camera_or_the_shutdown_keeps_it_from_starting()
    {
        api.Rig.Camera.CaptureBlock = this;
        RigApi.AssertError(await Start(), 409, "sequence.busy");
        api.Rig.Camera.CaptureBlock = null;
        api.BusyReason = "The end-of-night shutdown is running";
        RigApi.AssertError(await Start(), 409, "sequence.busy", api.BusyReason);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task Whoever_moves_the_mount_outside_of_the_jobs_keeps_it_from_starting()
    {
        api.AsksPlugin = true;
        var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> guiding = StoppableWork.GuidingStart.RunAsync(default, _ => end.Task);
        using (new MediatorsScope(api.Rig.Mediators)) RigApi.AssertError(await Start(), 409, "sequence.busy");
        end.SetResult(true);
        await guiding;
        Assert.Equal(0, starts);
    }

    [Theory]
    [InlineData("slew", true)]
    [InlineData("slew", false)]
    [InlineData("park", false)]
    [InlineData("home", false)]
    public async Task While_a_job_moves_the_mount_no_sequence_starts(string command, bool center)
    {
        var mount = new FakeMount(api.Rig);
        TaskCompletionSource end = FakeMount.Endless;
        if (center) api.Rig.Solver.Center = async (_, _, _) => { await end.Task; return new NINA.PlateSolving.PlateSolveResult { Success = true }; };
        else mount.Travel = _ => end.Task;
        string id = await api.StartJob($"mount/{command}", command != "slew" ? null : new() { ["rightAscension"] = 83.8, ["declination"] = -5.4, ["center"] = center });
        await RigApi.Until(() => mount.Movements.Length == 1);
        RigApi.AssertError(await Start(), 409, "sequence.busy", "The mount is still moving for another command");
        // Also after a restart of the server, which knows no job of before
        await api.DisposeAsync();
        FakeRig rig = api.Rig;
        api = await RigApi.StartAsync(rig);
        RigApi.AssertError(await Start(), 409, "sequence.busy", "The mount is still moving for another command");
        Assert.Equal(0, starts);
        end.SetResult();
        await RigApi.Until(() => !StoppableWork.MountMove.IsRunning && !StoppableWork.Centering.IsRunning);
        Assert.Equal(200, (await Start()).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_is_wrong_in_a_linked_template_is_found_before_the_start(bool isLoaded)
    {
        var reference = new TemplateReference { SourceKind = TemplateReferenceSourceKind.User, RelativePath = "Night.template.json", DisplayName = "Night" };
        var content = new SequentialContainer { Name = "Night" };
        content.Add(new DoubtfulItem());
        var library = new TemplateLinkResolver();
        void Load() => library.UpdateTemplates([new TemplatedSequenceContainer(api.Rig.Mediators.Profile, "LblTemplate_UserTemplates", content, reference, null)], true, null);
        if (isLoaded) Load();
        // Collapsed, so NINA has not filled it yet
        ((ISequenceContainer)root.Items[1]).Add(new LinkedTemplateContainer(library) { TemplateReference = reference });
        Task<(int Status, JsonNode Body)> starting = Start(skipValidation: false);
        if (!isLoaded)
        {
            await Task.Delay(300);
            Assert.False(starting.IsCompleted);
            Load();
        }
        RigApi.AssertError(await starting, 409, "sequence.hasIssues", "The camera is not connected");
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task What_NINA_would_ask_in_a_message_box_is_an_error()
    {
        var doubtful = new DoubtfulItem();
        ((ISequenceContainer)root.Items[2]).Add(doubtful);
        ContractCommands.AssertError(await Start(skipValidation: false), 409, "sequence.hasIssues");
        Assert.Equal(0, starts);
        doubtful.Status = SequenceEntityStatus.DISABLED;
        Assert.Equal(200, (await Start(skipValidation: false)).Status);
    }

    [Fact]
    public async Task A_start_that_fails_in_NINA_is_an_error()
    {
        root.Status = SequenceEntityStatus.FINISHED;
        run = _ => throw new InvalidOperationException("GlobalStart failed");
        ContractCommands.AssertError(await Start(), 500, "sequence.startFailed");
    }

    // Stop

    [Fact]
    public async Task The_stop_is_a_job_until_nothing_runs_any_more()
    {
        TaskCompletionSource end = FakeMount.Endless;
        run = _ => { root.Status = SequenceEntityStatus.RUNNING; return end.Task; };
        await Start();
        string id = await api.StartJob("sequence/stop");
        await RigApi.Until(() => cancels == 1);
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        RigApi.AssertError(await api.Send("DELETE", $"jobs/{id}"), 409, "jobs.cannotCancel");
        // A second press gets through as well
        string second = await api.StartJob("sequence/stop");
        await RigApi.Until(() => cancels == 2);
        end.SetResult();
        RigApi.AssertSucceeded(await api.Ended(second));
        Assert.Equal(1, starts);
        // Nothing to do is no error
        RigApi.AssertSucceeded(await api.RunJob("sequence/stop"));
    }

    [Fact]
    public async Task A_stop_during_the_start_wins()
    {
        // NINA still reads its templates
        run = token => Task.Delay(Timeout.Infinite, token);
        Task<(int Status, JsonNode Body)> starting = Start();
        await RigApi.Until(() => starts == 1);
        string id = await api.StartJob("sequence/stop");
        ContractCommands.AssertError(await starting, 409, "sequence.startCanceled");
        RigApi.AssertSucceeded(await api.Ended(id));
        Assert.False(running);
    }

    [Fact]
    public async Task A_stop_before_NINA_is_told_to_start_wins()
    {
        using var reached = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        int first = 0;
        SequenceController.OnUiThread = action =>
        {
            if (Interlocked.Increment(ref first) == 1)
            {
                reached.Set();
                go.Wait();
            }
            action();
        };
        Task<(int Status, JsonNode Body)> starting = Start();
        await RigApi.Until(() => reached.IsSet);
        string id = await api.StartJob("sequence/stop");
        go.Set();
        ContractCommands.AssertError(await starting, 409, "sequence.startCanceled");
        RigApi.AssertSucceeded(await api.Ended(id));
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task A_stop_before_NINA_can_be_canceled_wins()
    {
        // On PINS: nothing keeps the stop from coming in between
        beginning = () =>
        {
            api.Post("sequence/stop").Wait();
            Assert.True(SpinWait.SpinUntil(() => cancels == 1, 5000));
        };
        ContractCommands.AssertError(await Start(), 409, "sequence.startCanceled");
        Assert.False(running);
        Assert.Equal(2, cancels);
    }

    [Fact]
    public async Task Without_a_client_the_sequence_goes_on()
    {
        await Start();
        await api.DisposeAsync();
        Assert.True(running);
        Assert.Equal(0, cancels);
        api = await RigApi.StartAsync(api.Rig);
        ContractCommands.AssertError(await Start(), 409, "sequence.running");
    }

    // Skip, reset, target

    [Fact]
    public async Task Skipping_needs_a_running_sequence()
    {
        ContractCommands.AssertError(await api.Post("sequence/skip", new() { ["to"] = "end" }), 409, "sequence.notRunning");
        RigApi.AssertError(await api.Post("sequence/skip", new() { ["to"] = "imaging" }), 400, "request.invalid");
        await Start();
        Assert.Equal(200, (await api.Post("sequence/skip", new() { ["to"] = "next" })).Status);
        Assert.Empty(endButton.Presses);
        Assert.Equal(200, (await api.Post("sequence/skip", new() { ["to"] = "end" })).Status);
        Assert.Single(endButton.Presses);
    }

    [Fact]
    public async Task A_reset_clears_the_progress()
    {
        ISequenceItem item = ((ISequenceContainer)root.Items[1]).Items[0];
        item.Status = SequenceEntityStatus.FINISHED;
        Assert.Equal(200, (await api.Post("sequence/reset")).Status);
        Assert.Equal(SequenceEntityStatus.CREATED, item.Status);
    }

    private TargetContainer AddTarget()
    {
        var target = new TargetContainer("M 31");
        // NINA's own one calculates the altitudes of the night with a library the tests do not have
        target.Target!.DeepSkyObject = InterfaceFake.Create<NINA.Astrometry.Interfaces.IDeepSkyObject>((_, _) => null);
        ((ISequenceContainer)root.Items[1]).Add(target);
        return target;
    }

    private static JsonObject Target(int index) =>
        new() { ["index"] = index, ["name"] = "M 42", ["rightAscension"] = 83.8, ["declination"] = -5.4, ["positionAngle"] = 45 };

    [Fact]
    public async Task A_target_gets_name_place_and_angle()
    {
        TargetContainer target = AddTarget();
        (int status, JsonNode body) = await api.Put("sequence/target", Target(0));
        Assert.True(status == 200, body.ToJsonString());
        Assert.Equal(("M 42", "M 42", 45d), (target.Name, target.Target!.TargetName, target.Target.PositionAngle));
        Assert.Equal((83.8, -5.4, Epoch.J2000), (Math.Round(target.Target.InputCoordinates.Coordinates.RADegrees, 6),
            Math.Round(target.Target.InputCoordinates.Coordinates.Dec, 6), target.Target.InputCoordinates.Coordinates.Epoch));
        RigApi.AssertError(await api.Put("sequence/target", Target(7)), 409, "sequence.noSuchTarget", "The sequence has no target 7");
        foreach (string field in new[] { "index", "name", "rightAscension", "declination", "positionAngle" })
        {
            JsonObject incomplete = Target(0);
            incomplete.Remove(field);
            RigApi.AssertError(await api.Put("sequence/target", incomplete), 400, "request.invalid");
        }
    }

    // Load

    [Fact]
    public async Task Only_sequences_are_listed()
    {
        Save("Night", FakeSequencer.Empty());
        Save("Sub/Deep/Other", FakeSequencer.Empty());
        Save("Template", new SequentialContainer());
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "NINA.Sequencer.Container.SequenceRootContainer");
        string[] names = (await api.Send("GET", "sequence/available")).Body["sequences"]!.AsArray().Select(name => (string)name!).Order().ToArray();
        Assert.Equal(["Night", "Sub/Deep/Other"], names);
    }

    [Fact]
    public async Task A_file_or_its_content_replaces_the_sequence()
    {
        ISequenceRootContainer before = root;
        SequenceRootContainer saved = FakeSequencer.Empty();
        ((ISequenceContainer)saved.Items[0]).Add(new Annotation());
        Save("Sub/Night", saved);
        Assert.Equal(200, (await api.Post("sequence/load", new() { ["name"] = "Sub/Night" })).Status);
        Assert.NotSame(before, root);
        Assert.Equal("Night", root.SequenceTitle);
        Assert.Single(((ISequenceContainer)root.Items[0]).Items);

        before = root;
        // Far more than any other command may send
        JsonObject content = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "Sub", "Night.json")))!.AsObject();
        content["Remark"] = new string('x', 1_000_000);
        Assert.Equal(200, (await api.Post("sequence/load", new() { ["content"] = content })).Status);
        Assert.NotSame(before, root);
        Assert.Equal(0, starts);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("../outside")]
    [InlineData("C:/Windows/win")]
    public async Task Other_files_are_not_there(string name)
    {
        File.WriteAllText(Path.Combine(folder, "..", "outside.json"), "{}");
        try
        {
            RigApi.AssertError(await api.Post("sequence/load", new() { ["name"] = name }), 404, "sequence.notFound");
        }
        finally
        {
            File.Delete(Path.Combine(folder, "..", "outside.json"));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"$type":"Somebody.Unknown, Plugin"}""")]
    public async Task What_NINA_does_not_know_leaves_the_sequence_alone(string content)
    {
        ISequenceRootContainer before = root;
        RigApi.AssertError(await api.Post("sequence/load", new() { ["content"] = JsonNode.Parse(content) }), 422, "sequence.notLoaded");
        Assert.Same(before, root);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"name":"a","content":{}}""")]
    [InlineData("""{"content":[]}""")]
    public async Task Either_a_name_or_a_content_is_needed(string body) =>
        RigApi.AssertError(await api.Post("sequence/load", JsonNode.Parse(body)!.AsObject()), 400, "request.invalid");
}
