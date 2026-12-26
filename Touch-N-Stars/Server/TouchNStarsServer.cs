using EmbedIO;
using EmbedIO.Actions;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using TouchNStars.Properties;
using System.Threading.Tasks;
using System.Text;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server {
    public class TouchNStarsServer {
        private Thread serverThread;
        private CancellationTokenSource apiToken;
        public WebServer WebServer;
        private V3Server v3;
        private SingleAddress singleAddress;

        private readonly List<string> appEndPoints = ["equipment", "camera", "autofocus", "mount", "guider", "sequence", "settings", "seq-mon", "flat", "dome", "logs", "switch", "flats", "stellarium", "settings", "rotator", "filterwheel", "bahtinov", "plugin1", "plugin2", "plugin3", "plugin4", "plugin5", "plugin6", "plugin7", "plugin8", "plugin9", "plugin10", "plugin11", "plugin12", "plugin13", "plugin14", "plugin15", "plugin16", "plugin17", "plugin18", "plugin19", "plugin20", "plugin21", "plugin22", "plugin23", "plugin24", "plugin25", "plugin26", "plugin27", "plugin28", "plugin29", "plugin30", "plugin31", "plugin32", "plugin33", "plugin34", "plugin35", "plugin36", "plugin37", "plugin38", "plugin39", "plugin40", "plugin41", "plugin42", "plugin43", "plugin44", "plugin45", "plugin46", "plugin47", "plugin48", "plugin49", "plugin50", "plugin51", "plugin52", "plugin53", "plugin54", "plugin55", "plugin56", "plugin57", "plugin58", "plugin59"];

        private int port;
        public TouchNStarsServer(int port) => this.port = port;

        public void CreateServer() {
            string assemblyFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string webAppDir = Path.Combine(assemblyFolder, "app");
            string userLandscapesDir =
                StellariumLandscapeService.ResolvePersistentLandscapesRoot(createIfMissing: true);

            // Suppress EmbedIO verbose logging by unregistering the logger
            try { Swan.Logging.Logger.UnregisterLogger<Swan.Logging.ConsoleLogger>(); } catch { }

            WebServer = new WebServer(o => o
                .WithUrlPrefix($"http://*:{port}")
                .WithMode(HttpListenerMode.EmbedIO))
                .WithModule(new CustomHeaderModule());

            foreach (string endPoint in appEndPoints) {
                WebServer = WebServer.WithModule(new RedirectModule("/" + endPoint, "/")); // redirect all reloads of the app to the root
            }
            v3 = new V3Server(TouchNStars.Mediators, isMountSteered: () => singleAddress?.IsMountSteered == true);
            WebServer = v3.AddModules(WebServer); // /api/v3 and /ws/events; before "/api"
            singleAddress = new SingleAddress(V3Platform.CreateSlewableMount(TouchNStars.Mediators), TouchNStars.Communicator.AskPort);
            WebServer = singleAddress.AddModules(WebServer); // /api/nina, /ws/nina and /ws/mount
            WebServer = WebServer.WithWebApi("/api", m => m
                .WithController<AutofocusController>()   // Autofocus control
                .WithController<DialogController>()      // Dialog endpoints
                .WithController<PHD2Controller>()        // PHD2 guiding endpoints
#if PINS
                .WithController<InternalGuiderController>() // pins internal guider (IAdvancedGuider) endpoints
#endif
                .WithController<TelescopiusController>() // Telescopius PIAAPI proxy
                .WithController<MessageBoxController>()  // TNS MessageBox management
                .WithController<SystemController>()      // System control (shutdown/restart)
                .WithController<SettingsController>()    // Settings management
                .WithController<FavoritesController>()   // Favorites management
                .WithController<TargetSearchController>() // NGC search and target pictures
                .WithController<FramingController>()     // Framing Assistant control
                .WithController<MetricsController>()     // System metrics
#if PINS
                .WithController<LuckyCaptureController>() // Native planetary capture via public broker
#endif
                .WithController<UtilityController>()    // Logs, version, api-port
                .WithController<BahtinovController>()    // Bahtinov mask analysis
#if PINS
                .WithController<INDIController>()        // INDI driver management
#endif
                .WithController<HocusFocusController>()  // HocusFocus plugin integration
                .WithController<HocusFocusOptimizerController>() // HocusFocus star detection optimizer
                .WithController<TPPAController>()        // TPPA / PolarAlignment plugin integration
#if PINS
                .WithController<PinsController>()        // PINS device management
                .WithController<PinsAlarmController>()   // PINS alarm (beep on critical events)
#endif
                .WithController<SequenceController>()    // Sequence item discovery and management
                .WithController<TenMicronController>()   // 10micron model builder integration
                .WithController<LocationController>()    // Profile & mount site location
                .WithController<ProfileController>()     // NINA profile management
                .WithController<MountController>()       // Mount tracking rate control
#if PINS
                .WithController<OnStepXController>()     // pins' native OnStepX mount settings
#endif
                .WithController<GuiderShiftController>() // Guider shift rate (comet tracking)
                .WithController<FlatDeviceController>()  // Flat device multi-filter capture
                .WithController<FilterOffsetController>() // DarksCustoms filter offset calculator
                .WithController<AlpacaDirectController>() // AlpacaDirect static-IP Alpaca device settings
                .WithController<LivestackController>()   // Livestack plugin options and calibration library
                .WithController<ProxyController>()       // Generic proxy for external URLs
                .WithController<FilesystemController>()
                .WithController<FitsAnalysisController>()
                .WithController<RawImageController>()     // Raw sensor data for histogram/stretch
                .WithController<StellariumLandscapeController>()
                .WithController<HipsSurveyController>()  // Atlas survey downloads (DSS, NSNS)
                .WithController<NightSummaryController>()
                .WithController<GroundStationController>()
#if PINS
                .WithController<ConeErrorController>()  // Cone error measurement wizard
#endif
                .WithController<SecureObservatoryController>()); // End of night shutdown and preflight checks
#if PINS
            WebServer = WebServer.WithModule(new MountControlSocket("/ws/mount-control")); // Manual (press-hold) mount slewing, INDI-direct
            WebServer = WebServer.WithModule(new InternalGuiderSocket("/ws/internal-guider")); // Live feed of the pins internal guider
#endif
            WebServer = WebServer.WithStaticFolder(
                StellariumLandscapeService.UserLandscapesRoute,
                userLandscapesDir,
                false);
            // The Atlas surveys are downloaded on demand into the persistent data directory and
            // served from there; the app bundle does not ship any survey tiles.
            foreach (SurveyDefinition survey in SurveyDefinition.All) {
                string surveyDir = HipsSurveyService.ResolvePersistentSurveyRoot(survey, createIfMissing: true);
                WebServer = WebServer.WithStaticFolder(survey.Route, surveyDir, false);
            }
            WebServer = WebServer.WithStaticFolder("/", webAppDir, false); // Register the static folder, which will be used to serve the web app
        }

        public void Start() {
            try {
                Logger.Debug("Creating Touch-N-Stars Webserver");
                CreateServer();
                Logger.Info("Starting Touch-N-Stars Webserver");
                if (WebServer != null) {
                    serverThread = new Thread(() => APITask(WebServer)) {
                        Name = "Touch-N-Stars API Thread"
                    };
                    serverThread.Start();
                    StartV3();
#if PINS
                    Services.Alarm.PinsAlarmService.Instance.Start();
#endif
                    BackgroundWorker.MonitorLogForEvents();
                    BackgroundWorker.MonitorLastAF();
                    AutofocusWatcher.Start();
                    FlatTargetNameService.Start();
                    FilterOffsetController.RecoverInterruptedRun();
#if PINS
                    ConeError.Session.ConeErrorService.Instance.WarnAboutOpenRestore();
#endif
                }
            } catch (Exception ex) {
                Logger.Error($"failed to start web server: {ex}");
            }
        }

        // On its own: nothing starts it again later, so a failure of the other services must not keep the v3 topics
        // empty, and the other way round.
        private void StartV3() {
            try {
                v3.Start();
            } catch (Exception ex) {
                Logger.Error($"failed to start the v3 state: {ex}");
            }
        }

        public void Stop() {
            try {
                // First of all, the mount must not go on moving
                singleAddress?.Dispose();
                singleAddress = null;
                // Before the rest: a failure in one of the other steps must not leave the topics registered with NINA
                v3?.Dispose();
                v3 = null;
#if PINS
                Services.Alarm.PinsAlarmService.Instance.Stop();
                InternalGuiderService.Instance.StopWatching();
#endif
                FlatTargetNameService.Stop();
                apiToken?.Cancel();
                foreach (HipsSurveyService survey in HipsSurveyService.All) {
                    survey.CancelDownload();
                    survey.CancelAllskyBuild();
                }
                WebServer?.Dispose();
                WebServer = null;
                BackgroundWorker.Cleanup();
                AutofocusWatcher.Stop();
            } catch (Exception ex) {
                Logger.Error($"failed to stop API: {ex}");
            }
        }

        // [STAThread]
        private void APITask(WebServer server) {
            Logger.Info("Touch-N-Stars Webserver starting");

            try {
                apiToken = new CancellationTokenSource();
                server.RunAsync(apiToken.Token).Wait();
            } catch (Exception ex) {
                Logger.Error($"failed to start web server: {ex}");
                try {
                    Notification.ShowError($"Failed to start web server, see NINA log for details");
                } catch (Exception notificationEx) {
                    Logger.Warning($"Failed to show error notification: {notificationEx.Message}");
                }
            }
        }
    }

    internal class CustomHeaderModule : WebModuleBase {
        internal CustomHeaderModule() : base("/") {
        }

        protected override async Task OnRequestAsync(IHttpContext context) {
            string requestHeaders = context.Request.Headers["Access-Control-Request-Headers"];
            string allowHeaders = "Content-Type, Authorization, X-Suppress-Toast-404, X-Requested-With, X-Bahtinov-Metadata";

            if (!string.IsNullOrWhiteSpace(requestHeaders)) {
                allowHeaders = $"{allowHeaders}, {requestHeaders}";
            }

            context.Response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, PUT, DELETE, OPTIONS");
            context.Response.Headers.Add("Access-Control-Allow-Headers", allowHeaders);
            context.Response.Headers.Add("Access-Control-Allow-Origin", "*");

            if (context.Request.HttpVerb == HttpVerbs.Options) {
                Logger.Info($"CORS preflight handled. RequestMethod={context.Request.Headers["Access-Control-Request-Method"] ?? "<none>"}; RequestHeaders={requestHeaders ?? "<none>"}");
                context.Response.StatusCode = 200;
                await context.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
                return;
            }
        }

        public override bool IsFinalHandler => false;
    }
}
