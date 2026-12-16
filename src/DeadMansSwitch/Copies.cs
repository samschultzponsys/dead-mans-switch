using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DeadMansSwitch
{
    /// <summary>
    /// Runs programs on the host system. Outside a Flatpak that's just running
    /// them; inside one it goes through flatpak-spawn --host, which needs the
    /// org.freedesktop.Flatpak permission (see the Flatpak manifest).
    /// </summary>
    static class HostProcess
    {
        public static bool InFlatpak => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLATPAK_ID"));

        static readonly Lazy<Task<bool>> available = new Lazy<Task<bool>>(async () =>
            !InFlatpak || (await RunAsync(TimeSpan.FromSeconds(10), "true")).Exit == 0);

        /// <summary>False inside a Flatpak whose permission to run host commands was taken away.</summary>
        public static Task<bool> AvailableAsync() => available.Value;

        /// <summary>Exit code (-1 if it couldn't start or timed out) and standard output, plus the last line of errors.</summary>
        public static async Task<(int Exit, string Output, string Error)> RunAsync(TimeSpan timeout, string file, params string[] args)
        {
            var start = new ProcessStartInfo(InFlatpak ? "flatpak-spawn" : file)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            if (InFlatpak) { start.ArgumentList.Add("--host"); start.ArgumentList.Add(file); }
            foreach (var a in args) start.ArgumentList.Add(a);
            try
            {
                using var process = Process.Start(start);
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                var exited = process.WaitForExitAsync();
                if (await Task.WhenAny(exited, Task.Delay(timeout)) != exited)
                {
                    try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                    return (-1, "", "It took too long.");
                }
                return (process.ExitCode, await output, (await errors).Trim().Split('\n').LastOrDefault()?.Trim() ?? "");
            }
            catch (Exception ex)
            {
                return (-1, "", ex.Message);   // not installed
            }
        }

        /// <summary>Starts a program on the host and leaves it running (e.g. the updated app).</summary>
        public static void Start(string file, params string[] args)
        {
            var start = new ProcessStartInfo(InFlatpak ? "flatpak-spawn" : file) { UseShellExecute = false };
            if (InFlatpak) { start.ArgumentList.Add("--host"); start.ArgumentList.Add(file); }
            foreach (var a in args) start.ArgumentList.Add(a);
            Process.Start(start);
        }
    }

    /// <summary>One install of the app found on this computer.</summary>
    public sealed class InstalledCopy
    {
        /// <summary>flatpak:user, flatpak:system, deb, rpm, or windows:&lt;hive&gt;:&lt;key&gt;.</summary>
        public string Key { get; init; }
        public string Label { get; init; }
        public string Version { get; init; }
        public bool IsCurrent { get; set; }

        // Windows only.
        public string InstallLocation { get; init; }
        public string UninstallString { get; init; }
        public string QuietUninstallString { get; init; }

        public override string ToString() => string.IsNullOrEmpty(Version) ? Label : $"{Label}, version {Version}";
    }

    /// <summary>
    /// Finds every install of the app (Flatpak for just you and for all users,
    /// .deb, .rpm, Windows for just you and for all users) and removes the ones
    /// that aren't running. Installing a different way, or the same Flatpak both
    /// for the user and system-wide, leaves copies side by side that update
    /// separately. Removing never deletes settings.
    /// </summary>
    public static class Copies
    {
        const string Package = Updater.LinuxPackage;
        const string WindowsName = "Dead Man's Switch";
        const string UninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(20);
        static readonly TimeSpan RemoveTimeout = TimeSpan.FromMinutes(10);   // includes the password prompt

        /// <summary>Every copy installed, with the running one marked; null if they can't be listed from here.</summary>
        public static async Task<List<InstalledCopy>> ListAsync()
        {
            List<InstalledCopy> copies;
            if (OperatingSystem.IsWindows())
            {
                copies = ListWindows();
                string current = CurrentWindowsKey(copies, AppContext.BaseDirectory);
                foreach (var c in copies) c.IsCurrent = c.Key == current;
                return copies;
            }
            if (!OperatingSystem.IsLinux() || !await HostProcess.AvailableAsync()) return null;

            copies = new List<InstalledCopy>();
            var rpm = await HostProcess.RunAsync(ListTimeout, "rpm", "-q", "--qf", "%{VERSION}\\n", Package);
            if (rpm.Exit == 0)
                copies.Add(new InstalledCopy { Key = "rpm", Label = ".rpm package", Version = rpm.Output.Trim() });
            var deb = await HostProcess.RunAsync(ListTimeout, "dpkg-query", "-W", "-f=${db:Status-Abbrev} ${Version}\\n", Package);
            if (deb.Exit == 0 && ParseDpkg(deb.Output) is string debVersion)
                copies.Add(new InstalledCopy { Key = "deb", Label = ".deb package", Version = debVersion });
            var flatpaks = await HostProcess.RunAsync(ListTimeout, "flatpak", "list", "--app", "--columns=application,version,installation");
            if (flatpaks.Exit == 0)
                foreach (var (installation, version) in ParseFlatpakList(flatpaks.Output, Program.AppId))
                    copies.Add(new InstalledCopy { Key = "flatpak:" + installation, Label = FlatpakLabel(installation), Version = version });

            string currentKey = CurrentLinuxKey();
            foreach (var c in copies) c.IsCurrent = c.Key == currentKey;
            return copies;
        }

        static string FlatpakLabel(string installation) => installation switch
        {
            "user" => "Flatpak, installed for you",
            "system" => "Flatpak, installed for all users",
            _ => $"Flatpak ({installation})",
        };

        /// <summary>Which Linux copy is running, or null when it can't be told (a build run from a folder).</summary>
        static string CurrentLinuxKey() => Updater.Kind switch
        {
            InstallKind.Flatpak => RunningFlatpakInstallation() is string inst ? "flatpak:" + inst : null,
            InstallKind.Deb => "deb",
            InstallKind.Rpm => "rpm",
            _ => null,
        };

        /// <summary>"user" or "system": the Flatpak installation this copy runs from; null outside a Flatpak.</summary>
        public static string RunningFlatpakInstallation()
        {
            try { return HostProcess.InFlatpak ? FlatpakInstallationFromInfo(File.ReadAllText("/.flatpak-info")) : null; }
            catch (Exception) { return null; }
        }

        /// <summary>Removes one copy, never its settings. Returns null when done, or why it wasn't.</summary>
        public static async Task<string> RemoveAsync(InstalledCopy copy)
        {
            if (copy.IsCurrent) return "That's the copy that's running.";
            if (OperatingSystem.IsWindows()) return await RemoveWindows(copy);

            (int Exit, string Output, string Error) result;
            switch (copy.Key)
            {
                case "flatpak:user":
                case "flatpak:system":
                    result = await HostProcess.RunAsync(RemoveTimeout, "flatpak", "uninstall",
                        copy.Key == "flatpak:user" ? "--user" : "--system", "-y", "--noninteractive", Program.AppId);
                    break;
                case "rpm":
                    result = await HostProcess.RunAsync(RemoveTimeout, "pkexec", "sh", "-c",
                        $"dnf remove -y {Package} || zypper --non-interactive remove {Package} || rpm -e {Package}");
                    break;
                case "deb":
                    result = await HostProcess.RunAsync(RemoveTimeout, "pkexec", "env", "DEBIAN_FRONTEND=noninteractive",
                        "apt-get", "remove", "-y", Package);
                    break;
                default:
                    return "Don't know how to remove that copy.";
            }
            if (result.Exit == 0) return null;
            if ((result.Exit == 126 || result.Exit == 127) && copy.Key is "rpm" or "deb") return "The password prompt was cancelled.";
            return string.IsNullOrEmpty(result.Error) ? $"It failed (code {result.Exit})." : result.Error;
        }

        // ----- Windows -----

        static List<InstalledCopy> ListWindows()
        {
            var copies = new List<InstalledCopy>();
            if (!OperatingSystem.IsWindows()) return copies;
            foreach (var (hive, view, name) in new[]
            {
                (RegistryHive.CurrentUser, RegistryView.Default, "HKCU"),
                (RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM"),
                (RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32"),
            })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = root.OpenSubKey(UninstallPath);
                    if (uninstall == null) continue;
                    foreach (var sub in uninstall.GetSubKeyNames())
                    {
                        using var key = uninstall.OpenSubKey(sub);
                        if (key?.GetValue("DisplayName") is not string display
                            || !display.StartsWith(WindowsName, StringComparison.OrdinalIgnoreCase)) continue;
                        string id = $"windows:{name}:{sub}";
                        if (copies.Any(c => c.Key == id)) continue;
                        copies.Add(new InstalledCopy
                        {
                            Key = id,
                            Label = hive == RegistryHive.CurrentUser ? "Installed for you" : "Installed for all users",
                            Version = key.GetValue("DisplayVersion") as string ?? "",
                            InstallLocation = key.GetValue("InstallLocation") as string,
                            UninstallString = key.GetValue("UninstallString") as string,
                            QuietUninstallString = key.GetValue("QuietUninstallString") as string,
                        });
                    }
                }
                catch (Exception) { }   // a view that can't be read has nothing of ours
            }
            // The 64-bit and 32-bit views are the same keys on 32-bit Windows.
            return copies.GroupBy(c => (c.InstallLocation ?? c.UninstallString ?? c.Key).ToLowerInvariant()).Select(g => g.First()).ToList();
        }

        static async Task<string> RemoveWindows(InstalledCopy copy)
        {
            var (file, args) = WindowsUninstallCommand(copy);
            if (file == null) return "It has no uninstaller.";
            try
            {
                // Shell execute, so an all-users copy's uninstaller can ask for admin rights (UAC).
                using var process = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });
                await process.WaitForExitAsync();
                return process.ExitCode == 0 ? null : $"The uninstaller stopped (code {process.ExitCode}).";
            }
            catch (Exception ex)
            {
                return ex.Message;   // includes declining the admin prompt
            }
        }

        /// <summary>
        /// The uninstaller and silent arguments. Inno Setup's (unins000.exe, unins001.exe…)
        /// takes /VERYSILENT; others are assumed to be NSIS, which takes /S.
        /// </summary>
        internal static (string File, string Args) WindowsUninstallCommand(InstalledCopy copy)
        {
            var (file, args) = SplitCommand(copy.UninstallString ?? copy.QuietUninstallString);
            if (file == null) return (null, null);
            if (System.Text.RegularExpressions.Regex.IsMatch(file.Substring(file.LastIndexOfAny(new[] { '\\', '/' }) + 1),
                    @"^unins\d{3}\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return (file, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART");
            if (copy.QuietUninstallString != null) return SplitCommand(copy.QuietUninstallString);
            return (file, (args + " /S").Trim());
        }

        static (string File, string Args) SplitCommand(string command)
        {
            command = command?.Trim();
            if (string.IsNullOrEmpty(command)) return (null, null);
            if (command.StartsWith('"'))
            {
                int end = command.IndexOf('"', 1);
                if (end < 0) return (command.Trim('"'), "");
                return (command.Substring(1, end - 1), command.Substring(end + 1).Trim());
            }
            int exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe < 0) return (command, "");
            return (command.Substring(0, exe + 4), command.Substring(exe + 4).Trim());
        }

        /// <summary>
        /// The copy whose folder holds the running exe: its InstallLocation, or the
        /// uninstaller's folder if that's missing. Null if none matches (e.g. portable).
        /// </summary>
        internal static string CurrentWindowsKey(IEnumerable<InstalledCopy> copies, string exeDir)
        {
            string Norm(string p) => p.Trim().Trim('"').TrimEnd('\\', '/').ToLowerInvariant();
            string running = Norm(exeDir);
            foreach (var c in copies)
            {
                string folder = !string.IsNullOrWhiteSpace(c.InstallLocation) ? c.InstallLocation
                              : SplitCommand(c.UninstallString).File is string u && u.LastIndexOfAny(new[] { '\\', '/' }) is int cut and > 0
                                ? u.Substring(0, cut) : null;
                if (folder != null && Norm(folder) == running) return c.Key;
            }
            return null;
        }

        // ----- parsing (pure, checked by the self-test) -----

        /// <summary>
        /// Rows of `flatpak list --app --columns=application,version,installation`
        /// for appId. Piped output separates columns with single tabs and keeps an
        /// empty one (no AppStream version: "id\t\tsystem"); on a terminal they're
        /// space-padded and an empty column disappears. So split on single tabs,
        /// take the last field as the installation and anything between as the version.
        /// </summary>
        internal static IEnumerable<(string Installation, string Version)> ParseFlatpakList(string output, string appId)
        {
            foreach (var raw in (output ?? "").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Trim().Length == 0) continue;
                string[] fields = line.Contains('\t')
                    ? line.Split('\t').Select(f => f.Trim()).ToArray()
                    : System.Text.RegularExpressions.Regex.Split(line.Trim(), @"\s{2,}");
                if (fields.Length < 2 || fields[0] != appId) continue;
                string installation = fields[^1];
                string version = fields.Length > 2 ? string.Join(" ", fields[1..^1]).Trim() : "";
                yield return (installation, version);
            }
        }

        /// <summary>The version from dpkg-query's "${db:Status-Abbrev} ${Version}", or null unless fully installed ("ii"; "rc" is only leftover settings).</summary>
        internal static string ParseDpkg(string output)
        {
            var parts = (output ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 1 && parts[0] == "ii" ? (parts.Length > 1 ? parts[^1] : "") : null;
        }

        /// <summary>From /.flatpak-info: "user" if the app lives under ~/.local/share/flatpak, else "system"; null if it doesn't say.</summary>
        internal static string FlatpakInstallationFromInfo(string info)
        {
            foreach (var line in (info ?? "").Split('\n'))
                if (line.StartsWith("app-path=", StringComparison.Ordinal))
                    return line.Contains("/.local/share/flatpak/") ? "user" : "system";
            return null;
        }

        /// <summary>Identifies a set of other copies, so "Not now" holds until the set changes.</summary>
        public static string Signature(IEnumerable<InstalledCopy> others) =>
            string.Join("|", others.Select(c => c.Key).OrderBy(k => k, StringComparer.Ordinal));

        internal static void SelfTest()
        {
            const string id = "io.github.samschultzponsys.DeadMansSwitch";
            string Rows(string output) => string.Join(";", ParseFlatpakList(output, id).Select(r => $"{r.Installation}={r.Version}"));
            // Piped: single tabs, the empty version column kept.
            if (Rows($"{id}\t2.3\tsystem\n{id}\t3.1\tuser\norg.other.App\t1.0\tuser\n") != "system=2.3;user=3.1")
                throw new Exception("flatpak list (piped) was misread.");
            if (Rows($"{id}\t\tsystem\n") != "system=")
                throw new Exception("flatpak list with no version was misread.");
            // Terminal: space-padded, the empty column gone.
            if (Rows($"{id}    2.3    system\n{id}    user\n") != "system=2.3;user=")
                throw new Exception("flatpak list (terminal) was misread.");

            if (ParseDpkg("ii  1.8\n") != "1.8" || ParseDpkg("rc  1.7\n") != null || ParseDpkg("") != null)
                throw new Exception("dpkg-query status was misread.");

            if (FlatpakInstallationFromInfo("[Instance]\napp-path=/home/a/.local/share/flatpak/app/x/current/active/files\n") != "user"
                || FlatpakInstallationFromInfo("[Instance]\napp-path=/var/lib/flatpak/app/x/current/active/files\n") != "system"
                || FlatpakInstallationFromInfo("[Application]\nname=x\n") != null)
                throw new Exception("/.flatpak-info was misread.");

            var windows = new[]
            {
                new InstalledCopy { Key = "windows:HKCU:a", InstallLocation = @"C:\Users\a\AppData\Local\Programs\DeadMansSwitch\",
                                    UninstallString = "\"C:\\Users\\a\\AppData\\Local\\Programs\\DeadMansSwitch\\unins000.exe\"" },
                new InstalledCopy { Key = "windows:HKLM:b", UninstallString = "\"C:\\Program Files\\Dead Man's Switch\\Uninstall Dead Man's Switch.exe\" /allusers" },
            };
            if (CurrentWindowsKey(windows, @"C:\Users\a\AppData\Local\Programs\DeadMansSwitch\") != "windows:HKCU:a"
                || CurrentWindowsKey(windows, @"C:\Program Files\Dead Man's Switch") != "windows:HKLM:b"
                || CurrentWindowsKey(windows, @"D:\Portable\DMS\") != null)
                throw new Exception("The running Windows copy was misidentified.");
            if (WindowsUninstallCommand(windows[0]) != (@"C:\Users\a\AppData\Local\Programs\DeadMansSwitch\unins000.exe", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")
                || WindowsUninstallCommand(windows[1]) != (@"C:\Program Files\Dead Man's Switch\Uninstall Dead Man's Switch.exe", "/allusers /S"))
                throw new Exception("Windows uninstall commands are wrong.");

            var a = new InstalledCopy { Key = "rpm" };
            var b = new InstalledCopy { Key = "flatpak:system" };
            if (Signature(new[] { a, b }) != Signature(new[] { b, a }) || Signature(new[] { a }) == Signature(new[] { a, b }))
                throw new Exception("Copy signatures don't identify the set.");
        }
    }
}
