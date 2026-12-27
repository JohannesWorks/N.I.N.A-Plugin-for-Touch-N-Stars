using System;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using TouchNStars.Server.Controllers;
using Xunit;

namespace NINA.Plugin.NightSummary.Data
{
    /// <summary>Stands in for Night Summary's type of this name, which the controller looks up by reflection.</summary>
    public sealed class SettingsManager
    {
        public static SettingsManager Instance { get; } = new();

        public NightSummarySettings Current { get; set; } = new();

        public int Saved { get; private set; }

        public void Save() => Saved++;
    }

    public sealed class NightSummarySettings
    {
        public string SmtpPassword { get; set; } = "";
        public string DashboardApiKey { get; set; } = "";
        public int DashboardPort { get; set; }
    }
}

namespace TouchNStars.Tests
{
    using NINA.Plugin.NightSummary.Data;

    [Collection(NightSummaryApiCollection.Name)]
    public sealed class NightSummarySettingsApiTests : IDisposable
    {
        private static readonly FieldInfo AssemblyField =
            typeof(NightSummaryController).GetField("_nsAssembly", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly CancellationTokenSource lifetime = new();
        private readonly WebServer server;
        private readonly HttpClient client;

        public NightSummarySettingsApiTests()
        {
            AssemblyField.SetValue(null, typeof(SettingsManager).Assembly);
            SettingsManager.Instance.Current = new NightSummarySettings { DashboardApiKey = "the-key", DashboardPort = 8080 };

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

        [Fact]
        public async Task TheDashboardKey_IsReportedAsSetOnly()
        {
            string body = await Send(HttpMethod.Get);

            Assert.DoesNotContain("the-key", body);
            var settings = JObject.Parse(body)["Response"]!;
            Assert.Null(settings["DashboardApiKey"]);
            Assert.True((bool)settings["DashboardApiKeySet"]!);
            Assert.Equal(8080, (int)settings["DashboardPort"]!);

            SettingsManager.Instance.Current.DashboardApiKey = "";
            Assert.False((bool)JObject.Parse(await Send(HttpMethod.Get))["Response"]!["DashboardApiKeySet"]!);
        }

        [Theory]
        [InlineData("""{"DashboardApiKey": "", "DashboardPort": 9090}""", "the-key")]
        [InlineData("""{"DashboardApiKey": null, "DashboardPort": 9090}""", "the-key")]
        [InlineData("""{"DashboardPort": 9090}""", "the-key")]
        [InlineData("""{"DashboardApiKey": "new-key", "DashboardPort": 9090}""", "new-key")]
        public async Task Saving_ReplacesTheDashboardKeyOnlyWithANewOne(string patch, string expectedKey)
        {
            int saved = SettingsManager.Instance.Saved;

            Assert.True((bool)JObject.Parse(await Send(HttpMethod.Put, patch))["Success"]!);

            Assert.Equal(expectedKey, SettingsManager.Instance.Current.DashboardApiKey);
            Assert.Equal(9090, SettingsManager.Instance.Current.DashboardPort);
            Assert.Equal(saved + 1, SettingsManager.Instance.Saved);
        }

        private async Task<string> Send(HttpMethod method, string? body = null)
        {
            for (int attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, "nightsummary/settings");
                if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                try
                {
                    using var response = await client.SendAsync(request);
                    return await response.Content.ReadAsStringAsync();
                }
                catch (HttpRequestException) when (attempt < 30)
                {
                    // The listener may not be up yet.
                    await Task.Delay(100);
                }
            }
        }
    }
}
