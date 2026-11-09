using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MultiBox.Core;

/// <summary>
/// Optional integration with Sandboxie-Plus (installed separately by the user). Sandboxie's driver
/// virtualizes file and registry writes per box — the only mechanism that separates Steam's browser
/// cache on one Windows account, because steam.exe takes that cache path from the Windows profile and
/// no environment variable or Vault folder can move it. MultiBox creates one box per session
/// (<c>MultiBox_&lt;vault id&gt;</c>), launches the app through <c>Start.exe</c> and adopts the
/// sandboxed processes into the session job so the normal session actions keep working.
///
/// The box storage stays in Sandboxie's own location (<c>C:\Sandbox\&lt;user&gt;\&lt;box&gt;</c>):
/// Sandboxie keeps a box's registry hive mounted even after its processes exit, so a box root inside
/// the Vault would leave locked files that no session cleanup could remove. Boxes are removed through
/// Sandboxie's own controls; MultiBox never deletes them.
/// </summary>
internal static class Sandboxie
{
    public const string BoxPrefix = "MultiBox_";

    private static string? _launcher;
    private static string? _ini;
    private static bool _probed;

    public static bool IsAvailable
    {
        get
        {
            Probe();
            return _launcher != null && _ini != null;
        }
    }

    private static void Probe()
    {
        if (_probed) return;
        _probed = true;
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sandboxie-Plus"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Sandboxie-Plus"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sandboxie"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Sandboxie"),
        };
        foreach (string directory in candidates)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            string start = Path.Combine(directory, "Start.exe");
            string ini = Path.Combine(directory, "SbieIni.exe");
            if (File.Exists(start) && File.Exists(ini))
            {
                _launcher = start;
                _ini = ini;
                return;
            }
        }
    }

    /// <summary>The box name used for one Vault. Names stay recognizable in Sandboxie's own UI.</summary>
    public static string BoxName(string vaultId) => BoxPrefix + vaultId;

    /// <summary>Creates (or reuses) the box definition. SbieIni works without elevation and talks to SbieSvc.</summary>
    public static bool EnsureBox(string box, out string error)
    {
        error = string.Empty;
        Probe();
        if (_ini == null) { error = "Sandboxie was not found."; return false; }
        if (!Run(_ini, $"set {box} Enabled y", out string output))
        {
            error = "Sandboxie could not create the box: " + output;
            return false;
        }
        if (!Run(_ini, $"query {box}", out output) || !output.Contains("Enabled", StringComparison.OrdinalIgnoreCase))
        {
            error = "Sandboxie did not confirm the box definition.";
            return false;
        }
        return true;
    }

    /// <summary>The Start.exe command line for one sandboxed launch, with the app's own arguments intact.</summary>
    public static string BuildArguments(string box, string targetExe, string? innerArguments) =>
        $"/box:{box} \"{targetExe}\"" + (string.IsNullOrWhiteSpace(innerArguments) ? string.Empty : " " + innerArguments);

    /// <summary>Rewrites the prepared launch to go through Sandboxie, keeping the vault environment.</summary>
    public static ProcessStartInfo Wrap(ProcessStartInfo inner, string box, string targetExe)
    {
        Probe();
        var wrapped = new ProcessStartInfo
        {
            FileName = _launcher!,
            Arguments = BuildArguments(box, targetExe, inner.Arguments),
            WorkingDirectory = inner.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = inner.CreateNoWindow,
        };
        foreach (var pair in inner.Environment) wrapped.Environment[pair.Key] = pair.Value;
        return wrapped;
    }

    /// <summary>Process ids of the executable that already exist before a launch; adoption never touches them.</summary>
    public static HashSet<int> PidsOf(string targetExe)
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(targetExe)))
        {
            try { ids.Add(process.Id); }
            finally { process.Dispose(); }
        }
        return ids;
    }

    /// <summary>Best-effort cleanup after a failed sandboxed launch: stops the copies it just created.</summary>
    public static void KillNewProcesses(string targetExe, HashSet<int> existedBefore)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(targetExe)))
        {
            try
            {
                if (existedBefore.Contains(process.Id)) continue;
                process.Kill(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            finally { process.Dispose(); }
        }
    }

    /// <summary>
    /// Adopts the sandboxed processes of this launch into the session job. The first pass takes the
    /// app itself: a new process with the same executable name that was not running before the launch
    /// and started after it. (The parent is not a reliable signal - Sandboxie launches through its own
    /// process chain - but the sandboxed process's start time and pid are both readable.) Later passes
    /// take any descendant of an adopted process, which covers web helpers and games started from the
    /// sandboxed client.
    /// </summary>
    public static int AdoptNew(JobObject job, string targetExe, HashSet<int> existedBefore, HashSet<int> adopted, DateTime launchedAt)
    {
        int added = 0;
        if (adopted.Count > 0)
        {
            var parents = ParentMap();
            foreach (int pid in parents.Keys)
            {
                if (adopted.Contains(pid)) continue;
                if (!IsDescendant(pid, adopted, parents)) continue;
                if (job.Adopt(pid)) { adopted.Add(pid); added++; }
            }
            return added;
        }
        string name = Path.GetFileNameWithoutExtension(targetExe);
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                int pid = process.Id;
                if (existedBefore.Contains(pid)) continue;
                DateTime startedAt;
                try { startedAt = process.StartTime; } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { continue; }
                if (startedAt < launchedAt.AddSeconds(-5)) continue;
                if (job.Adopt(pid)) { adopted.Add(pid); added++; }
            }
            finally { process.Dispose(); }
        }
        return added;
    }

    /// <summary>Waits until the sandboxed app itself is adopted; false when Sandboxie did not start it.</summary>
    public static bool WaitAdoption(JobObject job, string targetExe, HashSet<int> existedBefore, HashSet<int> adopted, DateTime launchedAt, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (AdoptNew(job, targetExe, existedBefore, adopted, launchedAt) > 0 || adopted.Count > 0) return true;
            Thread.Sleep(250);
        }
        return adopted.Count > 0;
    }

    /// <summary>Keeps adopting processes the sandboxed app spawns later, until the session ends.</summary>
    public static void WatchAdoption(JobObject job, string targetExe, HashSet<int> existedBefore, HashSet<int> adopted, DateTime launchedAt, Func<bool> keepGoing)
    {
        _ = Task.Run(async () =>
        {
            var started = Stopwatch.StartNew();
            try
            {
                while (keepGoing())
                {
                    await Task.Delay(started.Elapsed < TimeSpan.FromSeconds(20) ? 500 : 2000);
                    if (!keepGoing()) break;
                    AdoptNew(job, targetExe, existedBefore, adopted, launchedAt);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception) { }
        });
    }

    private static bool IsDescendant(int pid, HashSet<int> adopted, Dictionary<int, int> parents)
    {
        int current = pid;
        for (int hops = 0; hops < 16; hops++)
        {
            if (!parents.TryGetValue(current, out int parent) || parent == 0) return false;
            if (adopted.Contains(parent)) return true;
            current = parent;
        }
        return false;
    }

    private static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                int parent = ParentOf(process.Id);
                if (parent != 0) map[process.Id] = parent;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            finally { process.Dispose(); }
        }
        return map;
    }

    private static int ParentOf(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return 0;
        try
        {
            var info = new PROCESS_BASIC_INFORMATION();
            int status = NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
            return status == 0 ? (int)info.InheritedFromUniqueProcessId.ToUInt64() : 0;
        }
        finally { CloseHandle(handle); }
    }

    private static bool Run(string exe, string arguments, out string output)
    {
        output = string.Empty;
        try
        {
            var startInfo = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(startInfo);
            if (process == null) { output = "process did not start"; return false; }
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                try { process.Kill(true); } catch (Exception) { }
                output = "timed out";
                return false;
            }
            output = (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()).Trim();
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or System.Security.SecurityException)
        {
            output = ex.Message;
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public UIntPtr UniqueProcessId;
        public UIntPtr InheritedFromUniqueProcessId;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref PROCESS_BASIC_INFORMATION info, int length, out int returnLength);
}
