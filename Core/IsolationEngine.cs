using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MultiBox.Core
{
    public enum SessionState
    {
        Idle,
        Running,
        Preserved
    }
    public sealed record ProfileSaveOutcome(bool Saved, bool Reopened, string Error, string Warning = "");

    public class IsolationTelemetry
    {
        public string SessionId { get; set; } = string.Empty;
        public string AppName { get; set; } = string.Empty;
        public string AppPath { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public long MemoryBytes { get; set; }
        public double CpuPercent { get; set; }
        public TimeSpan Elapsed { get; set; }
        public bool IsRunning { get; set; }
        public string VaultPath { get; set; } = string.Empty;
        public bool HasSnapshot { get; set; }
    }

    public class IsolationEngine : IDisposable
    {
        public event Action<IsolationTelemetry>? TelemetryUpdated;
        public event Action<string>? SessionPaused;
        public event Action? SessionTerminated;

        private JobObject? _jobObject;
        private EphemeralVault? _vault;
        private Process? _process;
        private System.Threading.Timer? _telemetryTimer;
        private DateTime _startTime;
        private TimeSpan _lastCpuTime;
        private DateTime _lastCpuMeasurementTime;
        private readonly object _lock = new();
        private bool _isTerminating;
        private bool _helperAccountSession;

        /// <summary>True while this session's copy runs under MultiBox's helper Windows account.</summary>
        public bool RunsAsHelperAccount => _helperAccountSession;
        private string? _helperAppName;
        private DateTime _helperStartedAt;
        private ProfileActivityMonitor? _profileMonitor;
        private string? _linkedProfileId;
        public ProfileCheck ProfileCheck => _profileMonitor?.Read() ?? new("unverified", "Profile unverified", "No app profile activity has been checked yet.", "Not started", "");

        public SessionState State { get; private set; } = SessionState.Idle;
        public bool IsActive => State == SessionState.Running;
        public bool IsRunning => State == SessionState.Running;
        public bool IsPreserved => State == SessionState.Preserved;
        public Process? ActiveProcess => _process;
        public string CurrentAppPath { get; private set; } = string.Empty;
        public string CurrentAppName { get; private set; } = string.Empty;
        /// <summary>Arguments the user's shortcut carried (for example "-game cstrike"); applied on launch and reuse.</summary>
        public string? CurrentAppArguments { get; private set; }
        public string? CurrentAppWorkingDirectory { get; private set; }
        /// <summary>Different-Windows-account launch ("the second window" for pipe-brokered apps); retained across reopen.</summary>
        public string? CurrentAppRunAsUser { get; private set; }
        public string? CurrentAppRunAsDomain { get; private set; }
        public string? CurrentAppRunAsPassword { get; private set; }
        public string? CurrentVaultRootPath => _vault?.RootPath;

        public bool HasSavedSnapshot()
        {
            return !string.IsNullOrWhiteSpace(CurrentAppName) && SaveBoxManager.HasSnapshot(CurrentAppName);
        }

        public bool SaveCurrentSessionToSaveBox(out string error)
        {
            error = string.Empty;
            lock (_lock)
            {
                if (_vault == null || string.IsNullOrWhiteSpace(CurrentAppName))
                {
                    error = "No active or preserved session to save.";
                    return false;
                }

                return SaveBoxManager.SaveSnapshot(CurrentAppName, CurrentAppPath, _vault.RootPath, out error);
            }
        }

        public bool SaveNamedProfile(string name, string? replaceProfileId, out string error)
        {
            lock (_lock)
            {
                if (_vault == null) { error = "No session files are available to save."; return false; }
                bool ok = SaveBoxManager.SaveProfile(CurrentAppName, CurrentAppPath, _vault.RootPath, name, replaceProfileId, out error);
                if (ok)
                {
                    var prof = SaveBoxManager.ListSnapshots().FirstOrDefault(p => p.AppPath.Equals(CurrentAppPath, StringComparison.OrdinalIgnoreCase) && p.ProfileName.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (prof != null) _linkedProfileId = prof.ProfileId;
                }
                return ok;
            }
        }

        public ProfileSaveOutcome SaveProfileAndReopen(string name, string? replaceProfileId, Action<string>? progress = null)
        {
            lock (_lock)
            {
                if (_vault == null) return new(false, false, "No session files are available to save.");
                if (!SaveBoxManager.CanSaveProfile(CurrentAppPath, _vault.RootPath, name, replaceProfileId, out string error)) return new(false, false, error);
                bool reopen = (_jobObject?.GetProcessIds().Length ?? 0) > 0;
                void Report(string phase) { try { progress?.Invoke(phase); } catch { /* UI reporting must not interrupt the save. */ } }
                if (reopen)
                {
                    Report("closing");
                    if (!CloseForProfileSave(out error)) return new(false, false, error);
                }
                else CloseProcessOnly();
                bool saved = false, reopened = false;
                string warning = "";
                try
                {
                    Report("saving");
                    saved = SaveBoxManager.SaveProfile(CurrentAppName, CurrentAppPath, _vault.RootPath, name, replaceProfileId, out error, sourceClosed: true);
                    if (saved)
                    {
                        var prof = SaveBoxManager.ListSnapshots().FirstOrDefault(p => p.AppPath.Equals(CurrentAppPath, StringComparison.OrdinalIgnoreCase) && p.ProfileName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (prof != null) _linkedProfileId = prof.ProfileId;
                    }
                }
                catch (Exception) { error = "The save could not complete. Session files and existing saved copies were kept."; }
                finally
                {
                    if (reopen)
                    {
                        Report("reopening");
                        reopened = LaunchIsolated(CurrentAppPath, out string reopenError, shortcutArguments: CurrentAppArguments, shortcutWorkingDirectory: CurrentAppWorkingDirectory, runAsUser: CurrentAppRunAsUser, runAsDomain: CurrentAppRunAsDomain, runAsPassword: CurrentAppRunAsPassword);
                        if (!reopened) warning = "The app could not reopen. Its session files were kept; use Open to retry. " + reopenError;
                    }
                }
                if (!saved)
                {
                    error = error.Replace("your app is still open", "your session files were kept", StringComparison.OrdinalIgnoreCase);
                    if (reopened) error += " Your app reopened.";
                    if (warning.Length > 0) error += " " + warning;
                }
                return new(saved, reopened, saved ? "" : error, saved ? warning : "");
            }
        }

        private bool CloseForProfileSave(out string error)
        {
            error = "";
            var job = _jobObject;
            if (job == null) { State = SessionState.Preserved; return true; }
            int[] ids = job.GetProcessIds();
            bool visible = SessionWindows.HasVisibleWindow(ids);
            // Close every real window, not just the one .NET guesses is "main" (wrong for Tauri apps).
            SessionWindows.RequestClose(ids);
            var wait = Stopwatch.StartNew();
            var lastRequest = Stopwatch.StartNew();
            while (visible && job.GetProcessIds().Length > 0 && wait.Elapsed < TimeSpan.FromSeconds(12))
            {
                Thread.Sleep(100);
                if (!SessionWindows.HasVisibleWindow(job.GetProcessIds())) break;
                // Apps that are still starting can swap or add windows (Codex shows a new one after the first);
                // ask again so a window that appeared after the first request is not left open.
                // On an "unsaved work" prompt a close request acts as Cancel, so nothing is discarded.
                if (lastRequest.Elapsed >= TimeSpan.FromSeconds(2)) { SessionWindows.RequestClose(job.GetProcessIds()); lastRequest.Restart(); }
            }
            if (SessionWindows.HasVisibleWindow(job.GetProcessIds()))
            {
                error = "The app is still open, possibly waiting for unsaved work. Finish its dialog or close it, then try Save again. Session files were kept.";
                return false;
            }
            // Only background processes left in this selected session's job may be stopped.
            // No window is force-closed, and the vault and its lease stay alive.
            job.Terminate(0);
            wait.Restart();
            while (job.GetProcessIds().Length > 0 && wait.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(50);
            if (job.GetProcessIds().Length > 0) { error = "The app is still closing. Its session files were kept; try Save again."; return false; }
            CloseProcessOnly();
            return true;
        }

        public bool LaunchIsolated(string rawPath, out string errorMessage, bool restoreSavedProfile = false, string? profileId = null, string? shortcutArguments = null, string? shortcutWorkingDirectory = null, string? runAsUser = null, string? runAsDomain = null, string? runAsPassword = null)
        {
            errorMessage = string.Empty;
            lock (_lock)
            {
                bool preserveExistingVault = _vault != null && State == SessionState.Preserved;
                if (IsActive)
                {
                    errorMessage = "This session is already running.";
                    return false;
                }

                try
                {
                    string targetExe = ShortcutResolver.Resolve(rawPath, out string? resolvedArguments, out string? resolvedWorkingDirectory);
                    if (!File.Exists(targetExe))
                    {
                        errorMessage = $"Executable not found at path: {targetExe}";
                        return false;
                    }

                    // Arguments and working directory carried by the user's shortcut win; a direct exe
                    // path keeps whatever its own resolution found (normally nothing). On reopen the
                    // stored values survive: callers re-entering with a bare exe path keep their launch.
                    CurrentAppArguments = shortcutArguments ?? resolvedArguments ?? CurrentAppArguments;
                    CurrentAppWorkingDirectory = shortcutWorkingDirectory ?? resolvedWorkingDirectory ?? CurrentAppWorkingDirectory;
                    CurrentAppRunAsUser = runAsUser ?? CurrentAppRunAsUser;
                    CurrentAppRunAsDomain = runAsDomain ?? CurrentAppRunAsDomain;
                    CurrentAppRunAsPassword = runAsPassword ?? CurrentAppRunAsPassword;
                    CurrentAppPath = targetExe;
                    CurrentAppName = Path.GetFileName(targetExe);

                    // An app whose single-instance handoff cannot vary on this Windows account will swallow
                    // this launch (the copy hands its arguments to the open window and exits, or collides
                    // with the running copy's browser cache). For Steam and Malwarebytes, MultiBox starts
                    // that second copy under its own helper Windows account instead: the app's lock name
                    // then differs (another user SID), and Steam additionally gets a per-session master IPC
                    // name. A lone copy is not a second copy: it starts normally, exactly like the app's own
                    // launcher, so its regular login state is kept and the helper account is not touched.
                    string brokerNote = string.Empty;
                    bool helperCapable = AppCompatibility.CanRunAsHelper(targetExe);
                    bool otherCopyRunning = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(targetExe)).Length > 0;
                    bool blockedByOwnAccount = runAsUser == null &&
                        (AppCompatibility.PipeBrokeredSingleInstanceBlocked(targetExe, out brokerNote) ||
                         (helperCapable && otherCopyRunning && AppCompatibility.SteamSingleInstanceBlocked(targetExe, out brokerNote)));
                    bool useHelperAccount = blockedByOwnAccount && helperCapable;
                    if (blockedByOwnAccount && !useHelperAccount)
                    {
                        errorMessage = brokerNote;
                        return false;
                    }

                    // 1. Provision Ephemeral Vault if not resuming preserved session
                    if (_vault == null || State == SessionState.Idle)
                    {
                        _linkedProfileId = restoreSavedProfile ? (profileId ?? SaveBoxManager.DefaultProfile(CurrentAppName)?.ProfileId) : null;
                        _vault = new EphemeralVault();
                        if (restoreSavedProfile)
                        {
                            bool restored = profileId != null
                                ? SaveBoxManager.RestoreProfile(profileId, _vault.RootPath)
                                : SaveBoxManager.RestoreSnapshot(CurrentAppName, _vault.RootPath);

                            if (!restored)
                                throw new IOException("The saved profile could not be restored. Existing sessions were kept.");

                            string? profIdToMigrate = profileId ?? _linkedProfileId;
                            if (profIdToMigrate != null)
                            {
                                var savedProf = SaveBoxManager.GetProfile(profIdToMigrate);
                                if (savedProf != null)
                                {
                                    string profileDataDir = Path.Combine(savedProf.FolderPath, "Data");
                                    if (Directory.Exists(profileDataDir))
                                    {
                                        PathMigrationHelper.MigrateVaultPaths(_vault.RootPath, profileDataDir, _vault.RootPath);
                                    }
                                    if (!string.IsNullOrWhiteSpace(savedProf.OriginalVaultPath))
                                    {
                                        PathMigrationHelper.MigrateVaultPaths(_vault.RootPath, savedProf.OriginalVaultPath, _vault.RootPath);
                                    }
                                    PathMigrationHelper.MigrateAnyOldVaultPaths(_vault.RootPath, _vault.RootPath);
                                }
                            }
                            SaveBoxManager.SanitizeRestoredProfile(_vault.RootPath);
                        }
                    }

                    // 2. Create Job Object for atomic process-tree management
                    _jobObject ??= new JobObject(useHelperAccount);

                    // 3-5. Environment redirection, engine profile flags and per-app fixes
                    var startInfo = CreateStartInfo(targetExe, _vault, out var profile);
                    // The user's own launch arguments (for example a Counter-Strike shortcut's
                    // "-game cstrike") come first; engine arguments appended inside CreateStartInfo stay.
                    if (!string.IsNullOrWhiteSpace(CurrentAppArguments))
                        startInfo.Arguments = string.IsNullOrWhiteSpace(startInfo.Arguments)
                            ? CurrentAppArguments
                            : $"{CurrentAppArguments} {startInfo.Arguments}";
                    if (!string.IsNullOrWhiteSpace(CurrentAppWorkingDirectory) && Directory.Exists(CurrentAppWorkingDirectory))
                        startInfo.WorkingDirectory = CurrentAppWorkingDirectory;

                    // MultiBox's own helper Windows account: one standard local account, created once
                    // behind a single administrator approval and reused for later copies. It is what
                    // separates an account-bound single instance (Steam's browser cache, Malwarebytes'
                    // SID-derived pipe name) from the copy the user already runs.
                    if (useHelperAccount && CurrentAppRunAsUser == null)
                    {
                        if (!RunnerAccount.Ensure(out RunnerAccount.Info? runner, out string runnerError) || runner == null)
                        {
                            errorMessage = "A second copy needs MultiBox's helper Windows account. " + runnerError;
                            CleanupInternal(preserveExistingVault);
                            return false;
                        }
                        // One copy per app under the helper account: a second launch there would be handed
                        // to the open window and exit, so say that instead of starting a dead session. The
                        // answer is verified against the live process table, so a stale cached pid can
                        // never block a legitimate launch.
                        if (RunnerAccount.ProcessIdsBlocking(Path.GetFileName(targetExe), 4500).Length > 0 &&
                            RunnerAccount.IsRunningUnderHelper(Path.GetFileName(targetExe)))
                        {
                            errorMessage = $"A second {Path.GetFileNameWithoutExtension(targetExe)} is already open under " +
                                           "MultiBox's helper Windows account. Close that window first, then launch again.";
                            CleanupInternal(preserveExistingVault);
                            return false;
                        }
                        CurrentAppRunAsUser = runner.User;
                        CurrentAppRunAsDomain = runner.Domain;
                        CurrentAppRunAsPassword = runner.Password;

                        // The copy runs as another account, so it needs write access to its Vault: grant
                        // the helper account Modify on that one folder (no elevation needed). Its profile
                        // then stays inside the Vault, exactly like every other session — SaveBox captures
                        // it and End & wipe removes it. A helper account cannot write the vault without
                        // this, and launchers such as Malwarebytes' exit silently when their startup
                        // writes fail.
                        RunnerAccount.GrantVaultAccess(_vault.RootPath);
                        startInfo.Environment["USERPROFILE"] = _vault.UserProfile;
                        startInfo.Environment["APPDATA"] = _vault.RoamingAppData;
                        startInfo.Environment["LOCALAPPDATA"] = _vault.LocalAppData;
                        startInfo.Environment["TEMP"] = _vault.TempDir;
                        startInfo.Environment["TMP"] = _vault.TempDir;
                    }

                    // A copy that must not hand its launch to the running client gets its own master IPC
                    // name: the helper-account second copy, and any manual different-account copy. A lone
                    // copy keeps the default name, so it behaves exactly like the app's own launcher.
                    if (helperCapable && CurrentAppRunAsUser != null)
                    {
                        string? overrideArgument = AppCompatibility.MasterIpcOverrideArgument(targetExe, _vault.VaultId);
                        if (overrideArgument != null)
                            startInfo.Arguments = string.IsNullOrWhiteSpace(startInfo.Arguments)
                                ? overrideArgument
                                : $"{startInfo.Arguments} {overrideArgument}";
                    }

                    _profileMonitor?.Dispose();
                    _profileMonitor = new ProfileActivityMonitor(profile.Path, profile.Method, profile.Explicit);

                    // A copy that runs as another Windows account can create its real window in a new
                    // process (Malwarebytes' launcher does), which the job cannot contain. Track it by
                    // name and start time as well, so the session follows the app the user sees.
                    _helperAccountSession = helperCapable && CurrentAppRunAsUser != null;
                    _helperAppName = _helperAccountSession ? Path.GetFileNameWithoutExtension(targetExe) : null;
                    _helperStartedAt = DateTime.Now;

                    // Neither this copy nor a normal copy of the app may capture the other's launches.
                    // A storefront-managed game also needs its client (Steam) running before the launch.
                    AppCompatibility.EnsureStorefrontRunning(targetExe);
                    var heldWindows = SingleInstanceLocks.PrepareLaunch(targetExe);

                    // Attach before the app runs so its children stay in this session.
                    try
                    {
                        _process = CurrentAppRunAsUser == null
                            ? _jobObject.Start(startInfo)
                            : _jobObject.StartAs(startInfo, CurrentAppRunAsUser, CurrentAppRunAsDomain ?? ".", CurrentAppRunAsPassword ?? "");
                    }
                    catch { heldWindows.Restore(); throw; }
                    var job = _jobObject;
                    SingleInstanceLocks.WatchSession(() => { try { return job.GetProcessIds(); } catch (Exception ex) when (ex is ObjectDisposedException or System.ComponentModel.Win32Exception or InvalidOperationException) { return []; } }, heldWindows, _vault.VaultId);

                    State = SessionState.Running;

                    // 7. Start Telemetry
                    _startTime = DateTime.UtcNow;
                    _lastCpuMeasurementTime = DateTime.UtcNow;
                    _lastCpuTime = TimeSpan.Zero;

                    _telemetryTimer = new System.Threading.Timer(PollTelemetry, null, 500, 1000);

                    return true;
                }
                catch (Exception ex)
                {
                    errorMessage = AppCompatibility.DescribeStartFailure(rawPath, ex);
                    CleanupInternal(preserveExistingVault);
                    return false;
                }
            }
        }

        /// <summary>Builds the isolated launch: vault environment, engine profile flags and per-app fixes.</summary>
        internal static ProcessStartInfo CreateStartInfo(string targetExe, EphemeralVault vault, out (string Path, string Method, bool Explicit) profile)
        {
            // 3. Prepare ProcessStartInfo with environment redirection
            var startInfo = new ProcessStartInfo
            {
                FileName = targetExe,
                WorkingDirectory = Path.GetDirectoryName(targetExe) ?? string.Empty,
                UseShellExecute = false
            };

            // Redirect primary profile paths to the ephemeral vault. Codex is the exception: its folder
            // dialogs and exec host derive "home" from USERPROFILE, so a vaulted root makes Open Folder
            // show an empty fake user profile. Its account, session and browser data stay in AppData and
            // CODEX_HOME below; only the folder-browsing root points at the real Windows account.
            string profileRoot = vault.UserProfile;
            if (AppCompatibility.UsesRealUserProfile(targetExe))
            {
                string realProfile = AppCompatibility.RealUserProfile();
                if (!string.IsNullOrWhiteSpace(realProfile) && Directory.Exists(realProfile) &&
                    !string.Equals(Path.GetFullPath(realProfile).TrimEnd('\\'), Path.GetFullPath(vault.UserProfile).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    profileRoot = Path.GetFullPath(realProfile);
            }

            startInfo.Environment["APPDATA"] = vault.RoamingAppData;
            startInfo.Environment["LOCALAPPDATA"] = vault.LocalAppData;
            startInfo.Environment["USERPROFILE"] = profileRoot;
            startInfo.Environment["HOME"] = profileRoot;

            string rootDrive = Path.GetPathRoot(profileRoot)?.TrimEnd('\\') ?? "C:";
            string homePath = profileRoot.Length > rootDrive.Length
                ? profileRoot.Substring(rootDrive.Length)
                : "\\";

            startInfo.Environment["HOMEDRIVE"] = rootDrive;
            startInfo.Environment["HOMEPATH"] = homePath;
            startInfo.Environment["TEMP"] = vault.TempDir;
            startInfo.Environment["TMP"] = vault.TempDir;
            startInfo.Environment["MULTIBOX_ISOLATED"] = "1";
            startInfo.Environment["MULTIBOX_VAULT"] = vault.VaultId;

            // Browser config home overrides
            startInfo.Environment["CHROME_CONFIG_HOME"] = Path.Combine(vault.UserProfile, ".config");
            startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(vault.UserProfile, ".config");
            startInfo.Environment["XDG_DATA_HOME"] = vault.LocalAppData;

            // Application specific overrides for seamless launch
            string zcodeVaultDir = Path.Combine(vault.RoamingAppData, "ZCode");
            startInfo.Environment["ZCODE_DESKTOP_HOME_DIR"] = vault.UserProfile;
            startInfo.Environment["ZCODE_DESKTOP_USER_DATA_DIR"] = zcodeVaultDir;
            startInfo.Environment["ZCODE_DESKTOP_SESSION_DATA_DIR"] = Path.Combine(zcodeVaultDir, "session");

            // OpenAI Codex / ChatGPT Desktop specific overrides
            string codexHome = Path.Combine(vault.UserProfile, ".codex");
            string codexVaultDir = Path.Combine(vault.RoamingAppData, "Codex");
            Directory.CreateDirectory(codexHome);
            Directory.CreateDirectory(codexVaultDir);
            startInfo.Environment["CODEX_HOME"] = codexHome;
            startInfo.Environment["CODEX_ELECTRON_USER_DATA_PATH"] = codexVaultDir;
            startInfo.Environment["CODEX_DESKTOP_USER_DATA_DIR"] = codexVaultDir;
            startInfo.Environment["CODEX_DESKTOP_SESSION_DATA_DIR"] = Path.Combine(codexVaultDir, "session");
            startInfo.Environment["CODEX_DESKTOP_HOME_DIR"] = profileRoot;

            // 4. Detect and optimize Electron / Chromium / Mozilla engines
            profile = ApplyEngineArguments(startInfo, targetExe, vault);

            // 5. Per-app fixes for fixed localhost ports and single-instance locks
            try { AppCompatibility.Prepare(startInfo, targetExe, vault); } catch { /* Never block the launch. */ }

            return startInfo;
        }

        private static (string Path, string Method, bool Explicit) ApplyEngineArguments(ProcessStartInfo startInfo, string targetExe, EphemeralVault vault)
        {
            string dir = Path.GetDirectoryName(targetExe) ?? string.Empty;
            string fileName = Path.GetFileName(targetExe).ToLowerInvariant();

            bool isCodexOrChatGPT = fileName.Contains("chatgpt") || fileName.Contains("codex");

            // Chromium / Electron detection
            bool isElectronOrChromium =
                isCodexOrChatGPT ||
                File.Exists(Path.Combine(dir, "resources", "app.asar")) ||
                Directory.Exists(Path.Combine(dir, "resources", "app")) ||
                File.Exists(Path.Combine(dir, "chrome.dll")) ||
                File.Exists(Path.Combine(dir, "ffmpeg.dll")) ||
                fileName.Contains("electron") ||
                fileName.Contains("chrome") ||
                fileName.Contains("brave") ||
                fileName.Contains("edge");

            if (isElectronOrChromium)
            {
                string folderName = isCodexOrChatGPT ? "Codex" : Path.GetFileNameWithoutExtension(targetExe);
                string targetUserData = Path.Combine(vault.RoamingAppData, folderName);
                Directory.CreateDirectory(targetUserData);

                string chromiumArgs = $"--user-data-dir=\"{targetUserData}\" --no-first-run --no-default-browser-check";
                startInfo.Arguments = string.IsNullOrWhiteSpace(startInfo.Arguments)
                    ? chromiumArgs
                    : $"{startInfo.Arguments} {chromiumArgs}";
                return (targetUserData, "Chromium/Electron profile argument", true);
            }

            // Mozilla / Thunderbird detection
            if (fileName.Contains("thunderbird") || fileName.Contains("firefox"))
            {
                string mozillaArgs = $"-profile \"{vault.UserDataDir}\" -no-remote";
                startInfo.Arguments = string.IsNullOrWhiteSpace(startInfo.Arguments)
                    ? mozillaArgs
                    : $"{startInfo.Arguments} {mozillaArgs}";
                return (vault.UserDataDir, "Mozilla profile argument", true);
            }

            // GoldSrc (Steam Half-Life family): without -steam the launcher relays itself through the
            // Steam client and exits, leaving nothing in the session's job. -steam — the argument Steam
            // itself passes — makes it run the engine inside this session. Only when Steam manages the install.
            if (fileName == "hl.exe" && AppCompatibility.IsSteamManaged(dir))
            {
                startInfo.Arguments = string.IsNullOrWhiteSpace(startInfo.Arguments)
                    ? "-steam"
                    : $"{startInfo.Arguments} -steam";
                return (vault.UserProfile, "GoldSrc launcher (-steam)", true);
            }
            return (vault.UserProfile, "Profile environment variables", false);
        }

        public int[] GetProcessIds()
        {
            lock (_lock) return TrackedProcessIds();
        }

        /// <summary>
        /// The session's processes: the job's tree plus, for a copy running as another Windows account,
        /// processes of the same executable started with or after the launch. Launchers such as
        /// Malwarebytes' start the real UI as a new process outside the job, and cross-account
        /// inspection is limited, so name and start time are the reliable signals.
        /// </summary>
        private int[] TrackedProcessIds()
        {
            int[] jobIds = _jobObject?.GetProcessIds() ?? [];
            if (!_helperAccountSession || string.IsNullOrEmpty(_helperAppName)) return jobIds;
            var ids = new List<int>(jobIds);
            foreach (int id in RunnerAccount.ProcessIds(_helperAppName + ".exe")) if (!ids.Contains(id)) ids.Add(id);
            foreach (var process in Process.GetProcessesByName(_helperAppName))
            {
                try
                {
                    if (process.StartTime < _helperStartedAt.AddSeconds(-5)) continue;
                    if (!ids.Contains(process.Id)) ids.Add(process.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                finally { process.Dispose(); }
            }
            return ids.ToArray();
        }

        private void PollTelemetry(object? state)
        {
            IsolationTelemetry? telemetry = null;
            string? paused = null;
            lock (_lock)
            {
                if (_jobObject == null || _isTerminating || State != SessionState.Running) return;
                try
                {
                    var ids = TrackedProcessIds();
                    if (ids.Length == 0)
                    {
                        // A copy running as another Windows account starts its real window through a
                        // launcher (Malwarebytes' does). Give that handoff time before calling the
                        // session ended, otherwise a normal launch looks like "nothing happens".
                        if (_helperAccountSession && (DateTime.Now - _helperStartedAt).TotalSeconds < 25)
                        {
                            telemetry = null;
                            paused = null;
                            return;
                        }
                        _telemetryTimer?.Dispose();
                        _telemetryTimer = null;
                        _process?.Dispose();
                        _process = null;
                        if (_linkedProfileId != null && _vault != null)
                        {
                            try { SaveBoxManager.SyncVaultToProfile(_linkedProfileId, _vault.RootPath); } catch { }
                        }
                        State = SessionState.Preserved;
                        paused = CurrentAppName;
                    }
                    else
                    {
                        long memory = 0;
                        TimeSpan cpu = TimeSpan.Zero;
                        foreach (int id in ids)
                        {
                            try { using var p = Process.GetProcessById(id); memory += p.WorkingSet64; cpu += p.TotalProcessorTime; }
                            catch (ArgumentException) { }
                            catch (InvalidOperationException) { }
                            catch (System.ComponentModel.Win32Exception) { }
                        }
                        var now = DateTime.UtcNow;
                        double duration = (now - _lastCpuMeasurementTime).TotalMilliseconds;
                        double percent = duration > 0 ? Math.Clamp((cpu - _lastCpuTime).TotalMilliseconds / (Environment.ProcessorCount * duration) * 100, 0, 100) : 0;
                        _lastCpuTime = cpu;
                        _lastCpuMeasurementTime = now;
                        telemetry = new IsolationTelemetry {
                            SessionId = _vault?.VaultId ?? "", AppName = CurrentAppName, AppPath = CurrentAppPath,
                            ProcessId = ids[0], MemoryBytes = memory, CpuPercent = Math.Round(percent, 1),
                            Elapsed = now - _startTime, IsRunning = true, VaultPath = _vault?.RootPath ?? "",
                            HasSnapshot = SaveBoxManager.HasSnapshot(CurrentAppName)
                        };
                    }
                }
                catch { /* A transient process query must not discard a live session. */ }
            }
            if (telemetry != null) TelemetryUpdated?.Invoke(telemetry);
            if (paused != null) SessionPaused?.Invoke(paused);
        }

        public void CloseProcessOnly()
        {
            lock (_lock)
            {
                _telemetryTimer?.Dispose();
                _telemetryTimer = null;

                if (_jobObject != null)
                {
                    try { _jobObject.Terminate(0); } catch { }
                    _jobObject.Dispose();
                    _jobObject = null;
                }

                if (_process != null)
                {
                    try
                    {
                        if (!_process.HasExited)
                        {
                            _process.Kill(true);
                            _process.WaitForExit(500);
                        }
                    }
                    catch { }
                    try { _process.Dispose(); } catch { }
                    _process = null;
                }

                if (_linkedProfileId != null && _vault != null)
                {
                    try { SaveBoxManager.SyncVaultToProfile(_linkedProfileId, _vault.RootPath); } catch { }
                }

                State = SessionState.Preserved;
            }
        }

        public void TerminateAndWipe()
        {
            lock (_lock)
            {
                if (_isTerminating) return;
                _isTerminating = true;
                try
                {
                    _telemetryTimer?.Dispose();
                    _telemetryTimer = null;
                    _profileMonitor?.Dispose();
                    _profileMonitor = null;
                    if (_jobObject != null)
                    {
                        try { _jobObject.Terminate(0); } catch { }
                        var wait = Stopwatch.StartNew();
                        while (_jobObject.GetProcessIds().Length > 0 && wait.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(40);
                        _jobObject.Dispose();
                        _jobObject = null;
                    }
                    if (_process != null)
                    {
                        try
                        {
                            if (!_process.HasExited)
                            {
                                _process.Kill(true);
                                _process.WaitForExit(1000);
                            }
                        }
                        catch { }
                        _process.Dispose();
                        _process = null;
                    }
                    if (_helperAccountSession)
                    {
                        // The copy lives under the helper account. A self-protected app (Malwarebytes)
                        // refuses termination even for its own user and blocks cross-account window
                        // messages, so the close request is issued from inside that account — otherwise
                        // the window would outlive its session and block every later launch.
                        SessionWindows.RequestClose(TrackedProcessIds());
                        RunnerAccount.CloseHelperCopies(_helperAppName + ".exe", 10000);
                        var helperWait = Stopwatch.StartNew();
                        while (helperWait.Elapsed < TimeSpan.FromSeconds(3) && TrackedProcessIds().Length > 0) Thread.Sleep(100);
                    }
                    _helperAccountSession = false;
                    _helperAppName = null;
                    if (_linkedProfileId != null && _vault != null)
                    {
                        try { SaveBoxManager.SyncVaultToProfile(_linkedProfileId, _vault.RootPath); } catch { }
                    }
                    State = SessionState.Preserved;
                    if (_vault != null && !_vault.ScrubAndWipe())
                        throw new IOException("Some session files could not be deleted. Retry End & wipe.");
                    _vault?.Dispose();
                    _vault = null;
                    CurrentAppName = CurrentAppPath = string.Empty;
                    State = SessionState.Idle;
                }
                finally { _isTerminating = false; }
            }
            SessionTerminated?.Invoke();
        }

        private void CleanupInternal(bool preserveVault = false)
        {
            _profileMonitor?.Dispose();
            _profileMonitor = null;
            _telemetryTimer?.Dispose();
            _telemetryTimer = null;
            _jobObject?.Dispose();
            _jobObject = null;
            if (!preserveVault) { _vault?.Dispose(); _vault = null; }
            _process?.Dispose();
            _process = null;
            _helperAccountSession = false;
            _helperAppName = null;
            State = preserveVault ? SessionState.Preserved : SessionState.Idle;
        }

        public void UnlinkProfile(string profileId)
        {
            lock (_lock)
            {
                if (_linkedProfileId == profileId) _linkedProfileId = null;
            }
        }

        public void Dispose()
        {
            TerminateAndWipe();
            GC.SuppressFinalize(this);
        }
    }
}
