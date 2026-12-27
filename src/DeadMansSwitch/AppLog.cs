using System;
using System.IO;
using System.Linq;

namespace DeadMansSwitch
{
    /// <summary>
    /// A short record of what the app did and when: starts, quits, hiding to
    /// the tray, warnings and the end action. It answers "was it the app that
    /// shut the PC down?" after the fact. Kept beside the settings file and
    /// trimmed to its newer half when it passes 512 KB. Holds no secrets.
    /// </summary>
    static class AppLog
    {
        const long MaxBytes = 512 * 1024;
        static readonly object gate = new object();

        /// <summary>Off for the self-test, screenshots and command-line tools, so they don't add noise.</summary>
        public static bool Enabled { get; set; }

        public static string FilePath => Path.Combine(Path.GetDirectoryName(Settings.FilePath), "activity.log");

        public static void Write(string text)
        {
            if (!Enabled) return;
            try
            {
                lock (gate)
                {
                    string path = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var file = new FileInfo(path);
                    if (file.Exists && file.Length > MaxBytes)
                    {
                        var lines = File.ReadAllLines(path);
                        File.WriteAllLines(path, lines.Skip(lines.Length / 2));
                    }
                    bool isNew = !file.Exists;
                    File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  [{Environment.ProcessId}]  {text}{Environment.NewLine}");
                    if (isNew && !OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch (Exception) { }   // never let the log get in the way of the timer
        }
    }
}
