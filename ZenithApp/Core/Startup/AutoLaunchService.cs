using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using ZenithApp.Core.Lifecycle;
using ZenithApp.Core.Logging;

namespace ZenithApp.Core.Startup;

public interface IAutoLaunchService
{
    bool IsAutoLaunchEnabled();
    bool SetAutoLaunch(bool enable);
    event Action<bool>? AutoLaunchChanged;
    void NotifyAutoLaunchChanged(bool enable);
}

public interface IScheduledTaskGateway
{
    string? QueryTaskXml(string taskName);
    bool CreateElevatedLogonTask(string taskName, string exePath, string arguments, bool isCurrentlyElevated);
    bool DeleteTask(string taskName, bool isCurrentlyElevated);
}

public sealed class SchtasksGateway : IScheduledTaskGateway
{
    private readonly IAppLogger _logger;

    public SchtasksGateway(IAppLogger logger)
    {
        _logger = logger;
    }

    public string? QueryTaskXml(string taskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{taskName}\" /XML",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            return output;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to query scheduled task '{taskName}': {ex.Message}");
            return null;
        }
    }

    public bool CreateElevatedLogonTask(string taskName, string exePath, string arguments, bool isCurrentlyElevated)
    {
        string? tempXmlPath = null;
        try
        {
            var userId = GetCurrentUserId();
            var xmlContent = BuildTaskXml(userId, exePath, arguments);
            tempXmlPath = Path.Combine(Path.GetTempPath(), $"zenith_autolaunch_{Guid.NewGuid():N}.xml");
            File.WriteAllText(tempXmlPath, xmlContent, Encoding.Unicode);

            var args = $"/Create /TN \"{taskName}\" /XML \"{tempXmlPath}\" /F";
            return RunSchtasksModify(args, isCurrentlyElevated, $"create scheduled task '{taskName}'");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to create elevated scheduled task '{taskName}'.", ex);
            return false;
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempXmlPath))
            {
                try { File.Delete(tempXmlPath); } catch { }
            }
        }
    }

    public bool DeleteTask(string taskName, bool isCurrentlyElevated)
    {
        if (QueryTaskXml(taskName) == null)
        {
            return true;
        }

        var args = $"/Delete /TN \"{taskName}\" /F";
        return RunSchtasksModify(args, isCurrentlyElevated, $"delete scheduled task '{taskName}'");
    }

    private bool RunSchtasksModify(string arguments, bool isCurrentlyElevated, string actionDescription)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = !isCurrentlyElevated,
                CreateNoWindow = isCurrentlyElevated,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            if (!isCurrentlyElevated)
            {
                psi.Verb = "runas";
            }
            else
            {
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                _logger.LogWarning($"Failed to start schtasks.exe to {actionDescription}.");
                return false;
            }

            proc.WaitForExit(15000);
            if (proc.ExitCode != 0)
            {
                var err = isCurrentlyElevated ? proc.StandardError.ReadToEnd() : string.Empty;
                _logger.LogWarning($"schtasks.exe failed to {actionDescription} (exit code {proc.ExitCode}): {err}".Trim());
                return false;
            }

            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            _logger.LogInfo($"User cancelled UAC prompt while trying to {actionDescription}.");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error running schtasks.exe to {actionDescription}.", ex);
            return false;
        }
    }

    internal static string BuildTaskXml(string userId, string exePath, string arguments)
    {
        var escapedUser = SecurityElement.Escape(userId);
        var escapedExe = SecurityElement.Escape(exePath);
        var escapedArgs = SecurityElement.Escape(arguments);

        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Zenith Utility elevated logon autostart</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{escapedUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedExe}</Command>
      <Arguments>{escapedArgs}</Arguments>
    </Exec>
  </Actions>
</Task>";
    }

    private static string GetCurrentUserId()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!string.IsNullOrWhiteSpace(identity.Name))
            {
                return identity.Name;
            }
        }
        catch
        {
            // Fallback below
        }

        return string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";
    }
}

