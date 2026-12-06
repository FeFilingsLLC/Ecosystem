using Android.App;
using Android.Runtime;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;

namespace ES.Engine.CenterConsole
{
    [Application]
    public class MainApplication : MauiApplication
    {
        public MainApplication(IntPtr handle, JniHandleOwnership ownership)
            : base(handle, ownership)
        {
        }

        protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
    }
}