using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>
/// The Night Summary endpoints against a stand-in for the plugin: its public facade
/// (NINA.Plugin.NightSummary.Integration.NightSummaryApi) and, next to it as in the real one, the
/// settings with the secrets in clear text. Both are found by assembly and type name as in NINA.
/// </summary>
public sealed class NightSummaryApiTests : IDisposable
{
    /// <summary>The members the plugin's SettingsManager.Instance has, as far as the endpoints could read them.</summary>
    public class SettingsStore
    {
        public static readonly SettingsStore Shared = new();
        public PlainSettings Current { get; } = new();
    }

    public class PlainSettings
    {
        public string SmtpPassword => "clear-text-smtp";
        public string DiscordWebhookUrl => "clear-text-discord";
        public string PushoverAppToken => "clear-text-app";
        public string PushoverUserKey => "clear-text-user";
        public string DashboardApiKey => "clear-text-dashboard";
    }

    private static readonly Assembly BeforeTheFacade = Assembly("NINA.Plugin.NightSummary.BeforeTheFacade", _ => { });

    static NightSummaryApiTests() => Assembly("NINA.Plugin.NightSummary", module =>
    {
        TypeBuilder manager = module.DefineType("NINA.Plugin.NightSummary.Data.SettingsManager", TypeAttributes.Public);
        MethodBuilder instance = Method(manager, "get_Instance", typeof(SettingsStore), null, il =>
            il.Emit(OpCodes.Ldsfld, typeof(SettingsStore).GetField(nameof(SettingsStore.Shared))!));
        manager.DefineProperty("Instance", PropertyAttributes.None, typeof(SettingsStore), null).SetGetMethod(instance);
        manager.CreateType();

        TypeBuilder api = module.DefineType("NINA.Plugin.NightSummary.Integration.NightSummaryApi",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        Answer(api, "Status", null, """{"Success":true,"Response":{"Installed":true,"Version":"3.3.3.0","ApiVersion":"1.0","SessionCount":7}}""");
        Answer(api, "Sessions", typeof(int), """{"Success":true,"Response":[{"SessionId":"s1"}]}""");
        Answer(api, "GetSettings", null, """{"Success":true,"Response":{"DashboardEnabled":true,"DashboardApiKeySet":true,"SmtpPasswordSet":false}}""");
        Echo(api, "UpdateSettings");
        Echo(api, "Resend");
        Echo(api, "DeleteSession");
        api.CreateType();
    });

    private readonly Func<Assembly> find = NightSummaryController.FindNightSummary;
    private readonly CancellationTokenSource stop = new();
    private readonly WebServer server;
    private readonly HttpClient client;

    public NightSummaryApiTests()
    {
        int port = TestPort.Free();
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController(() => new NightSummaryController()));
        _ = server.RunAsync(stop.Token);
        client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/nightsummary/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    [Fact]
    public async Task StatusComesFromTheFacade()
    {
        JObject json = await Send("GET", "status");
        Assert.True(json["Response"]!.Value<bool>("Installed"));
        Assert.Equal("1.0", json["Response"]!.Value<string>("ApiVersion"));
        Assert.Equal(7, json["Response"]!.Value<int>("SessionCount"));
    }

    [Fact]
    public async Task SessionsComeFromTheFacade()
    {
        JObject json = await Send("GET", "sessions?limit=5");
        Assert.Equal("s1", json["Response"]![0]!.Value<string>("SessionId"));
    }

    [Fact]
    public async Task SettingsHoldNoSecret()
    {
        JObject json = await Send("GET", "settings");
        Assert.True(json["Response"]!.Value<bool>("DashboardApiKeySet"));
        Assert.NotNull(json["Response"]!["_filterNames"]);
        Assert.DoesNotContain("clear-text", json.ToString());
        Assert.False(((JObject)json["Response"]!).ContainsKey("DashboardApiKey"));
    }

    [Theory]
    [InlineData("POST", "sessions/s1/resend", null, "Resend", "s1")]
    [InlineData("DELETE", "sessions/s1", null, "DeleteSession", "s1")]
    [InlineData("PUT", "settings", "7", "UpdateSettings", "7")]
    public async Task ChangesGoThroughTheFacade(string verb, string path, string? body, string method, string argument)
    {
        JObject json = await Send(verb, path, body);
        Assert.Equal(method, json.Value<string>("Method"));
        Assert.Equal(argument, json.Value<string>("Argument"));
    }

    [Theory]
    [InlineData("GET", "status")]
    [InlineData("GET", "sessions")]
    [InlineData("GET", "sessions/s1")]
    [InlineData("DELETE", "sessions/s1")]
    [InlineData("POST", "sessions/s1/resend")]
    [InlineData("GET", "settings")]
    [InlineData("PUT", "settings")]
    [InlineData("POST", "test-email")]
    [InlineData("POST", "test-discord")]
    [InlineData("POST", "test-pushover")]
    public async Task AMissingAndATooOldPluginAreToldApart(string verb, string path)
    {
        NightSummaryController.FindNightSummary = () => null!;
        JObject missing = await Send(verb, path, "{}");
        NightSummaryController.FindNightSummary = () => BeforeTheFacade;
        JObject tooOld = await Send(verb, path, "{}");

        Assert.False(missing.Value<bool>("Success"));
        Assert.Equal("Night Summary plugin not loaded", missing.Value<string>("Error"));
        Assert.False(tooOld.Value<bool>("Success"));
        Assert.Contains("(3.2.0.0) is too old", tooOld.Value<string>("Error"));
    }

    [Fact]
    public async Task StatusOfAnUnusablePluginIsNotInstalled()
    {
        NightSummaryController.FindNightSummary = () => null!;
        var missing = (JObject)(await Send("GET", "status"))["Response"]!;
        Assert.False(missing.Value<bool?>("Installed"));
        Assert.False(missing.Value<bool?>("TooOld"));

        // The released app asks for Installed only and must not open the page
        NightSummaryController.FindNightSummary = () => BeforeTheFacade;
        var tooOld = (JObject)(await Send("GET", "status"))["Response"]!;
        Assert.False(tooOld.Value<bool?>("Installed"));
        Assert.True(tooOld.Value<bool?>("TooOld"));
        Assert.Equal("3.2.0.0", tooOld.Value<string>("Version"));
    }

    private async Task<JObject> Send(string verb, string path, string? body = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(verb), path);
            if (body != null && verb != "GET") request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            try
            {
                using HttpResponseMessage response = await client.SendAsync(request);
                return JObject.Parse(await response.Content.ReadAsStringAsync());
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
        NightSummaryController.FindNightSummary = find;
        stop.Cancel();
        client.Dispose();
        server.Dispose();
        stop.Dispose();
    }

    private static Assembly Assembly(string name, Action<ModuleBuilder> define)
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(name) { Version = new Version(3, 2, 0, 0) }, AssemblyBuilderAccess.Run);
        define(assembly.DefineDynamicModule("main"));
        return assembly;
    }

    private static MethodBuilder Method(TypeBuilder type, string name, Type result, Type? parameter, Action<ILGenerator> body)
    {
        MethodBuilder method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, result,
            parameter == null ? Type.EmptyTypes : [parameter]);
        ILGenerator il = method.GetILGenerator();
        body(il);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private static void Answer(TypeBuilder type, string name, Type? parameter, string json) =>
        Method(type, name, typeof(string), parameter, il => il.Emit(OpCodes.Ldstr, json));

    /// <summary>A method that answers with its name and the argument it was called with.</summary>
    private static void Echo(TypeBuilder type, string name) => Method(type, name, typeof(string), typeof(string), il =>
    {
        il.Emit(OpCodes.Ldstr, $"{{\"Success\":true,\"Method\":\"{name}\",\"Argument\":\"");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "\"}");
        il.Emit(OpCodes.Call, typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string), typeof(string)])!);
    });
}
