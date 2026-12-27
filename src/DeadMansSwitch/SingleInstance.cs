using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace DeadMansSwitch
{
    /// <summary>
    /// Keeps one copy running per user. The first copy holds a lock file and
    /// listens on a local socket; a second copy pokes that socket (so the first
    /// shows its window) and exits. Unix domain sockets work on Windows 10+ too.
    /// </summary>
    static class SingleInstance
    {
        static FileStream lockFile;   // held open for the life of the process
        static Socket listener;

        /// <summary>Per user, and inside a Flatpak, the folder all its instances share.</summary>
        static string Folder
        {
            get
            {
                if (OperatingSystem.IsWindows())
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeadMansSwitch");
                string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                string flatpak = Environment.GetEnvironmentVariable("FLATPAK_ID");
                if (string.IsNullOrEmpty(runtime)) return Path.Combine(Path.GetTempPath(), $"dead-mans-switch-{Environment.UserName}");
                return string.IsNullOrEmpty(flatpak) ? Path.Combine(runtime, "dead-mans-switch") : Path.Combine(runtime, "app", flatpak);
            }
        }

        static string SocketPath => Path.Combine(Folder, "show.sock");

        /// <summary>
        /// Claims the lock. After an update the old copy may still be exiting, so
        /// the new one waits for it to let go.
        /// </summary>
        public static bool TryClaim(bool waitForPrevious)
        {
            Directory.CreateDirectory(Folder);
            var until = DateTime.UtcNow.AddSeconds(waitForPrevious ? 15 : 0);
            while (true)
            {
                try
                {
                    lockFile = new FileStream(Path.Combine(Folder, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return true;
                }
                catch (IOException)
                {
                    if (DateTime.UtcNow >= until) return false;
                    Thread.Sleep(250);
                }
            }
        }

        // Versions up to 1.5 kept to one copy with this mutex and were brought up with
        // this event. Holding them too means an old copy and this one can't both run.
        const string LegacyMutexName = @"Local\DeadMansSwitch.Instance";
        const string LegacyShowName = @"Local\DeadMansSwitch.Show";
        static Mutex legacyMutex;

        /// <summary>
        /// Looks for a copy the lock file can't see: on Windows a version up to 1.5,
        /// on Linux a copy from another install (.deb, .rpm, another Flatpak
        /// installation). Returns why this copy shouldn't start, or null.
        /// </summary>
        public static string FindOtherCopy(bool waitForPrevious)
        {
            var wait = TimeSpan.FromSeconds(waitForPrevious ? 15 : 0);
            if (OperatingSystem.IsWindows())
            {
                legacyMutex = new Mutex(true, LegacyMutexName, out bool created);
                if (created) return null;
                try { if (legacyMutex.WaitOne(wait)) return null; }
                catch (AbandonedMutexException) { return null; }   // its owner exited without letting go: ours now
                try { EventWaitHandle.OpenExisting(LegacyShowName).Set(); } catch (Exception) { }   // bring the old one up
                return "An older version of Dead Man's Switch (1.5 or earlier) is already running, maybe hidden in the tray "
                     + "by the clock. Its window should now be in front.\n\n"
                     + "Two copies would each run their own timer, so quitting one would leave the other counting down to a shutdown. "
                     + "Quit the old one (Stop, or Quit on its tray icon) and start this one again. "
                     + "Then delete the old exe so it can't start again.";
            }
            if (OperatingSystem.IsLinux() && LinuxDesktop.ClaimAppName(Program.AppId, wait) == false)
                return "Another copy of Dead Man's Switch, from a different install (a Flatpak, .deb or .rpm), is already running, "
                     + "maybe in the tray.\n\n"
                     + "Two copies would each run their own timer, so quitting one would leave the other counting down to a shutdown. "
                     + "Quit that copy and start this one again. Settings > Remove other copies can tidy up the extra installs.";
            return null;
        }

        /// <summary>Asks the running copy to show its window.</summary>
        public static void SignalExisting()
        {
            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
                socket.Send(new byte[] { 1 });
            }
            catch (Exception) { }   // it may be closing; nothing else to do
        }

        public static void ListenForShow(Action show)
        {
            if (OperatingSystem.IsWindows())
            {
                // An old version started now finds the mutex taken and sets this event, so show this window instead.
                try
                {
                    var legacy = new EventWaitHandle(false, EventResetMode.AutoReset, LegacyShowName);
                    new Thread(() => { while (legacy.WaitOne()) show(); }) { IsBackground = true, Name = "legacy-show" }.Start();
                }
                catch (Exception) { }
            }
            try
            {
                if (File.Exists(SocketPath)) File.Delete(SocketPath);   // left by a copy that crashed
                listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
                listener.Listen(4);
            }
            catch (Exception)
            {
                return;   // a second start just won't bring this window up
            }
            new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using var client = listener.Accept();
                        show();
                    }
                    catch (Exception) { return; }
                }
            }) { IsBackground = true, Name = "single-instance" }.Start();
        }
    }
}
