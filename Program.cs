using System.Runtime.InteropServices;
using Greenroom.COM;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.Widgets.Providers;
using WinRT;

namespace Greenroom;

internal static class Program
{
    // Must match <com:Class Id="..."> and <CreateInstance ClassId="..."> in Package.appxmanifest
    private static readonly Guid WidgetProviderClsid = Guid.Parse("4B3D6B4A-7C91-4E2A-9B1F-8F3C2D1E0A55");

    private const uint CLSCTX_LOCAL_SERVER = 0x4;
    private const uint REGCLS_MULTIPLEUSE = 0x1;

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rclsid,
        [MarshalAs(UnmanagedType.IUnknown)] object pUnk,
        uint dwClsContext,
        uint flags,
        out uint lpdwRegister);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint dwRegister);

    [STAThread]
    private static void Main(string[] args)
    {
        ComWrappersSupport.InitializeComWrappers();

        if (args.Any(a => string.Equals(a, "-RegisterProcessAsComServer", StringComparison.OrdinalIgnoreCase)))
        {
            RunComServer();
            return;
        }

        var mainInstance = AppInstance.FindOrRegisterForKey("GreenroomMain");
        if (!mainInstance.IsCurrent)
        {
            var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            mainInstance.RedirectActivationToAsync(activationArgs).AsTask().GetAwaiter().GetResult();
            return;
        }

        App? app = null;
        mainInstance.Activated += (_, _) => app?.BringToForeground();

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            app = new App();
        });
    }

    private static void RunComServer()
    {
        var widgetFactory = new ComClassFactory<IWidgetProvider, WidgetProvider>();

        Marshal.ThrowExceptionForHR(
            CoRegisterClassObject(WidgetProviderClsid, widgetFactory, CLSCTX_LOCAL_SERVER, REGCLS_MULTIPLEUSE, out uint widgetCookie));

        try
        {
            using var exitEvent = new ManualResetEventSlim(false);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => exitEvent.Set();
            exitEvent.Wait();
        }
        finally
        {
            CoRevokeClassObject(widgetCookie);
        }
    }
}
