using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Fe.Core;
using ES.Engine;
using ES.Engine.Service;
using ES.Proto.Engine;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace esengineWindowsService
{
    internal class esengineService : IHostedService
    {
        static Server _activeServer = null;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // Subscribe to application
            //  events
            SubscribeToAppEvents();

            return Task.Run(() =>
            {
                // Bind the service
                _activeServer = new Server()
                {
                    Services = { esengine.BindService(new ESEngineImpl()) },
                    Ports = { 
                        new ServerPort(
                            "0.0.0.0",  // RPC Address
                            59696,     // RPC Port TODO : Get this from registry
                            ServerCredentials.Insecure  // TODO : Make secure
                        ) 
                    }
                };

                // Start the server
                _activeServer.Start();
            });
        }

        private static void SubscribeToAppEvents()
        {
            AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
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

        private static void CurrentDomain_ProcessExit(object sender, EventArgs e)
        {
            try
            {
                if (_activeServer == null)
                    return;

                Shutdown();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to gracefully shutdown", exc);
            }
        }

        private static void Shutdown()
        {
            if (_activeServer == null)
                throw new Exception("Server was already shutdown");

            _activeServer.ShutdownAsync();

            _activeServer = null;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                if (_activeServer != null)
                    _activeServer.ShutdownAsync();
            });
        }
    }
}
