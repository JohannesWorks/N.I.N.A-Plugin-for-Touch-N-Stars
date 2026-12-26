using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using TouchNStars.Server.V3.Core;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary><c>/ws/mount</c> over real connections, with the real clock and threads.</summary>
[Collection(HostCollection.Name)]
public sealed class MountSocketTests : IDisposable
{
    private readonly ConcurrentQueue<string> calls = new();
    private readonly SingleAddressHost plugin;
    private SlewableMountStatus status = new(new object(), false, null, false, true, true);
    private bool moves;
    private Action duringMove = () => { };

    public MountSocketTests() => plugin = new SingleAddressHost(InterfaceFake.Create<ISlewableMount>((method, args) =>
    {
        switch (method.Name)
        {
            case "get_TakesRate": return true;
            case "get_Status": return status;
            case "IsMoving": return moves;
            default:
                calls.Enqueue(string.Join(" ", [method.Name, .. args!.Select(arg => $"{arg}")]));
                if (method.Name == "Move") duringMove();
                return null;
        }
    }), () => Task.FromResult<int?>(null));

    public void Dispose() => plugin.Dispose();

    private const string Move = """{"type":"move","press":1,"direction":"east","rate":2}""";
    private static readonly string[] MoveAndStop = ["Move Primary 1 2", "Stop Primary", "Stop Secondary"];

    /// <summary>With the state every client is told first.</summary>
    private async Task<ClientWebSocket> Connect()
    {
        ClientWebSocket socket = await plugin.Connect("/ws/mount");
        AssertJson("""{"type":"state","state":"idle","yours":false}""", await socket.ReceiveJson());
        return socket;
    }

