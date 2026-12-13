using System.Diagnostics;
using TrayMinimizer;

namespace DisableTrayMinimizer;

internal static class Program
{
    private const string ExitEventName = @"Local\TrayMinimizer_ExitSignal";

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        bool removedAutostart = AutostartHelper.Disable();
        bool stoppedProcess = StopRunningTrayMinimizer();

        string statusText = (removedAutostart, stoppedProcess) switch
        {
            (true, true) => "TrayMinimizer остановлен, скрытые окна восстановлены, автозагрузка отключена.",
            (true, false) => "Автозагрузка TrayMinimizer отключена (программа не была запущена).",
            (false, true) => "TrayMinimizer остановлен, скрытые окна восстановлены.",
            (false, false) => "TrayMinimizer уже был остановлен и не находился в автозагрузке."
        };

        MessageBox.Show(statusText, "TrayMinimizer", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static bool StopRunningTrayMinimizer()
    {
        Process[] procs = Process.GetProcessesByName("TrayMinimizer");
        if (procs.Length == 0) return false;

        try
        {
            if (EventWaitHandle.TryOpenExisting(ExitEventName, out EventWaitHandle? exitSignal))
            {
                using (exitSignal)
                {
                    exitSignal.Set();
                }
            }

            foreach (Process proc in procs)
            {
                try
                {
                    if (!proc.WaitForExit(3000))
                    {
                        proc.Kill();
                    }
                }
                catch
                {
                    // Process already exited.
                }
            }
        }
        finally
        {
            foreach (Process proc in procs)
            {
                proc.Dispose();
            }
        }

        return true;
    }
}
