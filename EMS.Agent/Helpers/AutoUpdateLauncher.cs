using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;

namespace EMS.Agent.Helpers;

/// <summary>
/// Launches the agent update installer outside the EMSAgent service's process
/// tree and job object so that when the installer stops and restarts EMSAgent,
/// the installer is not terminated with it. Avoids cmd.exe / .cmd scripts so
/// domain Group Policies (e.g. DisableCMD / ProgramData script restrictions)
/// cannot block auto-updates on servers or domain-joined machines.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AutoUpdateLauncher
{
    public const string UpdateTaskName = "EMSAgentAutoUpdate";

    private const uint DETACHED_PROCESS = 0x00000008;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;

    public static bool Launch(string installerPath, ILogger logger, string? customArguments = null)
    {
        try
        {
            var updateDir = Path.GetDirectoryName(installerPath)
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EMS.Agent", "updates");

            if (!Directory.Exists(updateDir))
            {
                Directory.CreateDirectory(updateDir);
            }

            var logPath = Path.Combine(updateDir, "setup.log");
            var arguments = BuildSetupArguments(customArguments, logPath);
            WriteLauncherLog(updateDir, $"Launching installer '{installerPath}' with args: {arguments}");

            if (TryLaunchViaScheduledTask(updateDir, installerPath, arguments, logger))
            {
                return true;
            }

            return TryLaunchDetachedDirect(updateDir, installerPath, arguments, logger);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to launch auto-update installer at {InstallerPath}.", installerPath);
            return false;
        }
    }

    public static string BuildSetupArguments(string? customArguments, string logPath)
    {
        var baseArgs = string.IsNullOrWhiteSpace(customArguments)
            ? "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-"
            : customArguments.Trim();

        if (!baseArgs.Contains("/LOG", StringComparison.OrdinalIgnoreCase))
        {
            return $"{baseArgs} /LOG=\"{logPath}\"";
        }

        return baseArgs;
    }

    public static string BuildScheduledTaskXml(string installerPath, string arguments)
    {
        var escapedCommand = SecurityElement.Escape(installerPath) ?? installerPath;
        var escapedArgs = SecurityElement.Escape(arguments) ?? arguments;

        return
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <Triggers />\r\n" +
            "  <Principals>\r\n" +
            "    <Principal id=\"Author\">\r\n" +
            "      <UserId>S-1-5-18</UserId>\r\n" +
            "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
            "    </Principal>\r\n" +
            "  </Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
            "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "    <Hidden>true</Hidden>\r\n" +
            "    <ExecutionTimeLimit>PT15M</ExecutionTimeLimit>\r\n" +
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\">\r\n" +
            "    <Exec>\r\n" +
            $"      <Command>{escapedCommand}</Command>\r\n" +
            $"      <Arguments>{escapedArgs}</Arguments>\r\n" +
            "    </Exec>\r\n" +
            "  </Actions>\r\n" +
            "</Task>";
    }

    private static bool TryLaunchViaScheduledTask(
        string updateDir, string installerPath, string arguments, ILogger logger)
    {
        try
        {
            var xmlPath = Path.Combine(updateDir, "update-task.xml");
            File.WriteAllText(xmlPath, BuildScheduledTaskXml(installerPath, arguments), Encoding.Unicode);

            var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            // Stop any lingering previous update task instance so /Run is never ignored.
            _ = RunShortProcess(schtasks, $"/End /TN \"{UpdateTaskName}\"");

            var (createCode, createOut) = RunShortProcess(
                schtasks, $"/Create /TN \"{UpdateTaskName}\" /XML \"{xmlPath}\" /F");

            if (createCode != 0)
            {
                WriteLauncherLog(updateDir, $"schtasks /Create failed ({createCode}): {createOut}");
                logger.LogWarning("schtasks /Create for {Task} failed ({Code}): {Output}",
                    UpdateTaskName, createCode, createOut);
                return false;
            }

            var (runCode, runOut) = RunShortProcess(schtasks, $"/Run /TN \"{UpdateTaskName}\"");
            if (runCode != 0)
            {
                WriteLauncherLog(updateDir, $"schtasks /Run failed ({runCode}): {runOut}");
                logger.LogWarning("schtasks /Run for {Task} failed ({Code}): {Output}",
                    UpdateTaskName, runCode, runOut);
                return false;
            }

            WriteLauncherLog(updateDir, $"Scheduled task '{UpdateTaskName}' started: {runOut}");
            logger.LogInformation("Scheduled auto-update task {Task} started for {InstallerPath}.",
                UpdateTaskName, installerPath);
            return true;
        }
        catch (Exception ex)
        {
            WriteLauncherLog(updateDir, $"Scheduled task exception: {ex.Message}");
            logger.LogWarning(ex, "Could not launch auto-update via Task Scheduler.");
            return false;
        }
    }

    private static bool TryLaunchDetachedDirect(
        string workingDir, string installerPath, string arguments, ILogger logger)
    {
        var cmdLine = $"\"{installerPath}\" {arguments}";
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };

        // Try breaking out of the Windows service job object first; if policy forbids
        // breakaway, retry with DETACHED_PROCESS | CREATE_NO_WINDOW.
        var flags = CREATE_BREAKAWAY_FROM_JOB | DETACHED_PROCESS | CREATE_NO_WINDOW;
        if (!CreateProcessW(
                installerPath, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                flags, IntPtr.Zero, workingDir, ref si, out var pi))
        {
            var err = Marshal.GetLastWin32Error();
            flags = DETACHED_PROCESS | CREATE_NO_WINDOW;
            if (!CreateProcessW(
                    installerPath, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                    flags, IntPtr.Zero, workingDir, ref si, out pi))
            {
                var fallbackErr = Marshal.GetLastWin32Error();
                WriteLauncherLog(workingDir, $"CreateProcessW failed (breakaway={err}, fallback={fallbackErr}).");
                logger.LogError(new Win32Exception(fallbackErr),
                    "Direct detached CreateProcess failed for {InstallerPath} (breakaway error {BreakawayError}).",
                    installerPath, err);
                return false;
            }
        }

        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        WriteLauncherLog(workingDir, $"Detached CreateProcessW started pid={pi.dwProcessId}.");
        logger.LogInformation("Detached direct auto-update installer started for {InstallerPath}.", installerPath);
        return true;
    }

    private static void WriteLauncherLog(string updateDir, string message)
    {
        try
        {
            var path = Path.Combine(updateDir, "launcher.log");
            File.AppendAllText(path, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z] {message}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort diagnostics only.
        }
    }

    private static (int ExitCode, string Output) RunShortProcess(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (proc is null)
        {
            return (-1, string.Empty);
        }

        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        var combined = string.Join(" ", new[] { stdout.Trim(), stderr.Trim() }.Where(s => s.Length > 0));
        return (proc.ExitCode, combined);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
