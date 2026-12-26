using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using TouchNStars.Server.Infrastructure;
using TouchNStars.Server.Models;
using TouchNStars.Server.Services;
using TouchNStars.Utility;

namespace TouchNStars.Server.Controllers;

public class AutofocusController : WebApiController
{
    [Route(HttpVerbs.Get, "/autofocus/{action}")]
    public async Task<object> ControlAutofocus(string action)
    {
        bool info = action.Equals("info");
        bool start = action.Equals("start");
        bool stop = action.Equals("stopp");

        if (info)
        {
            return new Dictionary<string, object>() {
                { "Success", true },
                { "autofocus_running", DataContainer.afRun },
                { "newAfGraph", DataContainer.newAfGraph },
                { "afError", DataContainer.afError },
                { "afErrorText", DataContainer.afErrorText },
            };
        }
        if (start)
        {
            // HTTP 200 with Success false and the reason, as the app reads a refused start (backendErrors.js).
            if (ImagingActivity.BusyReason(RigDevices.Camera | RigDevices.Focuser, ActivityNames.Autofocus) is string busy)
            {
                return new Dictionary<string, object>()
                {
                    { "Success", false },
                    { "Error", busy },
                    { "message", $"Fehler beim Starten des Autofokus: {busy}" },
                };
            }

            // The ninaAPI only knows its own and would start a second one beside it
            if (V3.Domains.AutofocusStarter.IsActive)
            {
                const string running = "An autofocus is already running";
                return new Dictionary<string, object>()
                {
                    { "Success", false },
                    { "Error", running },
                    { "message", $"Fehler beim Starten des Autofokus: {running}" },
                };
            }

            bool wasRunning = DataContainer.afRun;
            DataContainer.afRun = true;
            DataContainer.newAfGraph = false;
            DataContainer.afError = false;
            DataContainer.afErrorText = string.Empty;
            DataContainer.RequestAutofocus("app");

            try
            {
                string targetUrl = await AutofocusUrl();
                HttpClient client = new HttpClient();
                HttpResponseMessage response = await client.GetAsync(targetUrl);

                if (response.IsSuccessStatusCode)
                {
                    ApiResponse apiResponse = await response.Content.ReadFromJsonAsync<ApiResponse>();
                    if (apiResponse.Success)
                    {
                        return new Dictionary<string, object>() { { "message", "Autofokus gestartet" } };
                    }
                    else
                    {
                        AutofocusNotStarted(wasRunning);
                        return new Dictionary<string, object>() { { "message", $"Fehler beim Starten des Autofokus: {apiResponse.Error}" } };
                    }
                }
                else
                {
                    AutofocusNotStarted(wasRunning);
                    return new Dictionary<string, object>() { { "message", $"Fehler beim Starten des Autofokus: {response.StatusCode}" } };
                }
            }
            catch (AdvancedApiNotRunningException ex)
            {
                AutofocusNotStarted(wasRunning);
                HttpContext.Response.StatusCode = 503;
                return new Dictionary<string, object>() { { "error", ex.Message } };
            }
            catch (Exception ex)
            {
                AutofocusNotStarted(wasRunning);
                Logger.Error(ex);
                HttpContext.Response.StatusCode = 500;
                return new Dictionary<string, object>() { { "error", "Interner Fehler beim Starten des Autofokus" } };
            }
        }

        if (stop)
        {
            bool isOwn = V3.Domains.AutofocusStarter.CancelCurrent();
            DataContainer.afRun = false;
            DataContainer.newAfGraph = false;
            // One started through /api/v3 is not known to the ninaAPI
            if (isOwn) return new Dictionary<string, object>() { { "message", "Autofokus gestoppt" } };

            try
            {
                string targetUrl = await AutofocusUrl();
                HttpClient client = new HttpClient();
                HttpResponseMessage response = await client.GetAsync(targetUrl + "?cancel=true");

                if (response.IsSuccessStatusCode)
                {
                    ApiResponse apiResponse = await response.Content.ReadFromJsonAsync<ApiResponse>();
                    if (apiResponse.Success)
                    {
                        return new Dictionary<string, object>() { { "message", "Autofokus gestoppt" } };
                    }
                    else
                    {
                        return new Dictionary<string, object>() { { "message", $"Fehler beim Stoppen des Autofokus: {apiResponse.Error}" } };
                    }
                }
                else
                {
                    return new Dictionary<string, object>() { { "message", $"Fehler beim Stoppen des Autofokus: {response.StatusCode}" } };
                }
            }
            catch (AdvancedApiNotRunningException ex)
            {
                HttpContext.Response.StatusCode = 503;
                return new Dictionary<string, object>() { { "error", ex.Message } };
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                HttpContext.Response.StatusCode = 500;
                return new Dictionary<string, object>() { { "error", "Interner Fehler beim Stopoen des Autofokus" } };
            }
        }

        return new Dictionary<string, object>() { { "error", "Ungültige Anfrage" } };
    }

    /// <summary>
    /// Whether an autofocus runs. HocusFocus' own flag when it can be read: it stays set through the clean-up after
    /// the run (focuser return, filter restore, guiding restart), while afRun clears before it. afRun otherwise.
    /// </summary>
    internal static bool IsAutofocusRunning()
        => V3.Domains.AutofocusStarter.IsActive || (FilterOffsetController.IsHocusFocusAutoFocusInProgress() ?? DataContainer.afRun);

    /// <summary>
    /// Asks the Advanced API to cancel its autofocus. A refusal is only logged: it also comes when the autofocus was
    /// started elsewhere (pins MCP, a sequence) or has ended; the caller decides from <see cref="IsAutofocusRunning"/>.
    /// </summary>
    internal static async Task CancelAutofocusAsync()
    {
        // One started through /api/v3 is not known to the Advanced API
        if (V3.Domains.AutofocusStarter.CancelCurrent()) return;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        HttpResponseMessage response = await client.GetAsync(await AutofocusUrl() + "?cancel=true");
        ApiResponse apiResponse = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<ApiResponse>() : null;
        if (apiResponse?.Success != true)
        {
            Logger.Warning($"TNS: the Advanced API did not cancel an autofocus: {apiResponse?.Error ?? response.StatusCode.ToString()}");
        }
    }

    private static async Task<string> AutofocusUrl()
    {
        return $"{await CoreUtility.GetApiUrl()}/equipment/focuser/auto-focus";
    }

    // afRun is set before the start: a refused start (no focuser, ninaAPI not reachable) left it set, and the app showed
    // an autofocus that wasn't running. It goes back to what it was, as ninaAPI also refuses a start while its autofocus
    // still runs
    private static void AutofocusNotStarted(bool wasRunning)
    {
        lock (DataContainer.lockObj)
        {
            DataContainer.afRun = wasRunning;
            DataContainer.RequestAutofocus(null);
        }
    }
}