    private static void AssertJson(string expected, JsonNode actual) => Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), actual.ToJsonString());

    private static async Task<JsonNode> ReceiveUntil(ClientWebSocket socket, Func<JsonNode, bool> condition)
    {
        while (true)
        {
            JsonNode message = await socket.ReceiveJson();
            if (condition(message)) return message;
        }
    }

    private static Task<JsonNode> ReceiveState(ClientWebSocket socket, string state) =>
        ReceiveUntil(socket, message => message["state"]?.GetValue<string>() == state);

    private static Task<JsonNode> ReceiveError(ClientWebSocket socket) =>
        ReceiveUntil(socket, message => message["type"]!.GetValue<string>() == "error");

    private async Task Until(int count)
    {
        for (int i = 0; i < 500 && calls.Count < count; i++) await Task.Delay(10);
        Assert.True(calls.Count >= count, string.Join(", ", calls));
    }

    [Fact]
    public async Task Press_and_release()
    {
        using ClientWebSocket client = await Connect();
        using ClientWebSocket other = await Connect();
        await client.SendText(Move);
        AssertJson("""{"type":"state","state":"moving","direction":"east","yours":true,"press":1}""", await ReceiveState(client, "moving"));
        AssertJson("""{"type":"state","state":"moving","direction":"east","yours":false}""", await ReceiveState(other, "moving"));
        await Until(1);
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(800);
            await client.SendText("""{"type":"hold","press":1}""");
            Assert.Equal("moving", (await client.ReceiveJson())["state"]!.GetValue<string>());
        }
        await client.SendText("""{"type":"release","press":1}""");
        AssertJson("""{"type":"state","state":"stopping","yours":false}""", await ReceiveState(client, "stopping"));
        await ReceiveState(client, "idle");
        await ReceiveState(other, "idle");
        Assert.Equal(MoveAndStop, calls);
    }

    [Fact]
    public async Task Silence_stops()
    {
        using ClientWebSocket client = await Connect();
        await client.SendText(Move);
        JsonNode error = await ReceiveError(client);
        Assert.Equal("mount.holdTimeout", error["code"]!.GetValue<string>());
        Assert.Equal(1, error["press"]!.GetValue<int>());
        await ReceiveState(client, "idle");
        Assert.Equal(MoveAndStop, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_client_that_goes_stops_before_the_hold_timeout(bool closes)
    {
        using ClientWebSocket client = await Connect();
        await client.SendText(Move);
        await Until(1);
        long start = Environment.TickCount64;
        if (closes) await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        else client.Abort();
        await Until(3);
        Assert.InRange(Environment.TickCount64 - start, 0, 1500);
        Assert.Equal(MoveAndStop, calls);
    }

    [Fact]
    public async Task The_plugin_stops_the_mount_when_it_ends()
    {
        using ClientWebSocket client = await Connect();
        await client.SendText(Move);
        await Until(1);
        plugin.StopSlewing();
        Assert.Equal(MoveAndStop, calls);
        await client.SendText("""{"type":"move","press":2,"direction":"west","rate":2}""");
        Assert.Equal("server.unexpected", (await ReceiveError(client))["code"]!.GetValue<string>());
        Assert.Equal(MoveAndStop, calls);
    }

    [Fact]
    public async Task Another_client_can_stop_while_the_driver_blocks()
    {
        using var blocked = new ManualResetEventSlim();
        duringMove = () => blocked.Wait(TimeSpan.FromSeconds(20));
        using ClientWebSocket client = await Connect();
        using ClientWebSocket other = await Connect();
        await client.SendText(Move);
        await Until(1);
        await other.SendText("""{"type":"move","press":1,"direction":"north","rate":2}""");
        Assert.Equal("mount.busy", (await ReceiveError(other))["code"]!.GetValue<string>());
        long start = Environment.TickCount64;
        await other.SendText("""{"type":"stop"}""");
        await Until(4);
        Assert.InRange(Environment.TickCount64 - start, 0, 400);
        blocked.Set();
        await ReceiveState(client, "idle");
        Assert.Equal(["Move Primary 1 2", "AbortSlew", "Stop Primary", "Stop Secondary", "Stop Primary", "Stop Secondary"], calls);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"type":"jump","press":1}""")]
    [InlineData("""{"press":1}""")]
    [InlineData("""{"type":"hold"}""")]
    [InlineData("""{"type":"move","press":"x","direction":"east","rate":2}""")]
    [InlineData("""{"type":"move","press":2,"direction":"up","rate":2}""")]
    [InlineData("""{"type":"move","press":2,"direction":"west"}""")]
    [InlineData("""{"type":"move","press":2,"direction":"west","rate":-1}""")]
    public async Task A_message_that_makes_no_sense_ends_the_movement(string message)
    {
        using ClientWebSocket client = await Connect();
        await client.SendText(Move);
        await Until(1);
        long start = Environment.TickCount64;
        await client.SendText(message);
        Assert.Equal("request.invalid", (await ReceiveError(client))["code"]!.GetValue<string>());
        await ReceiveState(client, "idle");
        // Sooner than its silence would end the press
        Assert.InRange(Environment.TickCount64 - start, 0, 1500);
        Assert.Equal(MoveAndStop, calls);
        await client.SendText("""{"type":"move","press":3,"direction":"west","rate":2}""");
        await Until(4);
        Assert.Equal("Move Primary -1 2", calls.Last());
    }

    [Fact]
    public async Task A_parked_mount_is_reported()
    {
        status = status with { AtPark = true };
        using ClientWebSocket client = await Connect();
        await client.SendText(Move);
        JsonNode error = await ReceiveError(client);
        Assert.Equal("mount.parked", error["code"]!.GetValue<string>());
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_stop_that_does_not_help_is_reported_to_all()
    {
        using ClientWebSocket client = await Connect();
        using ClientWebSocket other = await Connect();
        await client.SendText(Move);
        await Until(1);
        moves = true;
        await client.SendText("""{"type":"release","press":1}""");
        // Sockets of the test wait 15 s for a message; this takes as long
        await Task.Delay(8000);
        Assert.Equal("mount.stopNotConfirmed", (await ReceiveError(client))["code"]!.GetValue<string>());
        JsonNode error = await ReceiveError(other);
        Assert.Equal("mount.stopNotConfirmed", error["code"]!.GetValue<string>());
        Assert.Null(error["press"]);
        Assert.DoesNotContain("AbortSlew", calls);
    }

    [Fact]
    public async Task A_client_that_falls_behind_with_reading_loses_its_press_and_its_connection()
    {
        using ClientWebSocket client = await Connect();
        await client.SendText(Move);
        await Until(1);
        // Every one is answered, faster than the answers can be sent, and the press is held all the time
        try
        {
            const string hold = """{"type":"hold","press":1}""";
            for (int i = 0; i < 1_000_000 && calls.Count < 3; i++) await client.SendText(hold).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or TimeoutException) { }
        // Sooner than its silence would end the press
        long start = Environment.TickCount64;
        await Until(3);
        Assert.InRange(Environment.TickCount64 - start, 0, 1000);
        Assert.Equal(MoveAndStop, calls);
        // Disconnected although it still does not read
        await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(async () =>
        {
            for (int i = 0; i < 100; i++)
            {
                await client.SendText("{}");
                await Task.Delay(50);
            }
        });
    }

    [Fact]
    public async Task Requests_that_are_no_handshake()
    {
        Assert.Equal(400, (int)(await plugin.Http.GetAsync("ws/mount")).StatusCode);
        Assert.Equal(404, (int)(await plugin.Http.GetAsync("ws/mount/x")).StatusCode);
        Assert.Equal(405, (int)(await plugin.Http.PostAsync("ws/mount", null)).StatusCode);
    }
}
