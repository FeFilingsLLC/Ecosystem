using ES.Engine;
using ES.Engine.Data;
using ES.Engine.Service;
using ES.Proto.Engine;
using Fe.Attributes;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Types;
using Fe.Core.Registry;
using Fe.Data.Interfaces;
using ES.Harness.Transport;
using Grpc.Core.Interceptors;
using Fe.Environment;
using Fe.Linux;
using Fe.TypeResolution;
using Grpc.Core;

namespace ESEngineLinuxService
{
    internal class Program
    {
        #region Constants
        private const string DB_NAME = "sb_data.db";
        const string RPC_ADDRESS = "0.0.0.0";

        const string ESENGINE_RPC_PORT_KEY = HarnessIDs.ENGINE_RPC_PORT;

        // The TLS port is ADDITIONAL and opt-in, so the change lands without a flag day: the plaintext
        // port keeps serving until every client holds a key, then the key is removed from the registry
        // file and the listener with it.
        const string ESENGINE_TLS_PORT_KEY = HarnessIDs.ENGINE_TLS_PORT;
        #endregion

        #region Members
        private static Server? _activeServer;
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

            Logging.Info("Starting ESEngine...");
            Logging.Info($"LocalAppData: {fs.LocalAppData}");
            Logging.Info($"TempFolder: {fs.TempFolder}");
            Logging.Info($"PublicDocuments: {fs.PublicDocuments}");
            Logging.Info($"Desktop: {fs.Desktop}");
            Logging.Info($"Executables: {fs.Executables}");

            // Subscribe to application events
            SubscribeToAppEvents();

            // Get filesystem
            IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

            // Environmental settings
            EnvSettings envSettings = EnvSettings.Create()
                .SetDeployDatabase()
                .SetDatabasePath(Path.Combine(fileSystem.LocalAppData, DB_NAME));

            // Get the manager
            EnvManager manager = EnvManager.GetManager(envSettings);

            // Run setup
            manager.Setup();

            // Start up the rpc service
            Startupesengine();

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

            // Data Source
            ClassRegistry.RegisterSingleton<IDataSource>(typeof(SQLSource));

            // Type Resolver
            ClassRegistry.RegisterSingleton<ITypeResolver>(typeof(DefaultTypeResolver));
        }

        private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                Shutdown();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to gracefully shutdown: {exc.Message}");
            }
        }

        private static void SubscribeToAppEvents()
        {
            AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        }

        private static void Startupesengine()
        {
            ChannelOption maxMessageReceive = new ChannelOption(ChannelOptions.MaxReceiveMessageLength, 32 * 1024 * 1024);
            ChannelOption maxMessageSend = new ChannelOption(ChannelOptions.MaxSendMessageLength, 32 * 1024 * 1024);

            // ⚠️ Same reader as the TLS port. GlobalRegistry loads from the host's own store and ignores
            // HARNESS_REGISTRY, so a package that points the registry elsewhere saw its TLS port honoured and
            // its plaintext port reported as absent — the transport has carried a comment about exactly this
            // split for months. One registry, one reader.
            string rpcPortAtt = HarnessRegistry.Get(ESENGINE_RPC_PORT_KEY);

            // Bind the service
            _activeServer = new Server([maxMessageReceive, maxMessageSend])
            {
                // Revoked device certificates are refused before any method body runs. The TLS layer accepts or
                // rejects by chain; this is the only place a deny list can be enforced (Grpc.Core has no server-side
                // verify callback), and it is read per call so a revocation needs no restart.
                Services = { esengine.BindService(new ESEngineImpl()).Intercept(new DeniedPeerInterceptor(HarnessIDs.SERVICE_ENGINE)) },
            };

            // ⚠️ The plaintext listener is OPT-IN, like the keyed one. It used to be bound unconditionally from a
            // registry value, which meant a box that should serve TLS only could not say so: removing the key made
            // int.Parse(null) stop the service, so the unauthenticated port could not be closed without stopping
            // it. On an internet-facing host that is the difference between a config change and an outage.
            if (HarnessListenerPorts.TryParse(rpcPortAtt, out int plaintextPort, out string plaintextReason))
            {
                _activeServer.Ports.Add(new ServerPort(RPC_ADDRESS, plaintextPort, ServerCredentials.Insecure));
                Logging.Info($"ESEngine plaintext listener on {RPC_ADDRESS}:{plaintextPort} — NO authentication");
            }
            else
            {
                Logging.Info($"ESEngine plaintext listener NOT started — {ESENGINE_RPC_PORT_KEY} {plaintextReason}");
            }

            // The keyed listener, when this box has an identity. Clients must present a certificate whose
            // fingerprint is in /rt/keys/engine.authorized, and they refuse us unless our fingerprint is in
            // their own .known list — both directions, or it is encryption without identity.
            string engineTlsPort = HarnessRegistry.Get(ESENGINE_TLS_PORT_KEY);
            if (!string.IsNullOrWhiteSpace(engineTlsPort))
            {
                try
                {
                    _activeServer.Ports.Add(new ServerPort(
                        RPC_ADDRESS,
                        int.Parse(engineTlsPort),
                        HarnessTls.ServerCredentials(HarnessIDs.SERVICE_ENGINE)));

                    Logging.Info($"ESEngine TLS listener on {RPC_ADDRESS}:{engineTlsPort} — client certificates REQUIRED");
                }
                catch (Exception exc)
                {
                    // Loud, and the plaintext port stays up: a broken key must not take the engine down.
                    Logging.Error($"ESEngine TLS listener NOT started on port {engineTlsPort}: {exc.Message}");
                }
            }
            else
            {
                Logging.Info($"ESEngine TLS listener not configured (no {HarnessIDs.ENGINE_TLS_PORT} in the registry)");
            }

            // Start the server
            _activeServer.Start();

            if (!_activeServer.Ports.Any())
                throw new InvalidOperationException(
                    $"no listener configured for ESEngine — set {HarnessIDs.ENGINE_RPC_PORT} (plaintext) or {HarnessIDs.ENGINE_TLS_PORT} (keyed) in the registry");

            Logging.Info($"ESEngine RPC service started on {RPC_ADDRESS}:{rpcPortAtt}");
        }

        private static void Shutdown()
        {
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