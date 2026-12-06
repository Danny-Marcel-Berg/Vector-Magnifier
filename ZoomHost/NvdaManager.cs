using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace ZoomHost;

public readonly record struct NvdaLocation(
    string ExecutablePath,
    string DirectoryPath,
    bool IsPortable,
    string? PortableConfigDir);

/// <summary>
/// Manages starting, stopping, and monitoring NVDA with portable USB-stick priority
/// (.\NVDA\nvda.exe + .\NVDA\userConfig) and automatic fallback to an installed NVDA copy.
/// </summary>
public sealed class NvdaManager
{
    private readonly object _opLock = new();
    private bool _startedByZoomHost;

    public string LastErrorMessage { get; private set; } = string.Empty;

    public NvdaLocation? ResolveLocation()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] portableCandidates =
        [
            Path.Combine(baseDir, "NVDA"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "NVDA"))
        ];

        foreach (string dir in portableCandidates)
        {
            if (TryCreatePortableLocation(dir) is NvdaLocation portable)
            {
                return portable;
            }
        }

        string[] installedCandidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVDA", "nvda.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "NVDA", "nvda.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVDA", "nvda.exe")
        ];

        foreach (string exePath in installedCandidates)
        {
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                return new NvdaLocation(
                    ExecutablePath: exePath,
                    DirectoryPath: Path.GetDirectoryName(exePath)!,
                    IsPortable: false,
                    PortableConfigDir: null);
            }
        }

        return null;
    }

    private static NvdaLocation? TryCreatePortableLocation(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return null;
        }

        string nvdaExe = Path.Combine(dir, "nvda.exe");
        string nvdaNoUiAccessExe = Path.Combine(dir, "nvda_noUIAccess.exe");
        string nvdaUiAccessExe = Path.Combine(dir, "nvda_uiAccess.exe");

        bool hasNvda = File.Exists(nvdaExe);
        bool hasNoUi = File.Exists(nvdaNoUiAccessExe);

        string? selectedExe = null;
        if (hasNvda)
        {
            bool isUiAccessClone = File.Exists(nvdaUiAccessExe) &&
                                   new FileInfo(nvdaExe).Length == new FileInfo(nvdaUiAccessExe).Length;
            selectedExe = (isUiAccessClone && hasNoUi) ? nvdaNoUiAccessExe : nvdaExe;
        }
        else if (hasNoUi)
        {
            selectedExe = nvdaNoUiAccessExe;
        }

        if (selectedExe is null)
        {
            return null;
        }

        return new NvdaLocation(
            ExecutablePath: selectedExe,
            DirectoryPath: dir,
            IsPortable: true,
            PortableConfigDir: Path.Combine(dir, "userConfig"));
    }

    public bool IsRunning()
    {
        foreach (string procName in new[] { "nvda", "nvda_noUIAccess" })
        {
            Process[] procs = [];
            try
            {
                procs = Process.GetProcessesByName(procName);
                if (procs.Length > 0)
                {
                    return true;
                }
            }
            catch
            {
                // Ignore transient process enumeration errors
            }
            finally
            {
                foreach (Process p in procs)
                {
                    p.Dispose();
                }
            }
        }

        return false;
    }

    public bool Start(out string statusMessage)
    {
        lock (_opLock)
        {
            LastErrorMessage = string.Empty;

            if (IsRunning())
            {
                statusMessage = GetStatusText(isRunning: true, isBusy: false);
                return true;
            }

            NvdaLocation? locOpt = ResolveLocation();
            if (locOpt is not NvdaLocation loc)
            {
                LastErrorMessage = "NVDA nicht gefunden (Ordner 'NVDA' neben ZoomHost.exe fehlt)";
                statusMessage = LastErrorMessage;
                return false;
            }

            string args = "-m";
            if (loc.IsPortable && !string.IsNullOrWhiteSpace(loc.PortableConfigDir))
            {
                try
                {
                    Directory.CreateDirectory(loc.PortableConfigDir);
                }
                catch
                {
                    // Best effort
                }
                args = $"-m -c \"{loc.PortableConfigDir}\"";
            }

            if (TryStartProcess(loc.ExecutablePath, args, loc.DirectoryPath))
            {
                _startedByZoomHost = true;
                WaitForRunningState(expectedRunning: true, timeoutMs: 2500);
                statusMessage = GetStatusText(isRunning: IsRunning(), isBusy: false);
                return true;
            }

            // Fallback to nvda_noUIAccess.exe if launching nvda.exe failed (e.g. UIAccess error on removable media)
            string fallbackExe = Path.Combine(loc.DirectoryPath, "nvda_noUIAccess.exe");
            if (!string.Equals(loc.ExecutablePath, fallbackExe, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(fallbackExe) &&
                TryStartProcess(fallbackExe, args, loc.DirectoryPath))
            {
                _startedByZoomHost = true;
                WaitForRunningState(expectedRunning: true, timeoutMs: 2500);
                statusMessage = GetStatusText(isRunning: IsRunning(), isBusy: false);
                return true;
            }

            if (string.IsNullOrEmpty(LastErrorMessage))
            {
                LastErrorMessage = "NVDA konnte nicht gestartet werden.";
            }
            statusMessage = LastErrorMessage;
            return false;
        }
    }

    private bool TryStartProcess(string exePath, string arguments, string workingDir)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                UseShellExecute = false
            };
            using Process? started = Process.Start(psi);
            return started is not null;
        }
        catch (Win32Exception ex)
        {
            LastErrorMessage = $"Startfehler: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            LastErrorMessage = $"Startfehler: {ex.Message}";
            return false;
        }
    }

    public bool Stop(bool waitForExit = true)
    {
        lock (_opLock)
        {
            LastErrorMessage = string.Empty;

            if (!IsRunning())
            {
                _startedByZoomHost = false;
                return true;
            }

            NvdaLocation? locOpt = ResolveLocation();
            if (locOpt is NvdaLocation loc)
            {
                try
                {
                    ProcessStartInfo psi = new()
                    {
                        FileName = loc.ExecutablePath,
                        Arguments = "-q",
                        WorkingDirectory = loc.DirectoryPath,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using Process? quitProc = Process.Start(psi);
                    if (waitForExit)
                    {
                        quitProc?.WaitForExit(2500);
                    }
                }
                catch
                {
                    // Fall through to polling / portable fallback
                }
            }

            if (waitForExit)
            {
                WaitForRunningState(expectedRunning: false, timeoutMs: 2500);
            }

            if (IsRunning() && locOpt is { IsPortable: true } portableLoc)
            {
                TerminatePortableProcessesInDir(portableLoc.DirectoryPath);
                if (waitForExit)
                {
                    WaitForRunningState(expectedRunning: false, timeoutMs: 1000);
                }
            }

            bool stopped = !IsRunning();
            if (stopped)
            {
                _startedByZoomHost = false;
            }
            else
            {
                LastErrorMessage = "NVDA konnte nicht beendet werden.";
            }
            return stopped;
        }
    }

    private static void WaitForRunningState(bool expectedRunning, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            bool running = false;
            foreach (string procName in new[] { "nvda", "nvda_noUIAccess" })
            {
                Process[] procs = [];
                try
                {
                    procs = Process.GetProcessesByName(procName);
                    if (procs.Length > 0)
                    {
                        running = true;
                        break;
                    }
                }
                catch
                {
                }
                finally
                {
                    foreach (Process p in procs) p.Dispose();
                }
            }

            if (running == expectedRunning)
            {
                return;
            }

            Thread.Sleep(100);
        }
    }

    private static void TerminatePortableProcessesInDir(string portableDir)
    {
        string normalizedDir = Path.GetFullPath(portableDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (string procName in new[] { "nvda", "nvda_noUIAccess" })
        {
            Process[] procs = [];
            try
            {
                procs = Process.GetProcessesByName(procName);
                foreach (Process p in procs)
                {
                    try
                    {
                        string? exePath = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exePath) &&
                            Path.GetFullPath(exePath).StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
                        {
                            p.CloseMainWindow();
                            if (!p.WaitForExit(500))
                            {
                                p.Kill(entireProcessTree: true);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore protected/exiting process
                    }
                }
            }
            catch
            {
            }
            finally
            {
                foreach (Process p in procs) p.Dispose();
            }
        }
    }

    public Task<bool> SetEnabledAsync(bool enable)
    {
        return Task.Run(() => enable ? Start(out _) : Stop(waitForExit: true));
    }

    public void ShutdownOnHostExit(bool closeOnExit)
    {
        if (closeOnExit && (_startedByZoomHost || IsRunning()))
        {
            Stop(waitForExit: true);
        }
    }

    public string GetStatusText(bool isRunning, bool isBusy)
    {
        if (isBusy)
        {
            return "Status: NVDA wird umgeschaltet...";
        }

        if (!string.IsNullOrEmpty(LastErrorMessage) && !isRunning)
        {
            return $"Status: {LastErrorMessage}";
        }

        NvdaLocation? loc = ResolveLocation();
        if (loc is NvdaLocation found)
        {
            if (isRunning)
            {
                return found.IsPortable
                    ? "Status: Aktiv (Portabel – USB-bereit)"
                    : "Status: Aktiv (Installiertes NVDA)";
            }

            return found.IsPortable
                ? "Status: Aus (Portabel bereit)"
                : "Status: Aus (Installiert gefunden)";
        }

        return isRunning
            ? "Status: Aktiv (Extern gestartet)"
            : "Status: NVDA nicht gefunden";
    }
}
