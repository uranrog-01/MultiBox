using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiBox.Core;

/// <summary>
/// MultiBox's own helper Windows account, used for copies that cannot share one Windows account:
/// Steam's browser cache path and Malwarebytes' single-instance pipe name are both derived from the
/// Windows account, never from the profile folder, so a second copy on the same account either
/// collides or gets swallowed. MultiBox keeps one standard local account
/// (<see cref="AccountName"/>) with a generated password that never leaves this machine: the password
/// is DPAPI-encrypted under the current user, and every copy is started through
/// <c>CreateProcessWithLogonW</c> — the same call the manual "Different user" launch uses. The
/// account is created once, behind a single administrator approval, and reused for later copies.
/// </summary>
internal static class RunnerAccount
{
    public const string AccountName = "MultiBoxRunner";
    public const string Domain = ".";

    private static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiBox", "Runner");
    private static string BlobPath => Path.Combine(Folder, "runner.dat");
    private static string ErrorPath => Path.Combine(Folder, "runner.error");

    internal sealed record Info(string User, string Domain, string Password);

    /// <summary>
    /// Grants the helper account Modify on one Vault, so a copy running as that account can use the
    /// Vault as its profile. The grant covers that single folder and its children and needs no
    /// administrator approval: the current user owns the Vault and may change its own DACL.
    /// </summary>
    public static bool GrantVaultAccess(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return false;
            var directory = new DirectoryInfo(root);
            System.Security.AccessControl.DirectorySecurity security = directory.GetAccessControl();
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                AccountName,
                System.Security.AccessControl.FileSystemRights.Modify,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow);
            security.AddAccessRule(rule);
            directory.SetAccessControl(security);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static readonly object QueryLock = new();
    private static readonly Dictionary<string, (DateTime At, int[] Ids)> QueryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> QueryRunning = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Process ids of <paramref name="exeName"/> running as the helper account. The question is asked
    /// from a short WMI query started as that account (a non-elevated process cannot inspect another
    /// user's handles), which takes seconds and must never block the caller: this returns the last
    /// answer immediately and refreshes it in the background, with hard timeouts on the helper process.
    /// An answer that is too old to be trusted is reported as empty rather than as "still running":
    /// a stale positive would block a legitimate launch, which is worse than one extra query.
    /// </summary>
    public static int[] ProcessIds(string? exeName)
    {
        string key = exeName ?? "*";
        lock (QueryLock)
        {
            if (!QueryCache.TryGetValue(key, out var cached)) cached = (DateTime.MinValue, []);
            bool fresh = DateTime.UtcNow - cached.At < QueryMaxAge;
            if (!fresh && QueryRunning.Add(key))
            {
                _ = Task.Run(() =>
                {
                    int[] ids = [];
                    try { ids = QueryProcessIds(exeName) ?? []; }
                    catch (Exception) { ids = []; }
                    finally
                    {
                        lock (QueryLock)
                        {
                            QueryCache[key] = (DateTime.UtcNow, ids);
                            QueryRunning.Remove(key);
                        }
                    }
                });
            }
            return fresh ? cached.Ids : [];
        }
    }

