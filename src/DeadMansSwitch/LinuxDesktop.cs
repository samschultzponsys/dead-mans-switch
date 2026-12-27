using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace DeadMansSwitch
{
    /// <summary>
    /// Linux desktop integration through D-Bus, so it works the same in a
    /// Flatpak sandbox as in a .deb/.rpm install (no host tools needed).
    /// </summary>
    static class LinuxDesktop
    {
        /// <summary>
        /// Asks systemd-logind to power off, reboot or hibernate. Active local
        /// users are allowed this without a password; with other users signed
        /// in, logind may refuse, and the error explains why.
        /// </summary>
        public static async Task<string> RunEndActionAsync(EndAction action)
        {
            string method = action switch
            {
                EndAction.Restart => "Reboot",
                EndAction.Hibernate => "Hibernate",
                _ => "PowerOff",
            };
            AppLog.Write($"Asking systemd-logind to {method}");
            try
            {
                using var connection = new Connection(Address.System);
                await connection.ConnectAsync();
                await connection.CallMethodAsync(LogindCall(connection, method));
                return null;
            }
            catch (Exception ex)
            {
                return $"systemd-logind refused to {method}: {ex.Message}";
            }
        }

        /// <summary>
        /// True if the desktop shows tray icons (StatusNotifierItem). KDE and most
        /// others do; GNOME needs the AppIndicator extension.
        /// </summary>
        public static bool TraySupported()
        {
            try
            {
                var check = Task.Run(async () =>
                {
                    using var connection = new Connection(Address.Session);
                    await connection.ConnectAsync();
                    return await connection.CallMethodAsync(NameHasOwnerCall(connection, "org.kde.StatusNotifierWatcher"),
                        (Message message, object state) => message.GetBodyReader().ReadBool());
                });
                return check.Wait(TimeSpan.FromSeconds(2)) && check.Result;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static Connection nameConnection;   // owns the app's name on the session bus while the app runs

        /// <summary>
        /// Claims the app ID as a name on the session bus. Every install type (.deb,
        /// .rpm, each Flatpak installation) asks for the same name, so this finds a
        /// copy from another install that the per-install lock file can't see.
        /// True when this copy got it, false when another copy has it, null when
        /// there's no session bus to ask. After an update, waits for the old copy.
        /// </summary>
        public static bool? ClaimAppName(string name, TimeSpan wait)
        {
            try
            {
                var connect = Task.Run(async () =>
                {
                    var connection = new Connection(Address.Session);
                    await connection.ConnectAsync();
                    return connection;
                });
                if (!connect.Wait(TimeSpan.FromSeconds(3))) return null;
                nameConnection = connect.Result;
                var until = DateTime.UtcNow + wait;
                while (true)
                {
                    var request = Task.Run(() => nameConnection.CallMethodAsync(RequestNameCall(nameConnection, name),
                        (Message message, object state) => message.GetBodyReader().ReadUInt32()));
                    if (!request.Wait(TimeSpan.FromSeconds(3))) return null;
                    uint reply = request.Result;   // 1: now the owner, 4: already was, 3: someone else has it
                    if (reply == 1 || reply == 4) return true;
                    if (DateTime.UtcNow >= until) return false;
                    Thread.Sleep(250);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        static MessageBuffer RequestNameCall(Connection connection, string name)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: "org.freedesktop.DBus", path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus", member: "RequestName", signature: "su");
            writer.WriteString(name);
            writer.WriteUInt32(4);   // DBUS_NAME_FLAG_DO_NOT_QUEUE
            return writer.CreateMessage();
        }

        // MessageWriter can't live in an async method, so messages are built here.
        static MessageBuffer LogindCall(Connection connection, string method)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: "org.freedesktop.login1", path: "/org/freedesktop/login1",
                @interface: "org.freedesktop.login1.Manager", member: method, signature: "b");
            writer.WriteBool(false);   // not interactive: nobody may be there to answer a password prompt
            return writer.CreateMessage();
        }

        static MessageBuffer NameHasOwnerCall(Connection connection, string name)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: "org.freedesktop.DBus", path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus", member: "NameHasOwner", signature: "s");
            writer.WriteString(name);
            return writer.CreateMessage();
        }

        // ----- keeping the PC awake -----

        static readonly SemaphoreSlim awakeLock = new SemaphoreSlim(1, 1);
        static Connection awakeConnection;   // the desktop drops the request if this closes
        static string awakeRequest;

        /// <summary>
        /// Asks the desktop not to suspend on its own (the screen may still
        /// blank and lock), through the XDG portal, so it works the same in a
        /// Flatpak. Manual suspend and the app's own end action still work.
        /// </summary>
        public static async Task SetKeepAwakeAsync(bool on)
        {
            await awakeLock.WaitAsync();
            try
            {
                if (on == (awakeRequest != null)) return;
                if (on)
                {
                    awakeConnection = new Connection(Address.Session);
                    await awakeConnection.ConnectAsync();
                    awakeRequest = await awakeConnection.CallMethodAsync(InhibitCall(awakeConnection),
                        (Message message, object state) => message.GetBodyReader().ReadObjectPathAsString());
                }
                else
                {
                    try { await awakeConnection.CallMethodAsync(CloseRequestCall(awakeConnection, awakeRequest)); }
                    finally { DropAwakeConnection(); }
                }
            }
            catch (Exception) { DropAwakeConnection(); }   // no portal: the system's own sleep settings apply
            finally { awakeLock.Release(); }
        }

        static void DropAwakeConnection()
        {
            awakeConnection?.Dispose();   // closing the connection also ends the request
            awakeConnection = null;
            awakeRequest = null;
        }

        static MessageBuffer InhibitCall(Connection connection)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: "org.freedesktop.portal.Desktop", path: "/org/freedesktop/portal/desktop",
                @interface: "org.freedesktop.portal.Inhibit", member: "Inhibit", signature: "sua{sv}");
            writer.WriteString("");   // no parent window
            writer.WriteUInt32(4);    // suspend
            var options = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("reason");
            writer.WriteVariantString("Dead Man's Switch is timing; it decides when the PC goes off.");
            writer.WriteDictionaryEnd(options);
            return writer.CreateMessage();
        }

        static MessageBuffer CloseRequestCall(Connection connection, string request)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: "org.freedesktop.portal.Desktop", path: request,
                @interface: "org.freedesktop.portal.Request", member: "Close");
            return writer.CreateMessage();
        }

        // ----- keyboard and mouse activity -----

        enum IdleSource { None, Mutter, ScreenSaver, X11 }

        static IdleSource idleSource;
        static Connection idleConnection;
        static IntPtr xDisplay, xInfo;

        /// <summary>
        /// Finds a way to read how long the keyboard and mouse have been idle:
        /// GNOME's idle monitor, the screensaver service (KDE and others), or on
        /// an X11 session the X screensaver extension. False if none works here.
        /// </summary>
        public static async Task<bool> ProbeIdleAsync()
        {
            try
            {
                idleConnection = new Connection(Address.Session);
                await idleConnection.ConnectAsync();
                foreach (var source in new[] { IdleSource.Mutter, IdleSource.ScreenSaver })
                {
                    idleSource = source;
                    if (await IdleMillisecondsAsync() != null) return true;
                }
            }
            catch (Exception) { }
            idleSource = IdleSource.None;

            // On Wayland the X extension only sees X apps, so it would miss most input.
            if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") != "wayland" && OpenX11())
            {
                idleSource = IdleSource.X11;
                return true;
            }
            return false;
        }

        /// <summary>Milliseconds since the last keyboard or mouse input, or null if it can't be read.</summary>
        public static async Task<double?> IdleMillisecondsAsync()
        {
            try
            {
                switch (idleSource)
                {
                    case IdleSource.Mutter:
                        return await idleConnection.CallMethodAsync(IdleCall(idleConnection, "org.gnome.Mutter.IdleMonitor",
                                "/org/gnome/Mutter/IdleMonitor/Core", "org.gnome.Mutter.IdleMonitor", "GetIdletime"),
                            (Message message, object state) => (double)message.GetBodyReader().ReadUInt64());
                    case IdleSource.ScreenSaver:   // KDE answers in milliseconds
                        return await idleConnection.CallMethodAsync(IdleCall(idleConnection, "org.freedesktop.ScreenSaver",
                                "/org/freedesktop/ScreenSaver", "org.freedesktop.ScreenSaver", "GetSessionIdleTime"),
                            (Message message, object state) => (double)message.GetBodyReader().ReadUInt32());
                    case IdleSource.X11:
                        return XScreenSaverQueryInfo(xDisplay, XDefaultRootWindow(xDisplay), xInfo) != 0
                            ? Marshal.ReadInt64(xInfo, 24) : null;   // XScreenSaverInfo.idle
                }
            }
            catch (Exception) { }
            return null;
        }

        static MessageBuffer IdleCall(Connection connection, string destination, string path, string @interface, string member)
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: destination, path: path, @interface: @interface, member: member);
            return writer.CreateMessage();
        }

        static bool OpenX11()
        {
            try
            {
                xDisplay = XOpenDisplay(IntPtr.Zero);
                if (xDisplay == IntPtr.Zero) return false;
                xInfo = XScreenSaverAllocInfo();
                return xInfo != IntPtr.Zero && XScreenSaverQueryInfo(xDisplay, XDefaultRootWindow(xDisplay), xInfo) != 0;
            }
            catch (Exception) { return false; }   // libXss not installed
        }

        [DllImport("libX11.so.6")] static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport("libX11.so.6")] static extern IntPtr XDefaultRootWindow(IntPtr display);
        [DllImport("libXss.so.1")] static extern IntPtr XScreenSaverAllocInfo();
        [DllImport("libXss.so.1")] static extern int XScreenSaverQueryInfo(IntPtr display, IntPtr drawable, IntPtr info);

        // ----- sounds -----

        static readonly System.Collections.Generic.Dictionary<string, string> soundFiles = new();

        /// <summary>Plays the bundled final-warning chime with whichever player the system has.</summary>
        public static void PlayWarningSound() => PlaySound("warning");

        /// <summary>The softer heads-up chime.</summary>
        public static void PlayHeadsUpSound() => PlaySound("heads-up");

        static void PlaySound(string name)
        {
            string soundFile;
            try
            {
                if (!soundFiles.TryGetValue(name, out soundFile))
                {
                    soundFile = Path.Combine(Path.GetTempPath(), $"dead-mans-switch-{name}-{Environment.UserName}.wav");
                    using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream($"DeadMansSwitch.{name}.wav");
                    using var file = File.Create(soundFile);
                    source.CopyTo(file);
                    soundFiles[name] = soundFile;
                }
            }
            catch (Exception) { return; }

            foreach (var player in new[] { "pw-play", "paplay", "aplay" })
            {
                try
                {
                    var start = new ProcessStartInfo(player) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                    start.ArgumentList.Add(soundFile);
                    Process.Start(start);
                    return;
                }
                catch (Win32Exception) { }   // not installed; try the next one
            }
        }
    }
}
