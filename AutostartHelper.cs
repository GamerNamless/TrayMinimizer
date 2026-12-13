using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace TrayMinimizer;

internal static class AutostartHelper
{
    public const string TaskName = "TrayMinimizer";
    private const string LegacyRunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        return RunSchtasks($"/Query /TN \"{TaskName}\"") == 0;
    }

    public static bool Enable(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;

        RemoveLegacyRegistryRun();

        string userId = WindowsIdentity.GetCurrent().Name;
        string escapedExe = SecurityElement.Escape(exePath) ?? exePath;
        string escapedUser = SecurityElement.Escape(userId) ?? userId;

        string xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Principals>
    <Principal id="Author">
      <UserId>{escapedUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>"{escapedExe}"</Command>
    </Exec>
  </Actions>
</Task>
""";

        string tempXml = Path.Combine(Path.GetTempPath(), $"TrayMinimizer_Task_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, System.Text.Encoding.Unicode);
            return RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F") == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(tempXml); } catch { }
        }
    }

    public static bool Disable()
    {
        bool hadLegacy = RemoveLegacyRegistryRun();
        bool hadTask = IsEnabled();
        if (hadTask)
        {
            RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        }
        return hadTask || hadLegacy;
    }

    private static bool RemoveLegacyRegistryRun()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LegacyRunPath, writable: true);
            if (key == null) return false;
            bool existed = key.GetValue(TaskName) != null;
            if (existed)
            {
                key.DeleteValue(TaskName, throwOnMissingValue: false);
            }
            return existed;
        }
        catch
        {
            return false;
        }
    }

    private static int RunSchtasks(string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null) return -1;
            proc.WaitForExit(5000);
            return proc.HasExited ? proc.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }
}