    private static readonly TimeSpan QueryMaxAge = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits briefly for a first answer; used once before a launch so the "already open" check is
    /// accurate. Bounded to a couple of seconds and never touches the slow path itself.
    /// </summary>
    public static int[] ProcessIdsBlocking(string? exeName, int timeoutMs = 2500)
    {
        string key = exeName ?? "*";
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            bool answered;
            int[] ids;
            lock (QueryLock)
            {
                answered = QueryCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < QueryMaxAge;
                ids = answered ? QueryCache[key].Ids : [];
            }
            if (answered) return ids;
            if (deadline.ElapsedMilliseconds >= timeoutMs) return ids;
            ProcessIds(exeName); // starts the background refresh when none is running
            Thread.Sleep(50);
        }
    }

    private static int[]? QueryProcessIds(string? exeName)
    {
        if (!TryLoad(out Info? info) || info == null || string.IsNullOrEmpty(exeName)) return null;
        try
        {
            // Windows offers no direct way for a non-elevated process to read another account's process
            // list (tasklist hangs on user filters). PowerShell from System32 is readable by every
            // account, so one short WMI query is run AS the helper account and only its own processes
            // are printed.
            string script =
                "Get-CimInstance Win32_Process -Filter \"Name='" + exeName + "'\" | ForEach-Object { " +
                "$o = Invoke-CimMethod -InputObject $_ -MethodName GetOwner -ErrorAction SilentlyContinue; " +
                "if ($o.User -eq '" + info.User + "') { Write-Output ($_.Name + '|' + $_.ProcessId) } }";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var startInfo = new ProcessStartInfo
            {
                FileName = powershell,
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
                UseShellExecute = false,
                UserName = info.User,
                Domain = info.Domain,
                Password = ToSecure(info.Password),
                LoadUserProfile = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(startInfo);
            if (process == null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                try { process.Kill(true); } catch (Exception) { }
                return null;
            }
            string text;
            try { text = output.Wait(1000) ? output.Result : string.Empty; }
            catch (AggregateException) { return null; }
            var ids = new List<int>();
            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Trim().Split('|');
                if (parts.Length < 2) continue;
                if (!parts[0].Trim().Equals(exeName, StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(parts[1].Trim(), out int value)) ids.Add(value);
            }
            return [.. ids];
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Closes the helper account's copies of an app by asking from inside that account: a self-protected
    /// app such as Malwarebytes refuses termination even for its own user, but honours a window close,
    /// and cross-account window messages are blocked, so the request has to come from the helper account.
    /// </summary>
    public static bool CloseHelperCopies(string? exeName, int timeoutMs = 10000)
    {
        if (string.IsNullOrEmpty(exeName)) return true;
        if (!TryLoad(out Info? info) || info == null) return false;
        try
        {
            string exe = Path.Combine(AppContext.BaseDirectory, "MultiBox.exe");
            if (!File.Exists(exe) || !IsAccessibleByHelper(exe)) return false;
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--close-helper-copies \"{exeName}\" {timeoutMs}",
                UseShellExecute = false,
                UserName = info.User,
                Domain = info.Domain,
                Password = ToSecure(info.Password),
                LoadUserProfile = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process == null) return false;
            if (!process.WaitForExit(timeoutMs + 8000))
            {
                try { process.Kill(true); } catch (Exception) { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Runs as the helper account: asks its own copies to close and waits for them to exit.</summary>
    public static int CloseOwnCopies(string exeName, int timeoutMs)
    {
        try
        {
            string stem = Path.GetFileNameWithoutExtension(exeName);
            var processes = Process.GetProcessesByName(stem);
            if (processes.Length == 0) return 0;
            var ids = processes.Select(p => p.Id).ToArray();
            foreach (var p in processes) p.Dispose();
            SessionWindows.RequestClose(ids);
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(150);
                var remaining = Process.GetProcessesByName(stem);
                bool anyAlive = false;
                foreach (var p in remaining)
                {
                    try { if (!p.HasExited) anyAlive = true; }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { anyAlive = true; }
                    finally { p.Dispose(); }
                }
                if (!anyAlive) return 0;
            }
            return 3; // still running: a protected copy refused even the close request
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.SecurityException)
        {
            return 2;
        }
    }

    /// <summary>
    /// True when the helper account can execute a program file. The helper's own profile and the user's
    /// profile folders are ACL-private, so only well-known machine locations qualify.
    /// </summary>
    public static bool IsAccessibleByHelper(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string[] roots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ];
            return roots.Any(root => !string.IsNullOrEmpty(root) &&
                full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when a copy of <paramref name="exeName"/> really is running under the helper account right
    /// now. A cached positive is only a hint: a launch is refused on this answer, so it is verified
    /// against the live process table first - a stale entry must never block a legitimate launch.
    /// </summary>
    public static bool IsRunningUnderHelper(string exeName)
    {
        if (string.IsNullOrEmpty(exeName)) return false;
        int[] cached = ProcessIds(exeName);
        if (cached.Length == 0) return false;
        var live = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeName))
            .Select(p => { int id = p.Id; p.Dispose(); return id; })
            .ToHashSet();
        return cached.Any(live.Contains);
    }

    private static System.Security.SecureString ToSecure(string text)
    {
        var secure = new System.Security.SecureString();
        foreach (char c in text) secure.AppendChar(c);
        secure.MakeReadOnly();
        return secure;
    }

    /// <summary>Reads the stored credentials, or returns false when the account was never prepared.</summary>
    public static bool TryLoad(out Info? info)
    {
        info = null;
        try
        {
            if (!File.Exists(BlobPath)) return false;
            var blob = JsonSerializer.Deserialize<Blob>(File.ReadAllText(BlobPath));
            if (blob == null || string.IsNullOrWhiteSpace(blob.User) || string.IsNullOrWhiteSpace(blob.Password)) return false;
            string? password = Unprotect(Convert.FromBase64String(blob.Password));
            if (password == null) return false;
            info = new Info(blob.User, string.IsNullOrWhiteSpace(blob.Domain) ? Domain : blob.Domain, password);
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or FormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the stored helper account, creating it first when needed. Creation runs behind one
    /// administrator approval; a cancelled prompt is reported as a plain explanation.
    /// </summary>
    public static bool Ensure(out Info? info, out string error)
    {
        error = string.Empty;
        if (TryLoad(out info)) return true;
        if (!Provision(out error)) return false;
        if (TryLoad(out info)) return true;
        error = "The helper account was created but its credentials could not be read back.";
        return false;
    }

    private static bool Provision(out string error)
    {
        error = string.Empty;
        try
        {
            Directory.CreateDirectory(Folder);
            if (File.Exists(ErrorPath)) File.Delete(ErrorPath);
            // Always the main executable beside this one: an elevated Uninstall.exe hard link or a
            // test host must not be asked to interpret the provisioning switch.
            string exe = Path.Combine(AppContext.BaseDirectory, "MultiBox.exe");
            if (!File.Exists(exe)) exe = Environment.ProcessPath ?? string.Empty;
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--provision-runner \"{BlobPath}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(startInfo);
            if (process == null) { error = "The administrator helper did not start."; return false; }
            if (!process.WaitForExit(120000))
            {
                try { process.Kill(true); } catch (Exception) { }
                error = "Creating the helper account timed out.";
                return false;
            }
            if (process.ExitCode == 0) return true;
            error = File.Exists(ErrorPath) ? File.ReadAllText(ErrorPath).Trim() : $"The administrator helper exited with code {process.ExitCode}.";
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "Administrator approval is needed once to create MultiBox's helper Windows account.";
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Runs in the elevated instance: creates or updates the account and stores its credentials.</summary>
    public static int ProvisionElevated(string blobPath)
    {
        try
        {
            string password = "Mb9!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
                .Replace('+', 'A').Replace('/', 'B').TrimEnd('=');

            var account = new UserInfo1
            {
                Name = AccountName,
                Password = password,
                Privilege = UserPrivUser,
                Comment = "MultiBox helper account for a second copy of an app",
                Flags = ScriptFlags,
            };
            int status = NetUserAdd(null, 1, ref account, out _);
            if (status == NerrUserExists)
            {
                // Keep the existing account (and its profile) but make sure the known password and the
                // no-expiry/standard-user settings apply.
                var passwordInfo = new UserInfo1003 { Password = password };
                if (NetUserSetInfo(null, AccountName, 1003, ref passwordInfo, out _) != 0)
                    return Fail(blobPath, "The helper account exists but its password could not be reset.");
                var flagsInfo = new UserInfo1008 { Flags = ScriptFlags };
                if (NetUserSetInfo(null, AccountName, 1008, ref flagsInfo, out _) != 0)
                    return Fail(blobPath, "The helper account exists but could not be enabled.");
            }
            else if (status != 0)
            {
                return Fail(blobPath, $"The helper account could not be created (error {status}).");
            }

            AddToUsersGroup();
            byte[]? encrypted = Protect(password);
            if (encrypted == null) return Fail(blobPath, "The helper password could not be encrypted for storage.");

            string json = JsonSerializer.Serialize(new Blob
            {
                User = AccountName,
                Domain = Domain,
                Password = Convert.ToBase64String(encrypted),
            });
            Directory.CreateDirectory(Path.GetDirectoryName(blobPath) ?? ".");
            string temporary = blobPath + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, blobPath, true);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return Fail(blobPath, ex.Message);
        }
    }

    /// <summary>Runs in an elevated instance: removes the helper account and its profile.</summary>
    public static int RemoveElevated()
    {
        int status = NetUserDel(null, AccountName);
        if (status != 0 && status != NerrUserNotFound) return 2;
        try
        {
            string usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users";
            string profile = Path.Combine(usersRoot, AccountName);
            if (Directory.Exists(profile))
            {
                foreach (string file in Directory.EnumerateFiles(profile, "*", SearchOption.AllDirectories))
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch (Exception) { }
                Directory.Delete(profile, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            Directory.Delete(Folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return 0;
    }

    private static void AddToUsersGroup()
    {
        try
        {
            if (!ConvertStringSidToSid("S-1-5-32-545", out IntPtr sid)) return;
            try
            {
                var name = new StringBuilder(256);
                int size = name.Capacity;
                var domain = new StringBuilder(256);
                int domainSize = domain.Capacity;
                if (!LookupAccountSid(null, sid, name, ref size, domain, ref domainSize, out _)) return;
                string group = domain.Length > 0 && domain.ToString() != Environment.MachineName
                    ? domain + "\\" + name
                    : name.ToString();
                var member = new LocalGroupMember { DomainAndName = AccountName };
                int status = NetLocalGroupAddMembers(null, group, 3, ref member, 1);
                _ = status; // 0 or ERROR_MEMBER_IN_ALIAS (1378) both mean membership is there.
            }
            finally { LocalFree(sid); }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    private static int Fail(string blobPath, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(blobPath) ?? ".");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(blobPath) ?? ".", "runner.error"), message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return 2;
    }

    private sealed class Blob
    {
        public string User { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
    }

    // ---- DPAPI (CryptProtectData) ----

    private static byte[]? Protect(string text)
    {
        byte[] data = Encoding.Unicode.GetBytes(text);
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            var input = new DataBlob { Size = data.Length, Data = buffer };
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output)) return null;
            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string? Unprotect(byte[] encrypted)
    {
        IntPtr buffer = Marshal.AllocHGlobal(encrypted.Length);
        try
        {
            Marshal.Copy(encrypted, 0, buffer, encrypted.Length);
            var input = new DataBlob { Size = encrypted.Length, Data = buffer };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output)) return null;
            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return Encoding.Unicode.GetString(result);
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // ---- Win32 / NetAPI ----

    private const int UserPrivUser = 1;
    private const uint UfScript = 0x0001;
    private const uint UfDontExpirePassword = 0x10000;
    private const uint ScriptFlags = UfScript | UfDontExpirePassword;
    private const int NerrUserExists = 2224;
    private const int NerrUserNotFound = 2221;
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        public string? Name;
        public string? Password;
        public uint PasswordAge;
        public uint Privilege;
        public string? HomeDirectory;
        public string? Comment;
        public uint Flags;
        public string? ScriptPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1003
    {
        public string? Password;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1008
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LocalGroupMember
    {
        public string DomainAndName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? server, int level, ref UserInfo1 info, out int parameterError);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string name, int level, ref UserInfo1003 info, out int parameterError);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string name, int level, ref UserInfo1008 info, out int parameterError);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserDel(string? server, string name);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref LocalGroupMember member, int count);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool LookupAccountSid(string? system, IntPtr sid, StringBuilder name, ref int nameSize, StringBuilder domain, ref int domainSize, out int use);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
