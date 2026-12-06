using Microsoft.Extensions.DependencyInjection;

namespace ES.Engine.CenterConsole
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                    fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                });

            // The BlazorWebView's own services (it is a service registration, not a builder extension: the
            // extension is AddMauiBlazorWebView on IServiceCollection).
            builder.Services.AddMauiBlazorWebView();

            // One host, shared by every page: the device's own gRPC/HTTPS over TLS. Singleton because the pages
            // are Blazor components inside this app, and the channel cache must outlive a render.
            builder.Services.AddSingleton<ES.Engine.CenterConsole.Services.DeviceProfileStore>();
            builder.Services.AddSingleton<ES.Engine.CenterConsole.Services.DeviceCertificateStore>();
            builder.Services.AddSingleton<ES.Engine.CenterConsole.Services.DeviceCentralHost>();
            builder.Services.AddSingleton<ES.Central.Ui.ICentralHost>(
                provider => provider.GetRequiredService<ES.Engine.CenterConsole.Services.DeviceCentralHost>());

            builder.Services.AddSingleton<ES.Central.Ui.IKbHost, ES.Engine.CenterConsole.Services.DeviceKbHost>();
builder.Services.AddSingleton<ES.Central.Ui.IRoutineHost, ES.Engine.CenterConsole.Services.DeviceRoutineHost>();

            // The two pages that moved last (Credentials, Engine) need these, and the engine page's proxy
            // picker needs the proxy host. Registered per interface, never as the concrete type alone: a page
            // injects the seam, and this is where the device's answer to it is chosen.
            builder.Services.AddSingleton<ES.Central.Ui.ICredentialsHost, ES.Engine.CenterConsole.Services.DeviceCredentialsHost>();
            builder.Services.AddSingleton<ES.Central.Ui.IEngineTlsHost, ES.Engine.CenterConsole.Services.DeviceEngineTlsHost>();
            builder.Services.AddSingleton<ES.Central.Ui.IEngineAgentHost, ES.Engine.CenterConsole.Services.DeviceEngineAgentHost>();
            builder.Services.AddSingleton<ES.Central.Ui.IProxyHost, ES.Engine.CenterConsole.Services.DeviceProxyHost>();

            // Fingerprints of the credentials this console wrote — the engine's API is write-only, so this is
            // the only way the page can say "that token is the one I set". Singleton: it is one small map per
            // run of the app, and on a device it simply does not survive a restart (no writable /rt/appData).
            builder.Services.AddSingleton<ES.Central.Ui.CredentialNotes>();

            builder.Services.AddSingleton<ES.Engine.CenterConsole.AppShell>();
            builder.Services.AddSingleton<ES.Engine.CenterConsole.Blazor.MainHostPage>();
            builder.Services.AddTransient<ES.Engine.CenterConsole.Blazor.SetupPage>();

            return builder.Build();
        }
    }
}