using System.Reflection;
using NINA.Core.Model;
using NINA.Plugin.Interfaces;
using NINA.Plugin.Messaging;
using TouchNStars.Server.V3.Integrations;

namespace TouchNStars.Tests.V3;

/// <summary>Which plugins of others are installed, by the name of their assembly.</summary>
internal sealed class FakeAssemblies : Dictionary<string, string>
{
    public const string Tppa = "NINA.Plugins.PolarAlignment";
    public const string Livestack = "nina.plugin.livestack";

    public ForeignAssembly? Find(string name) => TryGetValue(name, out string? version) ? new(Assembly.GetExecutingAssembly(), Version.Parse(version)) : null;
}

internal sealed class FakeMessage(string topic, object? content, Guid? correlation = null) : IMessage
{
    public Guid SenderId => Guid.Empty;
    public string Sender => "test";
    public DateTimeOffset SentAt => default;
    public Guid MessageId => Guid.Empty;
    public DateTimeOffset? Expiration => null;
    public Guid? CorrelationId => correlation;
    public int Version => 1;
    public IDictionary<string, object> CustomHeaders { get; } = new Dictionary<string, object>();
    public string Topic => topic;
    public object? Content => content;
}

/// <summary>TPPA's window as it behaves in NINA, on NINA's own broker.</summary>
internal sealed class FakeTppa
{
    private const string Prefix = "PolarAlignmentPlugin_";

    /// <summary>Found by this name.</summary>
    internal sealed class DockablePolarAlignmentVM(FakeTppa owner) : ISubscriber
    {
        public object ExecuteCommand => owner.Command;
        public object PolarAlignment => owner.Alignment;
        public Task OnMessageReceived(IMessage message) => owner.Receive(message);
    }

    internal sealed class ExecuteCommand
    {
        public volatile bool Running;
        public Func<bool>? Asked { get; set; }
        public bool IsRunning => Asked?.Invoke() ?? Running;
    }

    /// <summary>In the window and in sequences. Found by this name.</summary>
    internal sealed class PolarAlignment : ISubscriber
    {
        public bool IsPausing { get; set; }
        public string Status { get; set; } = "CREATED";
        public IList<string> Issues { get; set; } = [];
        public bool ManualMode { get; set; }
        public bool StartFromCurrentPosition { get; set; }
        public Task OnMessageReceived(IMessage message)
        {
            if (Status == "RUNNING") IsPausing = message.Topic.EndsWith("PauseAlignment");
            return Task.CompletedTask;
        }
    }

    private readonly MessageBroker broker;
    private readonly DockablePolarAlignmentVM window;
    private Guid alignment;

    public FakeTppa(MessageBroker broker)
    {
        this.broker = broker;
        window = new DockablePolarAlignmentVM(this);
        foreach (string topic in (string[])["DockablePolarAlignmentVM_StartAlignment", "DockablePolarAlignmentVM_StopAlignment", "PolarAlignment_PauseAlignment", "PolarAlignment_ResumeAlignment"])
        {
            broker.Subscribe(Prefix + topic, window);
        }
        foreach (string topic in (string[])["PolarAlignment_PauseAlignment", "PolarAlignment_ResumeAlignment"])
        {
            broker.Subscribe(Prefix + topic, Alignment);
            broker.Subscribe(Prefix + topic, InSequence);
        }
    }

    public ExecuteCommand Command { get; } = new();
    public PolarAlignment Alignment { get; } = new();

    /// <summary>One of a sequence.</summary>
    public PolarAlignment InSequence { get; } = new();

    /// <summary>It waits for the user to turn the mount, and is deaf to everything but a pause.</summary>
    public bool WaitsForTheUser { get; set; }
    private bool isCanceled;

    /// <summary>The commands it has got, the stops only once in a row.</summary>
    public List<string> Commands { get; } = new();
    public object? StartContent { get; private set; }

    /// <summary>What NINA's validation finds.</summary>
    public string[] Refuses { get; set; } = [];
    public bool IgnoresStart { get; set; }

    /// <summary>Which of the settings it takes.</summary>
    public string[] Knows { get; set; } = ["ManualMode", "StartFromCurrentPosition"];

    /// <summary>For how many stops it goes on.</summary>
    public int IgnoresStops { get; set; }

    /// <summary>Holds a start back within the message until it is done.</summary>
    public Task Begins { get; set; } = Task.CompletedTask;

    public void Leave() => broker.Unsubscribe(Prefix + "DockablePolarAlignmentVM_StartAlignment", window);

    private async Task Receive(IMessage message)
    {
        string command = message.Topic[(message.Topic.LastIndexOf('_') + 1)..].Replace("Alignment", "");
        lock (Commands)
        {
            if (command != "Stop" || Commands.LastOrDefault() != "Stop") Commands.Add(command);
        }
        switch (command)
        {
            case "Start":
                StartContent = message.Content;
                await Begins;
                foreach (string name in Knows) typeof(PolarAlignment).GetProperty(name)!.SetValue(Alignment, message.Content!.GetType().GetProperty(name)!.GetValue(message.Content));
                if (!IgnoresStart) Run();
                break;
            case "Stop":
                if (!Command.Running || IgnoresStops-- > 0) break;
                isCanceled = true;
                if (!WaitsForTheUser) End("CREATED");
                break;
            case "Pause":
                if (WaitsForTheUser && isCanceled) End("CREATED");
                break;
        }
    }

    /// <summary>As its button at the computer.</summary>
    public void Run()
    {
        Alignment.Issues = Refuses;
        Alignment.Status = Refuses.Length > 0 ? "FAILED" : "RUNNING";
        alignment = Guid.NewGuid();
        isCanceled = false;
        Command.Running = Refuses.Length == 0;
    }

    public void End(string status, params string[] issues)
    {
        Alignment.Status = status;
        Alignment.Issues = issues;
        Alignment.IsPausing = false;
        Command.Running = false;
    }

    public Task Say(string status, double progress = -1, Guid? of = null) =>
        broker.Publish(new FakeMessage(Prefix + "PolarAlignment_Progress", new ApplicationStatus { Status = status, Progress = progress }, of ?? alignment));

    public Task Measure(object content, Guid? of = null) =>
        broker.Publish(new FakeMessage(Prefix + "PolarAlignment_AlignmentError", content, of ?? alignment));

    public Task Measure(double azimuth, double altitude, double total) =>
        Measure(new { AzimuthError = azimuth, AltitudeError = altitude, TotalError = total, AlignmentTolerance = 1.0 });
}
