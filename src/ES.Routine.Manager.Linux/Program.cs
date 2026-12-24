using ES.Proto.Routine;
using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.AgentRun;
using ES.Routine.TaskHandlers.ChangeWatchTask;
using ES.Routine.TaskHandlers.CollectTask;
using ES.Routine.TaskHandlers.ForEachTask;
using ES.Routine.TaskHandlers.DiscordBot;
using ES.Routine.TaskHandlers.Git;
using ES.Routine.TaskHandlers.GuardTask;
using ES.Routine.TaskHandlers.HttpTask;
using ES.Routine.TaskHandlers.JsonTask;
using ES.Routine.TaskHandlers.Text;
using ES.Routine.TaskHandlers.VersionTask;
using ES.Routine.TaskHandlers.LLMQuery;
using ES.Routine.TaskHandlers.NotifyTask;
using ES.Routine.TaskHandlers.RouteTask;
using ES.Routine.TaskHandlers.WaitTask;
using Fe.Attributes;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Registry;
using Fe.Linux;
using ES.Harness.Transport;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace ES.Routine.Manager.Linux
{
    internal class Program
    {
        #region Constants
        const string ROUTINE_MANAGER_SERVICE_PORT_KEY = HarnessIDs.ROUTINE_MANAGER_SERVICE_PORT;

        /// <summary>Additional keyed listener; absent means plaintext only.</summary>
        const string ROUTINE_MANAGER_TLS_PORT_KEY = HarnessIDs.ROUTINE_MANAGER_TLS_PORT;
        #endregion

        #region Members
        private static Server? _activeServer;

        private static ESRoutineImpl _routines;

        private static HttpTriggerListener _triggerListener;
        #endregion

        #region Entry
        static void Main(string[] args)
        {
            // Register components
            RegisterComponents();

            // Create directories if they don't exist
            IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
            if (!Directory.Exists(fs.LocalAppData))
                Directory.CreateDirectory(fs.LocalAppData);
            if (!Directory.Exists(fs.TempFolder))
                Directory.CreateDirectory(fs.TempFolder);
            if (!Directory.Exists(fs.PublicDocuments))
                Directory.CreateDirectory(fs.PublicDocuments);
            if (!Directory.Exists(fs.Desktop))
                Directory.CreateDirectory(fs.Desktop);
            if (!Directory.Exists(fs.Executables))
                Directory.CreateDirectory(fs.Executables);

            Logging.Info("Starting Routine Manager...");
            Logging.Info($"LocalAppData: {fs.LocalAppData}");
            Logging.Info($"TempFolder: {fs.TempFolder}");
            Logging.Info($"PublicDocuments: {fs.PublicDocuments}");
            Logging.Info($"Desktop: {fs.Desktop}");
            Logging.Info($"Executables: {fs.Executables}");


            // Subscribe to application events
            SubscribeToAppEvents();

            // Start up the rpc service
            StartupRoutineManager();

            // Infinite loop
            while (true) { Thread.Sleep(100); }
        }
        #endregion

        #region Methods
        private static void RegisterComponents()
        {
            // Linux components
            ClassRegistration.RegisterLinuxComponents();

            // Set the logging level
#if DEBUG
            Logging.Level = LoggingLevel.Debug;
#else
            Logging.Level = LoggingLevel.Error;
#endif

            // Register known handlers.
            //
            // This list IS the roster: the registry does not scan assemblies, so a handler
            // that ships in this directory but is not named here does not exist as far as
            // the runner is concerned. A step calling it fails the run with
            // "No handler found for task |X|" — loud, but a long way from the cause.
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(DiscordTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(LLMQueryHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(GitTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(AgentRunHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(WaitTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(RouteTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(NotifyTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(GuardTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(ChangeWatchTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(CollectTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(ForEachTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(HttpTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(JsonTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(TextTaskHandler));
            ClassRegistry.RegisterImplementation<IRoutineTaskHandler>(typeof(VersionTaskHandler));
        }

        private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                Shutdown();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to gracefully shutdown", exc);
            }
        }

        private static void SubscribeToAppEvents()
        {
            AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        }

        private static void StartupRoutineManager()
        {
            // Get filesystem
            IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();
            // ⚠️ Same reader as the TLS port — see the note in ES.EngineLinuxService.
            string rpcPortAtt = HarnessRegistry.Get(ROUTINE_MANAGER_SERVICE_PORT_KEY);

            // Broadcasting
            string rpcAddress = "0.0.0.0";
            Logging.Info($"Pulled ip: {rpcAddress} port: {rpcPortAtt} from registry");

            ChannelOption maxMessageReceive = new ChannelOption(ChannelOptions.MaxReceiveMessageLength, ESRoutineImpl.MAX_MESSAGE_LENGTH);
            ChannelOption maxMessageSend = new ChannelOption(ChannelOptions.MaxSendMessageLength, ESRoutineImpl.MAX_MESSAGE_LENGTH);

            // Held, not inline: the HTTP trigger front talks to the same instance,
            // so a trigger and the scheduler share one set of routines and runs.
            _routines = new ESRoutineImpl();

            // Bind the service
            _activeServer = new Server([maxMessageReceive, maxMessageSend])
            {
                Services = { esroutine.BindService(_routines).Intercept(new DeniedPeerInterceptor(HarnessIDs.SERVICE_ROUTINE)) }, };

            // ⚠️ The plaintext listener is OPT-IN, like the keyed one — see ES.Harness.Transport.HarnessListenerPorts.
            // Binding it unconditionally from a registry value made the unauthenticated port impossible to close
            // without stopping the service (int.Parse(null) on a missing key), which is not a posture an
            // internet-facing host can hold.
            if (HarnessListenerPorts.TryParse(rpcPortAtt, out int plaintextPort, out string plaintextReason))
            {
                _activeServer.Ports.Add(new ServerPort(rpcAddress, plaintextPort, ServerCredentials.Insecure));
                Logging.Info($"esroutine plaintext listener on {rpcAddress}:{plaintextPort} — NO authentication");
            }
            else
            {
                Logging.Info($"esroutine plaintext listener NOT started — {ROUTINE_MANAGER_SERVICE_PORT_KEY} {plaintextReason}");
            }

            // The keyed listener, when this box has an identity — ADDITIONAL, so the plaintext port keeps
            // serving until every client holds a key.
            string routineTlsPort = HarnessRegistry.Get(ROUTINE_MANAGER_TLS_PORT_KEY);

            if (!string.IsNullOrWhiteSpace(routineTlsPort))
            {{
                try
                {{
                    _activeServer.Ports.Add(new ServerPort(rpcAddress, int.Parse(routineTlsPort),
                                                           HarnessTls.ServerCredentials(HarnessIDs.SERVICE_ROUTINE)));

                    // ⚠️ Single braces. Doubled ones are an ESCAPE and print the placeholders literally, which is
                    // what this line did: the journal said "listener on {rpcAddress}:{routineTlsPort}" and named
                    // neither the address nor the port it had just bound.
                    Logging.Info($"esroutine TLS listener on {rpcAddress}:{routineTlsPort} — client certificates REQUIRED");
                }}
                catch (Exception exc)
                {{
                    Logging.Error($"esroutine TLS listener NOT started on port {routineTlsPort}: {exc.Message}");
                }}
            }}

            Logging.Info($"Routine Manager listening on {rpcAddress}:{rpcPortAtt}");

            // Start the server
            _activeServer.Start();

            StartTriggerListener();
        }

        /// <summary>
        /// The HTTP/JSON trigger front.
        ///
        /// It does NOT start without a key. An endpoint that can start agent work,
        /// reachable with no credential, is worse than no endpoint — and this
        /// manager's gRPC port has no authentication of its own, so HTTP must not
        /// quietly be the unauthenticated way in.
        /// </summary>
        private static void StartTriggerListener()
        {
            RoutineKeys keys = RoutineKeys.Resolve();

            if (!keys.AnyConfigured)
            {
                Logging.Error("No routine HTTP key configured, so the HTTP endpoint is NOT listening. Set "
                              + $"{RoutineKeys.TRIGGER_ENV}/{RoutineKeys.AUTHORING_ENV}/{RoutineKeys.OWNER_ENV}, or put "
                              + $"the keys in {RoutineKeys.TriggerFile}, {RoutineKeys.AuthoringFile} and "
                              + $"{RoutineKeys.OwnerFile} (0600).");

                return;
            }

            if (string.IsNullOrEmpty(keys.Trigger))
                Logging.Error("No trigger key configured: POST /trigger/{id} is refused. Existing callers on other "
                              + "boxes will fail until it is restored.");

            if (string.IsNullOrEmpty(keys.Authoring))
                Logging.Error("No authoring key configured: an agent cannot create or read routines over HTTP.");

            if (string.IsNullOrEmpty(keys.Owner))
                Logging.Error("No owner key configured: nothing can enable, disable or delete a live routine over HTTP.");

            int port = ESRoutineImpl.ReadSetting(HttpTriggerListener.PORT_KEY, HttpTriggerListener.DEFAULT_PORT);

            _triggerListener = new HttpTriggerListener(_routines, keys, port);

            if (!_triggerListener.Start())
                _triggerListener = null;
        }

        private static void Shutdown()
        {
            _triggerListener?.Stop();
            _triggerListener = null;

            if (_activeServer == null)
                throw new Exception("Server was already shutdown");

            _activeServer.ShutdownAsync();

            _activeServer = null;
        }

        private static void CurrentDomain_ProcessExit(object? sender, EventArgs e)
        {
            try
            {
                if (_activeServer == null)
                    return;

                Shutdown();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to gracefully shutdown: {exc.Message}");
            }
        }
        #endregion
    }
}
