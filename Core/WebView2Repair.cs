using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace MultiBox.Core;

/// <summary>
/// Finds and removes Windows execution restrictions that stop the Edge WebView2
/// runtime from starting: IFEO debugger redirects on msedgewebview2.exe and
/// Software Restriction Policy rules whose wildcard also catches EdgeWebView.
/// </summary>
public static class WebView2Repair
{
    public sealed record Blocker(string Kind, string Detail);

    private const string IfeoKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\msedgewebview2.exe";
    private const string SrpDisallowedPathsKey = @"SOFTWARE\Policies\Microsoft\Windows\Safer\CodeIdentifiers\0\Paths";
    private const string WebView2ClientId = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    private static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MultiBox", "Logs", "webview2-repair.log");

    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool HasBlockers() => DetectBlockers().Count > 0;

    public static List<Blocker> DetectBlockers()
    {
        var found = new List<Blocker>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var ifeo = hklm.OpenSubKey(IfeoKey);
                if (ifeo?.GetValue("Debugger") is string debugger && !string.IsNullOrWhiteSpace(debugger))
                {
                    if (seen.Add($"ifeo|{debugger}"))
                        found.Add(new Blocker("IFEO debugger redirect",
                            $"msedgewebview2.exe is redirected to {debugger}"));
                }
            }
            catch { /* unreadable registry view: not a detected blocker */ }
        }

        var targets = GetWebView2ExeCandidates();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var paths = baseKey.OpenSubKey(SrpDisallowedPathsKey);
                    if (paths is null) continue;

                    foreach (var name in paths.GetSubKeyNames())
                    {
                        using var rule = paths.OpenSubKey(name);
                        string? pattern = rule?.GetValue("ItemData") as string ?? rule?.GetValue("ItemPath") as string;
                        if (string.IsNullOrWhiteSpace(pattern) || !RuleMatchesAny(pattern, targets)) continue;

                        string desc = rule?.GetValue("Description") as string ?? string.Empty;
                        if (!seen.Add($"srp|{pattern}|{desc}")) continue;
                        string label = string.IsNullOrWhiteSpace(desc) ? pattern : $"{desc}: {pattern}";
                        found.Add(new Blocker("Software Restriction Policy rule", label));
                    }
                }
                catch { /* unreadable registry view: not a detected blocker */ }
            }
        }

        return found;
    }

    /// <summary>
    /// Repairs the known WebView2 blockers. Runs directly when already elevated;
    /// otherwise starts MultiBox.exe --repair-webview2 behind a UAC prompt.
    /// </summary>
    public static bool TryRepair(out string error)
    {
        error = string.Empty;
        if (!HasBlockers()) return true;

        if (IsElevated())
        {
            int code = RepairElevated();
            if (code != 0) error = $"The repair helper failed (exit code {code}).";
        }
        else
        {
            try
            {
                string exe = Path.Combine(AppContext.BaseDirectory, "MultiBox.exe");
                if (!File.Exists(exe)) exe = Environment.ProcessPath ?? string.Empty;
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    error = "MultiBox.exe could not be located for the repair helper.";
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--repair-webview2",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    error = "The administrator repair helper did not start.";
                    return false;
                }
                if (!process.WaitForExit(120000))
                {
                    try { process.Kill(true); } catch { }
                    error = "The administrator repair helper timed out.";
                    return false;
                }
                if (process.ExitCode != 0)
                    error = $"The administrator repair helper exited with code {process.ExitCode}.";
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                error = "Administrator approval was cancelled.";
                return false;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                error = ex.Message;
                return false;
            }
        }

        if (HasBlockers())
        {
            if (string.IsNullOrEmpty(error)) error = "The WebView2 restriction is still present after repair.";
            return false;
        }
        return true;
    }

    /// <summary>Runs in the elevated process (or an already-elevated MultiBox instance).</summary>
    public static int RepairElevated()
    {
        var log = new List<string> { $"[{DateTime.Now:o}] WebView2 repair started" };
        try
        {
            if (!IsElevated())
            {
                log.Add("ERROR: administrator approval is required.");
                WriteLog(log);
                return 2;
            }

            var targets = GetWebView2ExeCandidates();
            bool machineChanged = false;
            bool userChanged = false;

            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var ifeo = hklm.OpenSubKey(IfeoKey, writable: true);
                if (ifeo?.GetValue("Debugger") is string debugger && !string.IsNullOrWhiteSpace(debugger))
                {
                    ifeo.DeleteValue("Debugger", throwOnMissingValue: false);
                    log.Add($"Removed IFEO Debugger '{debugger}' [{view}]");
                    machineChanged = true;
                }
            }

            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    bool changedHere = false;
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var paths = baseKey.OpenSubKey(SrpDisallowedPathsKey, writable: true);
                    if (paths is null) continue;

                    foreach (var name in paths.GetSubKeyNames())
                    {
                        using var rule = paths.OpenSubKey(name, writable: true);
                        if (rule is null) continue;
                        string? pattern = rule.GetValue("ItemData") as string ?? rule.GetValue("ItemPath") as string;
                        if (string.IsNullOrWhiteSpace(pattern) || !RuleMatchesAny(pattern, targets)) continue;

                        string? narrowed = NarrowEdgeRule(pattern);
                        if (narrowed is not null)
                        {
                            rule.SetValue("ItemData", narrowed, RegistryValueKind.String);
                            if (rule.GetValue("ItemPath") is string) rule.SetValue("ItemPath", narrowed, RegistryValueKind.String);
                            log.Add($"Narrowed SRP rule '{pattern}' -> '{narrowed}' [{hive}/{view}]");
                        }
                        else
                        {
                            paths.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                            log.Add($"Removed SRP rule blocking WebView2: '{pattern}' [{hive}/{view}]");
                        }
                        changedHere = true;
                    }

                    if (changedHere)
                    {
                        if (hive == RegistryHive.LocalMachine) machineChanged = true;
                        else userChanged = true;
                    }
                }
            }

            RefreshPolicy(machineChanged, userChanged, log);
            log.Add($"[{DateTime.Now:o}] WebView2 repair finished");
            WriteLog(log);
            return 0;
        }
        catch (Exception ex)
        {
            log.Add("ERROR: " + ex);
            WriteLog(log);
            return 1;
        }
    }

    private static List<string> GetWebView2ExeCandidates()
    {
        var candidates = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!candidates.Contains(path, StringComparer.OrdinalIgnoreCase)) candidates.Add(path);
        }

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{WebView2ClientId}");
                    string? location = key?.GetValue("location") as string;
                    string? pv = key?.GetValue("pv") as string;
                    if (!string.IsNullOrWhiteSpace(location) && !string.IsNullOrWhiteSpace(pv))
                        Add(Path.Combine(location, pv, "msedgewebview2.exe"));
                }
                catch { }
            }
        }

        try
        {
            string? version = null;
            try { version = CoreWebView2Environment.GetAvailableBrowserVersionString(); } catch { }

            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            };
            foreach (var baseDir in roots.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string root = Path.Combine(baseDir, "Microsoft", "EdgeWebView", "Application");
                if (!string.IsNullOrWhiteSpace(version)) Add(Path.Combine(root, version, "msedgewebview2.exe"));
                Add(Path.Combine(root, "msedgewebview2.exe"));

                if (Directory.Exists(root))
                {
                    foreach (var dir in Directory.EnumerateDirectories(root)
                                 .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                                 .Take(4))
                        Add(Path.Combine(dir, "msedgewebview2.exe"));
                }
            }
        }
        catch { }

        return candidates;
    }

    private static bool RuleMatchesAny(string pattern, List<string> targets)
    {
        string expanded = Environment.ExpandEnvironmentVariables(pattern.Trim()).Trim('"');
        if (expanded.Length == 0) return false;
        return targets.Any(target => WildcardMatches(expanded, target));
    }

    private static bool WildcardMatches(string pattern, string path)
    {
        string regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        try
        {
            return Regex.IsMatch(path, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// "...\Microsoft\Edge*" was meant to block Edge but also matches EdgeWebView.
    /// Narrow it to "...\Microsoft\Edge\*" so Edge stays blocked and WebView2 works.
    /// </summary>
    private static string? NarrowEdgeRule(string pattern)
    {
        string trimmed = pattern.Trim();
        if (trimmed.EndsWith(@"\Microsoft\Edge*", StringComparison.OrdinalIgnoreCase))
            return trimmed[..^1] + @"\*";
        return null;
    }

    private static void RefreshPolicy(bool machineChanged, bool userChanged, List<string> log)
    {
        if (!machineChanged && !userChanged) return;
        try
        {
            string arguments = machineChanged && userChanged ? "/force"
                : machineChanged ? "/target:computer /force"
                : "/target:user /force";
            var startInfo = new ProcessStartInfo("gpupdate.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                log.Add("gpupdate did not start.");
                return;
            }
            if (!process.WaitForExit(20000))
            {
                try { process.Kill(true); } catch { }
                log.Add("gpupdate timed out.");
            }
            else
            {
                log.Add($"gpupdate exited {process.ExitCode}");
            }
        }
        catch (Exception ex)
        {
            log.Add("gpupdate failed: " + ex.Message);
        }
    }

    private static void WriteLog(List<string> lines)
    {
        try
        {
            string? dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllLines(LogPath, lines);
        }
        catch { }
    }
}