public sealed class AutoLaunchService : IAutoLaunchService
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private static readonly string[] PossibleValueNames = { "ZenithApp", "ZenithUtility" };
    private const string PrimaryRegistryValueName = "ZenithApp";
    private const string PrimaryTaskName = "ZenithApp";
    private const string LegacyTaskName = "ZenithUtility";

    private readonly IAppLogger _logger;
    private readonly IElevationService? _elevationService;
    private readonly IScheduledTaskGateway _taskGateway;

    public event Action<bool>? AutoLaunchChanged;

    public AutoLaunchService(
        IAppLogger logger,
        IElevationService? elevationService = null,
        IScheduledTaskGateway? taskGateway = null)
    {
        _logger = logger;
        _elevationService = elevationService;
        _taskGateway = taskGateway ?? new SchtasksGateway(logger);
    }

    public void NotifyAutoLaunchChanged(bool enable)
    {
        AutoLaunchChanged?.Invoke(enable);
    }

    public bool IsAutoLaunchEnabled()
    {
        return IsScheduledTaskEnabled() || IsRunRegistryEnabled();
    }

    public bool HasActiveScheduledTask() => IsScheduledTaskEnabled();

    public bool SetAutoLaunch(bool enable)
    {
        var isCurrentlyElevated = _elevationService?.IsRunningAsAdministrator() ?? false;
        var alwaysRunAsAdmin = _elevationService?.IsAlwaysRunAsAdminEnabled() ?? false;

        if (enable)
        {
            var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath))
            {
                _logger.LogWarning("Current process executable path is null.");
                return false;
            }

            if (alwaysRunAsAdmin)
            {
                if (!_taskGateway.CreateElevatedLogonTask(PrimaryTaskName, exePath, "--minimized", isCurrentlyElevated))
                {
                    return false;
                }

                // Remove HKCU\Run entry so Windows doesn't attempt a blocked non-elevated launch
                RemoveRunRegistryEntries(markDisabledInApproved: false);
                _taskGateway.DeleteTask(LegacyTaskName, isCurrentlyElevated);
                _logger.LogInfo($"Elevated auto-launch registered via Task Scheduler: \"{exePath}\" --minimized");
            }
            else
            {
                if (!SetRunRegistryAutoLaunch(exePath))
                {
                    return false;
                }

                // Clean up any elevated Task Scheduler entries when running in standard mode
                _taskGateway.DeleteTask(PrimaryTaskName, isCurrentlyElevated);
                _taskGateway.DeleteTask(LegacyTaskName, isCurrentlyElevated);
            }

            NotifyAutoLaunchChanged(true);
            return true;
        }
        else
        {
            var registryOk = RemoveRunRegistryEntries(markDisabledInApproved: true);
            var taskOk = _taskGateway.DeleteTask(PrimaryTaskName, isCurrentlyElevated)
                      && _taskGateway.DeleteTask(LegacyTaskName, isCurrentlyElevated);

            if (!registryOk && !taskOk)
            {
                return false;
            }

            _logger.LogInfo("Auto-launch removed from registry and Task Scheduler.");
            NotifyAutoLaunchChanged(false);
            return true;
        }
    }

    private bool IsScheduledTaskEnabled()
    {
        foreach (var taskName in new[] { PrimaryTaskName, LegacyTaskName })
        {
            var xml = _taskGateway.QueryTaskXml(taskName);
            if (string.IsNullOrWhiteSpace(xml))
            {
                continue;
            }

            if (IsTaskXmlEnabledAndValid(xml))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsTaskXmlEnabledAndValid(string xml, Func<string, bool>? fileExists = null)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            var enabledEl = doc.Descendants(ns + "Settings").Elements(ns + "Enabled").FirstOrDefault();
            if (enabledEl != null && string.Equals(enabledEl.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var commandEl = doc.Descendants(ns + "Exec").Elements(ns + "Command").FirstOrDefault();
            if (commandEl == null || string.IsNullOrWhiteSpace(commandEl.Value))
            {
                return false;
            }

            var exePath = ExtractExePath(commandEl.Value);
            var existsCheck = fileExists ?? File.Exists;
            return !string.IsNullOrEmpty(exePath) && existsCheck(exePath);
        }
        catch
        {
            return false;
        }
    }

    private bool IsRunRegistryEnabled()
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            if (runKey == null) return false;

            string? activeValueName = null;
            string? command = null;

            foreach (var name in PossibleValueNames)
            {
                var val = runKey.GetValue(name) as string;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    activeValueName = name;
                    command = val;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(command) || activeValueName == null)
            {
                return false;
            }

            var exePath = ExtractExePath(command);
            if (!string.IsNullOrEmpty(exePath) && !File.Exists(exePath))
            {
                _logger.LogWarning($"Auto-launch command points to non-existent executable: {exePath}");
                return false;
            }

            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunSubKey, writable: false);
            if (approvedKey != null)
            {
                var approvedData = approvedKey.GetValue(activeValueName) as byte[];
                if (approvedData != null && approvedData.Length > 0)
                {
                    return (approvedData[0] % 2 == 0);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to check auto-launch status in HKCU Run registry.", ex);
            return false;
        }
    }

    private bool SetRunRegistryAutoLaunch(string exePath)
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true);
            if (runKey == null)
            {
                _logger.LogWarning("Unable to open HKCU Run registry key with write access.");
                return false;
            }

            using var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRunSubKey, writable: true);

            var command = $"\"{exePath}\" --minimized";
            runKey.SetValue(PrimaryRegistryValueName, command);

            if (runKey.GetValue("ZenithUtility") != null)
            {
                runKey.DeleteValue("ZenithUtility", throwOnMissingValue: false);
            }

            if (approvedKey != null)
            {
                var existing = approvedKey.GetValue(PrimaryRegistryValueName) as byte[];
                byte[] buffer = (existing != null && existing.Length >= 12) ? (byte[])existing.Clone() : new byte[12];
                buffer[0] = 0x02; // enabled
                var fileTime = DateTime.UtcNow.ToFileTime();
                var timeBytes = BitConverter.GetBytes(fileTime);
                Array.Copy(timeBytes, 0, buffer, 4, Math.Min(timeBytes.Length, 8));

                approvedKey.SetValue(PrimaryRegistryValueName, buffer, RegistryValueKind.Binary);
                approvedKey.DeleteValue("ZenithUtility", throwOnMissingValue: false);
            }

            _logger.LogInfo($"Auto-launch registered and approved: {command}");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to register auto-launch in HKCU Run registry.", ex);
            return false;
        }
    }

    private bool RemoveRunRegistryEntries(bool markDisabledInApproved)
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true);
            if (runKey != null)
            {
                runKey.DeleteValue(PrimaryRegistryValueName, throwOnMissingValue: false);
                runKey.DeleteValue("ZenithUtility", throwOnMissingValue: false);
            }

            using var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRunSubKey, writable: true);
            if (approvedKey != null)
            {
                if (markDisabledInApproved)
                {
                    var existing = approvedKey.GetValue(PrimaryRegistryValueName) as byte[];
                    if (existing != null && existing.Length >= 12)
                    {
                        byte[] buffer = (byte[])existing.Clone();
                        buffer[0] = 0x03; // disabled
                        var fileTime = DateTime.UtcNow.ToFileTime();
                        var timeBytes = BitConverter.GetBytes(fileTime);
                        Array.Copy(timeBytes, 0, buffer, 4, Math.Min(timeBytes.Length, 8));
                        approvedKey.SetValue(PrimaryRegistryValueName, buffer, RegistryValueKind.Binary);
                    }
                    else
                    {
                        approvedKey.DeleteValue(PrimaryRegistryValueName, throwOnMissingValue: false);
                    }
                }
                else
                {
                    approvedKey.DeleteValue(PrimaryRegistryValueName, throwOnMissingValue: false);
                }

                approvedKey.DeleteValue("ZenithUtility", throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to remove auto-launch from HKCU Run registry.", ex);
            return false;
        }
    }

    private static string ExtractExePath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return string.Empty;
        var trimmed = command.Trim();
        if (trimmed.StartsWith("\""))
        {
            var closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote > 0)
            {
                return trimmed.Substring(1, closingQuote - 1);
            }
        }
        var spaceIdx = trimmed.IndexOf(' ');
        return spaceIdx > 0 ? trimmed.Substring(0, spaceIdx) : trimmed;
    }
}
