using System;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using TouchNStars.Server.Controllers;
using Xunit;

namespace NINA.Plugin.NightSummary.Integration
{
    /// <summary>Stands in for Night Summary's type of this name, which the controller looks up by reflection.</summary>
    public static class NightSummaryApi
    {
        public static string? ResentSession { get; set; }

        public static string Answer { get; set; } = "";

        public static string Resend(string sessionId)
        {
            ResentSession = sessionId;
            return Answer;
        }
    }
}

namespace TouchNStars.Tests
{
    using NINA.Plugin.NightSummary.Integration;

    [Collection(NightSummaryApiCollection.Name)]
    public sealed class NightSummaryResendApiTests : IDisposable
    {
        private static readonly FieldInfo AssemblyField =
            typeof(NightSummaryController).GetField("_nsAssembly", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly CancellationTokenSource lifetime = new();
        private readonly WebServer server;
        private readonly HttpClient client;

        public NightSummaryResendApiTests()
        {
            AssemblyField.SetValue(null, typeof(NightSummaryApi).Assembly);
            NightSummaryApi.ResentSession = null;

            int port = InternalGuiderApiHost.FreePort();
            server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
                .WithWebApi("/api", m => m.WithController(() => new NightSummaryController()));
            _ = server.RunAsync(lifetime.Token);
            client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/"), Timeout = TimeSpan.FromSeconds(20) };
        }

        public void Dispose()
        {
            lifetime.Cancel();
            client.Dispose();
            server.Dispose();
            AssemblyField.SetValue(null, null);
        }

        // Only the plugin's own service knows which session is still being recorded
        [Fact]
        public async Task AResend_GoesThroughTheRunningPlugin()
        {
            NightSummaryApi.Answer = """{"Success":true,"Response":"Report sent","Error":""}""";

            var answer = await Resend("session-1");

            Assert.Equal("session-1", NightSummaryApi.ResentSession);
            Assert.True((bool)answer["Success"]!);
        }

        [Fact]
        public async Task AResendThePluginRefuses_IsReportedAsFailed()
        {
            NightSummaryApi.Answer = """{"Success":false,"Response":null,"Error":"Session not found"}""";

            var answer = await Resend("session-2");

            Assert.False((bool)answer["Success"]!);
            Assert.Equal("Session not found", (string)answer["Error"]!);
        }

        private async Task<JObject> Resend(string sessionId)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var response = await client.PostAsync($"nightsummary/sessions/{sessionId}/resend", null);
                    return JObject.Parse(await response.Content.ReadAsStringAsync());
                }
                catch (HttpRequestException) when (attempt < 30)
                {
                    // The listener may not be up yet.
                    await Task.Delay(100);
                }
            }
        }
    }

    /// <summary>These classes set the same static field of the controller, so they must not run at the same time.</summary>
    [CollectionDefinition(Name)]
    public sealed class NightSummaryApiCollection
    {
        public const string Name = "Night Summary API";
    }
}
