using ES.LLM.RpcWrapper;
using ES.LLM.RpcWrapper.Service;
using ES.Proto.Engine;
using ES.Proto.LLM;
using Fe.Attributes;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Types;
using Fe.Core.Registry;
using Fe.Data.Interfaces;
using Fe.Environment;
using Fe.Linux;
using Fe.TypeResolution;
using ES.Harness.Transport;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;

namespace ES.LLMProxy
{
    internal class Program
    {
        /// <summary>Additional keyed listener; absent means plaintext only.</summary>
        const string LLM_PROXY_TLS_PORT_KEY = HarnessIDs.LLM_PROXY_TLS_PORT;

        #region Constants

        #endregion

        #region Members
        private static Server? _activeServer;
        #endregion

        #region Entry
        static void Main(string[] args)
        {
            // Register components
            RegisterComponents();

            // Subscribe to application events
            SubscribeToAppEvents();

            // Start up the rpc service
            StartupLLMProxy();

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

        private static void StartupLLMProxy()
        {
            // Get filesystem
            IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

            // Create directories if they don't exist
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

            Logging.Info("Starting LLM Proxy...");
            Logging.Info($"LocalAppData: {fs.LocalAppData}");
            Logging.Info($"TempFolder: {fs.TempFolder}");
            Logging.Info($"PublicDocuments: {fs.PublicDocuments}");
            Logging.Info($"Desktop: {fs.Desktop}");
            Logging.Info($"Executables: {fs.Executables}");

            // ⚠️ Same reader as the TLS port — see the note in ES.EngineLinuxService.
            string rpcPortAtt = HarnessRegistry.Get(HarnessIDs.LLM_PROXY_SERVICE_PORT);

            // Broadcasting
            string rpcAddress = "0.0.0.0";
            Logging.Info($"Pulled ip: {rpcAddress} port: {rpcPortAtt} from registry");
            
            ChannelOption maxMessageReceive = new ChannelOption(ChannelOptions.MaxReceiveMessageLength, 1024 * 1024 * 8);
            ChannelOption maxMessageSend = new ChannelOption(ChannelOptions.MaxSendMessageLength, 1024 * 1024 * 8);

            // Bind the service
            _activeServer = new Server([maxMessageReceive, maxMessageSend])
            {
                Services = { LLMRPC.BindService(new LLMProxyImpl()).Intercept(new DeniedPeerInterceptor(HarnessIDs.SERVICE_LLM_PROXY)) }, };

            // ⚠️ The plaintext listener is OPT-IN, like the keyed one — see ES.Harness.Transport.HarnessListenerPorts.
            // Binding it unconditionally from a registry value made the unauthenticated port impossible to close
            // without stopping the service (int.Parse(null) on a missing key), which is not a posture an
            // internet-facing host can hold.
            if (HarnessListenerPorts.TryParse(rpcPortAtt, out int plaintextPort, out string plaintextReason))
            {
                _activeServer.Ports.Add(new ServerPort(rpcAddress, plaintextPort, ServerCredentials.Insecure));
                Logging.Info($"llmproxy plaintext listener on {rpcAddress}:{plaintextPort} — NO authentication");
            }
            else
            {
                Logging.Info($"llmproxy plaintext listener NOT started — {HarnessIDs.LLM_PROXY_SERVICE_PORT} {plaintextReason}");
            }

            // The keyed listener, when this box has an identity — ADDITIONAL, so the plaintext port keeps
            // serving until every client holds a key.
            string proxyTlsPort = HarnessRegistry.Get(LLM_PROXY_TLS_PORT_KEY);

            if (!string.IsNullOrWhiteSpace(proxyTlsPort))
            {{
                try
                {{
                    _activeServer.Ports.Add(new ServerPort(rpcAddress, int.Parse(proxyTlsPort),
                                                           HarnessTls.ServerCredentials(HarnessIDs.SERVICE_LLM_PROXY)));

                    Logging.Info($"llmproxy TLS listener on {{rpcAddress}}:{{proxyTlsPort}} — client certificates REQUIRED");
                }}
                catch (Exception exc)
                {{
                    Logging.Error($"llmproxy TLS listener NOT started on port {{proxyTlsPort}}: {{exc.Message}}");
                }}
            }}

            Logging.Info($"LLM Proxy listening on {rpcAddress}:{rpcPortAtt}");

            // Start the server
            _activeServer.Start();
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
