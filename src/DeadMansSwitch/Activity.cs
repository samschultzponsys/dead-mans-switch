using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DeadMansSwitch
{
    /// <summary>When the mouse and the keyboard were last used. Any is either; null when unknown.</summary>
    public readonly record struct InputTimes(DateTime? Mouse, DateTime? Keyboard, DateTime? Any);

    /// <summary>
    /// Watches for keyboard and mouse use anywhere on the desktop, for "activity
    /// resets the timer". Where the system says which device was used (Windows
    /// Raw Input; X11's XInput2), mouse and keyboard are told apart. Wayland
    /// desktops (GNOME, KDE) only say how long since any input, so there any
    /// use counts. Only the time of the last input is kept, never what it was.
    /// </summary>
    static class Activity
    {
        static long mouseTicks, keyboardTicks;   // DateTime ticks, written by the input source

        /// <summary>Some kind of activity can be read here.</summary>
        public static bool Available { get; private set; }

        /// <summary>Mouse and keyboard can be told apart here.</summary>
        public static bool PerDevice { get; private set; }

        public static void NoteMouse() => Interlocked.Exchange(ref mouseTicks, DateTime.UtcNow.Ticks);
        public static void NoteKeyboard() => Interlocked.Exchange(ref keyboardTicks, DateTime.UtcNow.Ticks);

        /// <summary>Windows: called once the window is registered for Raw Input (or wasn't).</summary>
        public static void SetWindowsRawInput(bool registered) => PerDevice = registered;

        /// <summary>Finds the best way to see activity on this system.</summary>
        public static async Task ProbeAsync()
        {
            if (OperatingSystem.IsWindows()) { Available = true; return; }   // GetLastInputInfo always works
            if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") != "wayland" && X11Watcher.Start())
            {
                Available = PerDevice = true;
                return;
            }
            Available = await LinuxDesktop.ProbeIdleAsync();
        }

        public static async Task<InputTimes> ReadAsync()
        {
            if (PerDevice)
            {
                DateTime? mouse = Read(ref mouseTicks), keyboard = Read(ref keyboardTicks);
                return new InputTimes(mouse, keyboard, Max(mouse, keyboard));
            }
            double? idle = await Platform.IdleMillisecondsAsync();
            return new InputTimes(null, null, idle is double ms ? DateTime.UtcNow.AddMilliseconds(-ms) : null);
        }

        static DateTime? Read(ref long ticks)
        {
            long t = Interlocked.Read(ref ticks);
            return t == 0 ? null : new DateTime(t);
        }

        static DateTime? Max(DateTime? a, DateTime? b) => a == null ? b : b == null ? a : (a > b ? a : b);

        /// <summary>
        /// Raw input events (XInput2) for the whole X11 desktop, read on a
        /// background thread with its own connection to the X server.
        /// </summary>
        static class X11Watcher
        {
            const int GenericEvent = 35;
            const int XI_RawKeyPress = 13, XI_RawButtonPress = 15, XI_RawMotion = 17;
            const int XIAllMasterDevices = 1;

            [StructLayout(LayoutKind.Sequential)]
            struct XIEventMask { public int DeviceId; public int MaskLen; public IntPtr Mask; }

            [DllImport("libX11.so.6")] static extern IntPtr XOpenDisplay(IntPtr name);
            [DllImport("libX11.so.6")] static extern IntPtr XDefaultRootWindow(IntPtr display);
            [DllImport("libX11.so.6")] static extern int XQueryExtension(IntPtr display, string name, out int opcode, out int firstEvent, out int firstError);
            [DllImport("libX11.so.6")] static extern int XNextEvent(IntPtr display, IntPtr eventReturn);
            [DllImport("libX11.so.6")] static extern int XFlush(IntPtr display);
            [DllImport("libXi.so.6")] static extern int XIQueryVersion(IntPtr display, ref int major, ref int minor);
            [DllImport("libXi.so.6")] static extern int XISelectEvents(IntPtr display, IntPtr window, ref XIEventMask masks, int count);

            public static bool Start()
            {
                try
                {
                    IntPtr display = XOpenDisplay(IntPtr.Zero);
                    if (display == IntPtr.Zero) return false;
                    if (XQueryExtension(display, "XInputExtension", out int opcode, out _, out _) == 0) return false;
                    int major = 2, minor = 2;
                    if (XIQueryVersion(display, ref major, ref minor) != 0) return false;

                    var bits = new byte[4];
                    foreach (int e in new[] { XI_RawKeyPress, XI_RawButtonPress, XI_RawMotion }) bits[e >> 3] |= (byte)(1 << (e & 7));
                    IntPtr maskBytes = Marshal.AllocHGlobal(bits.Length);   // kept for the life of the app
                    Marshal.Copy(bits, 0, maskBytes, bits.Length);
                    var mask = new XIEventMask { DeviceId = XIAllMasterDevices, MaskLen = bits.Length, Mask = maskBytes };
                    XISelectEvents(display, XDefaultRootWindow(display), ref mask, 1);
                    XFlush(display);

                    var thread = new Thread(() => Loop(display, opcode)) { IsBackground = true, Name = "X11 activity" };
                    thread.Start();
                    return true;
                }
                catch (Exception) { return false; }   // libXi missing, no X server
            }

            static void Loop(IntPtr display, int opcode)
            {
                IntPtr ev = Marshal.AllocHGlobal(192);   // sizeof(XEvent) on 64-bit
                try
                {
                    while (true)
                    {
                        XNextEvent(display, ev);
                        // XGenericEventCookie: type at 0, extension at 32, evtype at 36.
                        if (Marshal.ReadInt32(ev, 0) != GenericEvent || Marshal.ReadInt32(ev, 32) != opcode) continue;
                        int type = Marshal.ReadInt32(ev, 36);
                        if (type == XI_RawKeyPress) NoteKeyboard();
                        else if (type == XI_RawButtonPress || type == XI_RawMotion) NoteMouse();
                    }
                }
                catch (Exception) { PerDevice = false; }   // connection lost
            }
        }
    }
}
