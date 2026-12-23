using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace QuickVoice;

/// <summary>
/// Manages logon auto-start via Windows Task Scheduler (with crash auto-restart) and HKCU Run fallback.
/// Uses XML creation/query so behavior is independent of Windows display language.
/// </summary>
internal static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "QuickVoice";
    private const string ScheduledTaskName = "QuickVoice";

    public static bool IsEnabled()
    {
        if (HasScheduledTask(out var taskEnabled)) return taskEnabled;
        return HasRunKey();
    }

    public static bool Toggle(out bool newState, out string? errorMessage)
    {
        errorMessage = null;
        var currentlyEnabled = IsEnabled();
        newState = currentlyEnabled;

        try
        {
            if (currentlyEnabled)
            {
                DeleteScheduledTask();
                DeleteRunKey();
                newState = false;
                AppLog.Write("Auto-start disabled and entries removed.");
                return true;
            }

            var exePath = RuntimeCompat.GetProcessPath();
            if (exePath == null || exePath.Trim().Length == 0)
            {
                errorMessage = "Cannot resolve executable path";
                return false;
            }

            if (CreateScheduledTask(exePath, out var taskError))
            {
                DeleteRunKey();
                newState = true;
                AppLog.Write($"Scheduled task auto-start created: {exePath}");
                return true;
            }

            AppLog.Write($"Scheduled task creation failed ({taskError}); falling back to HKCU Run key.");
            SetRunKey(exePath);
            newState = true;
            AppLog.Write($"Registry auto-start enabled: {exePath}");
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            AppLog.Write($"Failed to update auto-start: {ex.Message}");
            return false;
        }
    }

    private static bool CreateScheduledTask(string exePath, out string? error)
    {
        error = null;
        var workingDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        var userId = WindowsIdentity.GetCurrent().Name;
        var xml = BuildTaskXml(userId, exePath, workingDir);

        var tempXml = Path.Combine(Path.GetTempPath(), $"quickvoice-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            var rc = RunSchtasks($"/Create /TN \"{ScheduledTaskName}\" /XML \"{tempXml}\" /F", out _, out var stderr);
            if (rc == 0) return true;
            error = string.IsNullOrWhiteSpace(stderr) ? $"exit code {rc}" : stderr.Trim();
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempXml)) File.Delete(tempXml);
            }
            catch { }
        }
    }

    private static string BuildTaskXml(string userId, string exePath, string workingDir)
    {
        var escUser = SecurityElement.Escape(userId);
        var escExe = SecurityElement.Escape(exePath);
        var escDir = SecurityElement.Escape(workingDir);

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>QuickVoice push-to-talk voice input (auto-restart on failure)</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escUser}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escExe}</Command>
                  <WorkingDirectory>{escDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static void DeleteScheduledTask()
    {
        RunSchtasks($"/Delete /TN \"{ScheduledTaskName}\" /F", out _, out _);
    }

    private static bool HasScheduledTask(out bool enabled)
    {
        enabled = false;
        var rc = RunSchtasks($"/Query /TN \"{ScheduledTaskName}\" /XML", out var xml, out _);
        if (rc != 0 || string.IsNullOrWhiteSpace(xml)) return false;
        // Task XML defaults to Enabled=true unless explicitly set to false.
        enabled = !RuntimeCompat.ContainsIgnoreCase(xml, "<Enabled>false</Enabled>");
        return true;
    }

    private static bool HasRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return !string.IsNullOrWhiteSpace(key?.GetValue(RunValueName) as string);
        }
        catch
        {
            return false;
        }
    }

    private static void SetRunKey(string exePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(RunValueName, $"\"{exePath}\"");
    }

    private static void DeleteRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static int RunSchtasks(string args, out string stdout, out string stderr)
    {
        stdout = "";
        stderr = "";
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null) return -1;
            stdout = proc.StandardOutput.ReadToEnd();
            stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(4000);
            return proc.ExitCode;
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return -1;
        }
    }
}
