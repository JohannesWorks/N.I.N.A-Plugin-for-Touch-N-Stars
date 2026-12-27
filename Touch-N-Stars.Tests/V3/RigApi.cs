using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using EmbedIO;
using TouchNStars.Server;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>NINA's log, written by the test.</summary>
internal sealed class FakeNinaLog : INinaLog
{
    private readonly List<string> unread = new();

    public event Action<string>? Logged;
    public int Listeners => Logged?.GetInvocationList().Length ?? 0;

    /// <summary>One record; seen once somebody catches up, like a line that was only just written.</summary>
    public void Write(string level, string file, string message, string? nextLine = null)
    {
        lock (unread)
        {
            unread.Add($"2026-12-25T21:30:15.5000|{level}|{file}|Connect|120|{message}");
            if (nextLine != null) unread.Add(nextLine);
        }
    }

    public void CatchUp()
    {
        string[] lines;
        lock (unread)
        {
            lines = unread.ToArray();
            unread.Clear();
        }
        foreach (string line in lines) Logged?.Invoke(line);
    }
}

/// <summary>The commands of the contract over HTTP, against a rig that only exists in the test.</summary>
internal sealed class RigApi : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private V3Server v3 = null!;
    private WebServer server = null!;

    public FakeRig Rig { get; private init; } = new();
    public FakeNinaLog Log { get; } = new();
    public FakeFlatRuns Flats { get; } = new();

    public FakeUsbDrives Usb { get; } = new();

    /// <summary>The plugins of others.</summary>
    public FakeAssemblies Installed { get; private init; } = new();

    /// <summary>What keeps devices busy outside of the jobs, such as the shutdown at the end of the night.</summary>
    public string? BusyReason { get; set; }

    /// <summary>Asks the plugin itself, as outside of the tests.</summary>
    public bool AsksPlugin { get; set; }
    public string Session { get; private set; } = "";
    public HttpClient Http => http;
    public ManualSlew ManualSlew => v3.ManualSlew;
    internal FileCommands Files => v3.Files;

    /// <param name="rig">One that is already there, for a server that starts again.</param>
    /// <param name="mountTime">The clock of the stop of the mount.</param>
    /// <param name="jobsTime">The clock for the time a job may take.</param>
    public static async Task<RigApi> StartAsync(FakeRig? rig = null, TimeProvider? mountTime = null, TimeProvider? jobsTime = null, FakeAssemblies? installed = null,
        string autofocusReports = "no such folder")
    {
        var api = new RigApi { Rig = rig ?? new FakeRig(), Installed = installed ?? new() };
        api.Rig.Camera.Info.IsExposing = false;
        api.http.BaseAddress = new Uri($"http://127.0.0.1:{TestPort.Free()}/");
        api.v3 = new V3Server(api.Rig.Mediators, new FakeDialogHost(), autofocusReports, devices => api.AsksPlugin ? V3Server.BusyReason(devices) : api.BusyReason, api.Log, api.Flats,
            mountTime, jobsTime, api.Installed.Find, api.Usb);
        api.server = api.v3.AddModules(new WebServer(o => o.WithUrlPrefix(api.http.BaseAddress.ToString()).WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new CustomHeaderModule()));
        _ = api.server.RunAsync(api.lifetime.Token);
        while (api.server.State != WebServerState.Listening) await Task.Delay(10);
        api.v3.Start();
        await Until(async () => (await api.State())["topics"]!["jobs"] != null);
        api.Session = (string)(await api.State())["session"]!;
        return api;
    }

    public ValueTask DisposeAsync()
    {
        v3.Dispose();
        lifetime.Cancel();
        server.Dispose();
        http.Dispose();
        return ValueTask.CompletedTask;
    }

    public async Task<JsonNode> State() => JsonNode.Parse(await http.GetStringAsync("api/v3/state"))!;

    /// <summary>The body gets a new request id unless it has one.</summary>
    public async Task<(int Status, JsonNode Body)> Send(string method, string path, JsonObject? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), $"api/v3/{path}");
        if (method is "POST" or "PUT")
        {
            body ??= new JsonObject();
            if (!body.ContainsKey("requestId")) body["requestId"] = Guid.NewGuid().ToString();
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
        return ((int)response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    public Task<(int Status, JsonNode Body)> Post(string path, JsonObject? body = null) => Send("POST", path, body);
    public Task<(int Status, JsonNode Body)> Put(string path, JsonObject? body = null) => Send("PUT", path, body);

    /// <summary>Starts a job and returns its id.</summary>
    public async Task<string> StartJob(string path, JsonObject? body = null, string method = "POST")
    {
        (int status, JsonNode answer) = await Send(method, path, body);
        Assert.True(status == 202, $"{path}: {status} {answer.ToJsonString()}");
        return (string)answer["jobId"]!;
    }

    public async Task<JsonNode> Job(string id) => (await Send("GET", $"jobs/{id}")).Body;

    /// <summary>The job once it has ended.</summary>
    public async Task<JsonNode> Ended(string id)
    {
        JsonNode job = null!;
        await Until(async () => (string?)(job = await Job(id))["state"] != "running");
        return job;
    }

    /// <summary>Starts a job and waits for its end.</summary>
    public async Task<JsonNode> RunJob(string path, JsonObject? body = null, string method = "POST") => await Ended(await StartJob(path, body, method));

    public static void AssertSucceeded(JsonNode job, string? result = null)
    {
        Assert.True((string?)job["state"] == "succeeded", job.ToJsonString());
        Assert.Equal(result, job["result"]?.ToJsonString());
    }

    public static void AssertFailed(JsonNode job, string code, string? message = null)
    {
        Assert.True((string?)job["state"] == "failed", job.ToJsonString());
        Assert.Equal(code, (string?)job["error"]!["code"]);
        if (message != null) Assert.Equal(message, (string?)job["error"]!["message"]);
    }

    public static void AssertError((int Status, JsonNode Body) answer, int status, string code, string? message = null)
    {
        Assert.True(status == answer.Status && code == (string?)answer.Body["code"], $"{answer.Status} {answer.Body.ToJsonString()}");
        if (message != null) Assert.Equal(message, (string?)answer.Body["message"]);
    }

    public static async Task Until(Func<Task<bool>> condition)
    {
        for (int i = 0; i < 750; i++)
        {
            if (await condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("Timed out");
    }

    public static Task Until(Func<bool> condition) => Until(() => Task.FromResult(condition()));
}
