using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeadMansSwitch
{
    /// <summary>Win32 calls used on Windows only (see <see cref="Platform"/>).</summary>
    [SupportedOSPlatform("windows")]
    static class WindowsNative
    {
        const byte VK_MENU = 0x12;   // Alt
        const uint KEYEVENTF_KEYUP = 0x2;
        const uint MOD_NOREPEAT = 0x4000;
        const uint VK_SPACE = 0x20;
        const uint MB_ICONEXCLAMATION = 0x30;
        const uint MB_ICONASTERISK = 0x40;
        const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1;
        const int SW_SHOWNOACTIVATE = 4;
        const uint FLASHW_TRAY = 0x2, FLASHW_TIMERNOFG = 0xC;

        public const uint WM_SYSCOMMAND = 0x0112;
        public const int SC_KEYMENU = 0xF100;   // keyboard menu mode, entered on a lone Alt tap
        public const uint WM_HOTKEY = 0x0312;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [DllImport("user32.dll")]
        static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool MessageBeep(uint uType);

        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint esFlags);

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [StructLayout(LayoutKind.Sequential)]
        struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        public const uint WM_INPUT = 0x00FF;
        const uint RIDEV_INPUTSINK = 0x100, RID_HEADER = 0x10000005;
        const uint RIM_TYPEMOUSE = 0, RIM_TYPEKEYBOARD = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public uint dwFlags; public IntPtr hwndTarget; }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER { public uint dwType; public uint dwSize; public IntPtr hDevice; public IntPtr wParam; }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr hRawInput, uint command, out RAWINPUTHEADER data, ref uint size, uint headerSize);

        /// <summary>
        /// Asks for Raw Input from every mouse and keyboard, even while another
        /// app has the focus, so mouse and keyboard use can be told apart. Only
        /// which kind of device was used is read, never keys or positions.
        /// </summary>
        public static bool RegisterRawInput(IntPtr hWnd)
        {
            var devices = new[]
            {
                new RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = RIDEV_INPUTSINK, hwndTarget = hWnd },   // mouse
                new RAWINPUTDEVICE { usUsagePage = 1, usUsage = 6, dwFlags = RIDEV_INPUTSINK, hwndTarget = hWnd },   // keyboard
            };
            return RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        /// <summary>For WM_INPUT: true for a mouse, false for a keyboard, null for anything else.</summary>
        public static bool? RawInputIsMouse(IntPtr lParam)
        {
            uint size = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            if (GetRawInputData(lParam, RID_HEADER, out var header, ref size, size) == unchecked((uint)-1)) return null;
            return header.dwType == RIM_TYPEMOUSE ? true : header.dwType == RIM_TYPEKEYBOARD ? false : null;
        }

        /// <summary>
        /// Keeps Windows from sleeping on its own while on (the screen can still
        /// turn off). Applies to the calling thread, so always called from the UI thread.
        /// </summary>
        public static void KeepAwake(bool on) =>
            SetThreadExecutionState(on ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);

        /// <summary>Milliseconds since the last keyboard or mouse input anywhere in the session.</summary>
        public static double? IdleMilliseconds()
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return null;
            return unchecked((uint)Environment.TickCount - info.dwTime);   // both wrap every 49.7 days
        }

        /// <summary>Restores a minimized window without taking the keyboard from the app in use.</summary>
        public static void RestoreWithoutFocus(IntPtr hWnd) => ShowWindow(hWnd, SW_SHOWNOACTIVATE);

        /// <summary>Flashes the taskbar button until the window is next used.</summary>
        public static void Flash(IntPtr hWnd)
        {
            var info = new FLASHWINFO { hwnd = hWnd, dwFlags = FLASHW_TRAY | FLASHW_TIMERNOFG };
            info.cbSize = (uint)Marshal.SizeOf<FLASHWINFO>();
            FlashWindowEx(ref info);
        }

        /// <summary>The system's softer "information" sound, for the heads-up.</summary>
        public static void SoftBeep() => MessageBeep(MB_ICONASTERISK);

        /// <summary>
        /// Claims the Space key system-wide: while registered, Space presses in
        /// any app arrive at hWnd as WM_HOTKEY instead. False if another app
        /// already holds it.
        /// </summary>
        public static bool ClaimSpace(IntPtr hWnd, int id) => RegisterHotKey(hWnd, id, MOD_NOREPEAT, VK_SPACE);

        public static void ReleaseSpace(IntPtr hWnd, int id) => UnregisterHotKey(hWnd, id);

        /// <summary>The system's own warning sound.</summary>
        public static void Beep() => MessageBeep(MB_ICONEXCLAMATION);

        /// <summary>
        /// Makes hWnd the foreground window even though another app has it.
        /// Windows normally refuses that, but allows it while this thread shares
        /// input with the foreground window's thread. As a last resort it taps
        /// Alt, which also unlocks the foreground; that is only done while
        /// another window is in front, because an Alt tap that reaches our own
        /// window puts it into menu mode and swallows the next key.
        /// </summary>
        public static void ForceForeground(IntPtr hWnd)
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == hWnd) return;

            uint theirs = GetWindowThreadProcessId(foreground, IntPtr.Zero), ours = GetCurrentThreadId();
            bool attached = theirs != 0 && theirs != ours && AttachThreadInput(ours, theirs, true);
            try
            {
                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attached) AttachThreadInput(ours, theirs, false);
            }

            if (GetForegroundWindow() != hWnd)
            {
                keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
                keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                SetForegroundWindow(hWnd);
            }
        }
    }
}
