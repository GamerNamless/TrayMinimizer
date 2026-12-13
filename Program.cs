namespace TrayMinimizer;

internal static class Program
{
    public const string ExitEventName = @"Local\TrayMinimizer_ExitSignal";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--diag")
        {
            ApplicationConfiguration.Initialize();
            string diagPath = Path.Combine(Path.GetTempPath(), "TrayMinimizer_diag.txt");
            var settings = new SettingsStore();
            using var tracker = new WindowTracker(settings, _ => false, _ => { });
            Thread.Sleep(700);
            File.WriteAllText(diagPath, tracker.RunDiagnostics());
            return;
        }

        using var singleInstance = new Mutex(initiallyOwned: true, @"Local\TrayMinimizer_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext());
    }
}

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly SettingsStore _settings;
    private readonly TrayManager _trayManager;
    private readonly WindowTracker _windowTracker;
    private readonly EventWaitHandle _exitSignal;
    private readonly RegisteredWaitHandle _exitWaitHandle;
    private readonly SynchronizationContext _uiContext;

    public TrayApplicationContext()
    {
        _ = Task.Run(TrayManager.EnableAutostart);
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _settings = new SettingsStore();
        _trayManager = new TrayManager(_settings, ExitThread);
        _windowTracker = new WindowTracker(_settings, _trayManager.IsHidden, _trayManager.MinimizeToTray);
        _trayManager.AttachTracker(_windowTracker);

        _exitSignal = new EventWaitHandle(false, EventResetMode.ManualReset, Program.ExitEventName);
        _exitWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _exitSignal,
            (_, _) => _uiContext.Post(_ => ExitThread(), null),
            null,
            Timeout.Infinite,
            executeOnlyOnce: true);
    }

    protected override void ExitThreadCore()
    {
        _exitWaitHandle.Unregister(null);
        _exitSignal.Dispose();
        _windowTracker.Dispose();
        _trayManager.Dispose();
        base.ExitThreadCore();
    }
}
