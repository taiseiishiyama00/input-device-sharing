using System.Windows;
using System.Windows.Threading;

namespace InputDeviceSharing.App;

public partial class App : Application
{
    public M1SessionController SessionController { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SessionController.EmergencyStopSync();
        SessionController.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.OnExit(e);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        SessionController.EmergencyStopSync();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        SessionController.EmergencyStopSync();
    }
}
