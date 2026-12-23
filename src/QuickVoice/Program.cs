namespace QuickVoice;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, "QuickVoice.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            var strings = new UiStrings(AppConfig.Load().Language);
            MessageBox.Show(strings.AlreadyRunning, "QuickVoice", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        RuntimeCompat.InitializeApp();
        InstallGlobalExceptionHandlers();
        Application.Run(new VoiceAppContext());
    }

    private static void InstallGlobalExceptionHandlers()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            AppLog.Write($"[UI exception] {e.Exception.GetType().Name}: {e.Exception.Message}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Write($"[Unobserved task exception] {e.Exception.GetBaseException().Message}");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Write($"[Fatal unhandled exception] terminating={e.IsTerminating} {e.ExceptionObject}");
    }
}
