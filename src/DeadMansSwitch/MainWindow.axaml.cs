using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace DeadMansSwitch
{
    /// <summary>
    /// The timer window. Runs the two phases: a check period the user resets
    /// with "I'm here" (and can pause), then a final warning that ends in the
    /// configured shutdown/restart/hibernate.
    /// </summary>
    public partial class MainWindow : Window
    {
        enum Phase { Check, Warn }
        enum Confirm { None, Pause, Quit }

        const int FrameMs = 50;            // redraws the ring and runs the phase logic
        const int RefrontEveryMs = 2000;   // during the warning, pull the window forward this often
        const double RingSize = 232, RingThickness = 14;
        const int SpaceHotkeyId = 1;
        const double HeadsUpSeconds = 30;      // the heads-up comes this long before a check runs out
        const int ActivityPollMs = 1000;       // how often keyboard and mouse use is checked
        const double SliderStepSeconds = 30;   // the slider snaps to half minutes
        const double SliderThumbHalf = 10;     // Fluent's slider thumb is 20 wide; values run between its centres
        static readonly int[] TickMinuteSteps = { 1, 2, 5, 10, 15, 30, 60, 120, 240 };
        static readonly IBrush MinuteTick = new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x7B));
        static readonly IBrush HalfMinuteTick = new SolidColorBrush(Color.FromRgb(0x45, 0x49, 0x53));
        static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

        static readonly Color NormalBg = Color.FromRgb(0x16, 0x18, 0x1D);
        static readonly Color WarnBg = Color.FromRgb(0x33, 0x14, 0x16);
        static readonly IBrush GreenRing = new SolidColorBrush(Color.FromRgb(0x2E, 0xCC, 0x71));
        static readonly IBrush RedRing = new SolidColorBrush(Color.FromRgb(0xE7, 0x4C, 0x3C));
        static readonly IBrush PausedRing = new SolidColorBrush(Color.FromRgb(0x5A, 0x5F, 0x6B));
        static readonly IBrush Amber = new SolidColorBrush(Color.FromRgb(0xF5, 0xB0, 0x41));
        static readonly IBrush ErrorText = new SolidColorBrush(Color.FromRgb(0xF0, 0x8A, 0x7E));
        static readonly IBrush InfoText = new SolidColorBrush(Color.FromRgb(0x8B, 0x90, 0x9A));

        readonly Settings settings;
        readonly bool headless;   // --selftest/--screenshot: no real window, tray or hotkeys
        readonly DispatcherTimer timer, updateTimer, activityTimer;
        readonly List<Control> panels;

        Phase phase;
        DateTime deadline, lastFront;
        double phaseSeconds;
        bool failed;           // the end action couldn't run; the error stays on screen
        bool paused;
        double pausedRemaining;
        bool quitting;
        bool spaceClaimed;     // Space is a system-wide hotkey for this window (Windows, final warning only)
        bool removeTokenOnSave;
        Confirm pendingConfirm;
        UpdateInfo update;
        TrayIcon tray;
        NativeMenuItem trayPauseItem;
        Control currentPanel;
        bool headsUpDone;      // the heads-up for this check was given
        bool keptAwake;        // the system was asked not to sleep
        bool readingActivity;
        DateTime activityBaseline;   // input after this counts; moved on by every reset
        bool syncingSlider;    // the slider is being moved to follow the countdown, not by the user
        bool draggingSlider;

        public MainWindow() : this(new Settings(), headless: true) { }   // for the XAML previewer

        public MainWindow(Settings settings, bool headless = false)
        {
            this.settings = settings;
            this.headless = headless;
            Updater.Token = settings.GitHubToken;
            InitializeComponent();

            panels = new List<Control> { MainPanel, SettingsPanel, ChangelogPanel, AskTrayPanel, ConfirmPanel, CopiesPanel };
            ShowPanel(MainPanel);
            VersionBtn.Content = "v" + Updater.Current;
            if (!Platform.TraySupported)
            {
                TrayBox.IsEnabled = false;
                TrayNote.IsVisible = true;
                TrayNote.Text = "Your desktop doesn't show tray icons. On GNOME, install the AppIndicator extension.";
            }

            TitleBar.PointerPressed += (s, e) =>
            {
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            MinBtn.Click += (s, e) => WindowState = WindowState.Minimized;
            CloseBtn.Click += (s, e) => RequestClose();
            StopBtn.Click += (s, e) => AskToConfirm(Confirm.Quit);
            SettingsBtn.Click += (s, e) => ToggleSettings();
            BackBtn.Click += (s, e) => ShowPanel(MainPanel);
            SaveBtn.Click += async (s, e) => await SaveSettings();
            ResetBtn.Click += (s, e) =>
            {
                FillSettingsForm(new Settings());
                SetSettingsMessage("Defaults filled in. Click Save to keep them.", error: false);
            };
            RemoveTokenBtn.Click += (s, e) =>
            {
                removeTokenOnSave = true;
                TokenBox.Text = "";
                ShowTokenState();
            };
            ChangelogCloseBtn.Click += (s, e) => ShowPanel(MainPanel);
            TrayYesBtn.Click += (s, e) => AnswerTrayQuestion(true);
            TrayNoBtn.Click += (s, e) => AnswerTrayQuestion(false);
            ConfirmYesBtn.Click += (s, e) => ConfirmYes();
            ConfirmNoBtn.Click += (s, e) => ShowPanel(MainPanel);
            VersionBtn.Click += (s, e) => ShowChangelog();
            ExtendBtn.Click += (s, e) => ImHere();
            PauseBtn.Click += (s, e) => PauseOrResume();
            UpdateBtn.Click += async (s, e) => await InstallUpdate();

            TimeSlider.ValueChanged += (s, e) => { if (!syncingSlider) SetRemainingFromSlider(e.NewValue); };
            TimeSlider.AddHandler(PointerPressedEvent, (s, e) => draggingSlider = true, RoutingStrategies.Tunnel, handledEventsToo: true);
            TimeSlider.AddHandler(PointerReleasedEvent, (s, e) => draggingSlider = false, RoutingStrategies.Tunnel, handledEventsToo: true);
            TimeSlider.PointerCaptureLost += (s, e) => draggingSlider = false;
            TimeTicks.SizeChanged += (s, e) => DrawTicks();
            ChangelogUpdateBtn.Click += async (s, e) => await InstallUpdate();
            CopiesBtn.Click += async (s, e) => await CheckOtherCopies(asked: true);
            CopiesNotNowBtn.Click += (s, e) => CopiesNotNow();
            CopiesRemoveBtn.Click += async (s, e) => await RemoveOtherCopies();

            // Seen before the focused control gets it, so these work wherever focus is.
            AddHandler(KeyDownEvent, (s, e) =>
            {
                if ((e.Key == Key.Space || e.Key == Key.Enter) && phase == Phase.Warn && !failed) { ImHere(); e.Handled = true; }
                else if (e.Key == Key.Escape && currentPanel == ConfirmPanel) { ShowPanel(MainPanel); e.Handled = true; }
            }, RoutingStrategies.Tunnel);

            Closing += (s, e) =>
            {
                if (quitting) return;
                if (e.CloseReason == WindowCloseReason.OSShutdown) { AppLog.Write("The system is shutting down or signing out"); return; }
                e.Cancel = true;   // Alt+F4 and the taskbar's Close follow the same rules as the × button
                RequestClose();
            };

            if (OperatingSystem.IsWindows() && !headless) HookWindowsMessages();

            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FrameMs) };
            timer.Tick += (s, e) => Tick();
            updateTimer = new DispatcherTimer { Interval = UpdateCheckInterval };
            updateTimer.Tick += async (s, e) => await CheckForUpdate();
            activityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ActivityPollMs) };
            activityTimer.Tick += async (s, e) => await CheckActivity();
            MouseBox.IsCheckedChanged += (s, e) => ShowActivityAvailability();
            KeyboardBox.IsCheckedChanged += (s, e) => ShowActivityAvailability();
            ShowActivityAvailability();

            if (!headless && settings.CloseToTray == true && Platform.TraySupported) EnsureTray();

            StartCheck();
            Opened += async (s, e) =>
            {
                FitToSystem();
                timer.Start();
                if (headless) return;
                if (OperatingSystem.IsWindows())
                    Activity.SetWindowsRawInput(TryGetPlatformHandle()?.Handle is IntPtr h && WindowsNative.RegisterRawInput(h));
                _ = ProbeActivity();
                _ = CheckOtherCopiesSoon();

                // First start of this version: show what changed.
                string current = Updater.Current.ToString();
                if (settings.SeenChangelogFor != current)
                {
                    settings.SeenChangelogFor = current;
                    TrySave();
                    ShowChangelog();
                }
                if (settings.CheckForUpdates == true)
                {
                    await CheckForUpdate(atLaunch: true);
                    updateTimer.Start();
                }
            };
            Closed += (s, e) =>
            {
                timer.Stop();
                updateTimer.Stop();
                activityTimer.Stop();
                if (keptAwake) Platform.SetKeepAwake(false);   // also ends with the process; this is just tidy
                RemoveTray();
            };
        }

        /// <summary>Without a compositor a transparent window shows black corners, so drop the shadow and rounding there.</summary>
        void FitToSystem()
        {
            if (headless || ActualTransparencyLevel != WindowTransparencyLevel.None) return;
            Frame.Margin = new Thickness(0);
            Root.CornerRadius = new CornerRadius(0);
            Root.BoxShadow = default;
        }

        /// <summary>
        /// Windows only: Space as a hotkey during the warning, and no keyboard
        /// menu mode (a lone Alt tap), which would swallow the next key.
        /// </summary>
        void HookWindowsMessages()
        {
            Win32Properties.AddWndProcHookCallback(this, (IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
                if (msg == WindowsNative.WM_INPUT)
                {
                    bool? mouse = WindowsNative.RawInputIsMouse(lParam);
                    if (mouse == true) Activity.NoteMouse();
                    else if (mouse == false) Activity.NoteKeyboard();
                }
                else if (msg == WindowsNative.WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == WindowsNative.SC_KEYMENU)
                    handled = true;
                else if (msg == WindowsNative.WM_HOTKEY && wParam.ToInt64() == SpaceHotkeyId)
                {
                    if (phase == Phase.Warn && !failed) ImHere();
                    handled = true;
                }
                return IntPtr.Zero;
            });
        }

        string ActionVerb => settings.EndAction switch
        {
            EndAction.Restart => "restart",
            EndAction.Hibernate => "hibernate",
            _ => "shut down",
        };

        string ActionNoun => settings.EndAction switch
        {
            EndAction.Restart => "restart",
            EndAction.Hibernate => "hibernation",
            _ => "shutdown",
        };

        void TrySave()
        {
            try { settings.Save(); }
            catch (Exception) { }   // only bookkeeping (what was already shown); not worth interrupting for
        }

        // ----- phases -----

        void ImHere()
        {
            if (phase == Phase.Warn && !failed) AppLog.Write("The warning was answered");
            StartCheck();
            timer.Start();
        }

        void StartCheck()
        {
            ReleaseSpace();
            phase = Phase.Check;
            failed = false;
            paused = false;
            phaseSeconds = settings.CheckMinutes.Value * 60;
            deadline = DateTime.UtcNow.AddSeconds(phaseSeconds);
            Root.Background = new SolidColorBrush(NormalBg);
            ExtendBtn.Content = "I'm here";
            PauseBtn.IsVisible = true;
            TimeSliderBox.IsEnabled = true;
            TimeSliderBox.Opacity = 1;
            TimeSlider.Maximum = phaseSeconds;
            TimeSliderMax.Text = FormatClock((int)phaseSeconds);
            DrawTicks();
            headsUpDone = false;
            activityBaseline = DateTime.UtcNow;
            FillRow(StopBtn, alone: false, column: 2);
            ShowPauseState();
            _ = UpdateKeepAwake();
            UpdateActivityTimer();
            Refresh();
            if (copiesWaiting && currentPanel == MainPanel) ShowPanel(MainPanel);   // after a final warning
        }

        void StartWarning()
        {
            phase = Phase.Warn;
            paused = false;
            AppLog.Write($"No answer: final {settings.WarnSeconds}-second warning before the {ActionNoun.ToLowerInvariant()}");
            phaseSeconds = settings.WarnSeconds.Value;
            deadline = DateTime.UtcNow.AddSeconds(phaseSeconds);
            RingArc.Stroke = RedRing;
            Root.Background = new SolidColorBrush(WarnBg);
            ExtendBtn.Content = "I'm still here – keep it on";
            PauseBtn.IsVisible = false;
            TimeSliderBox.IsEnabled = false;   // the slider sets the check time; the warning can't be shortened or stretched
            TimeSliderBox.Opacity = 0.35;
            draggingSlider = false;
            FillRow(StopBtn, alone: true, column: 2);
            SetTrayPause(false, enabled: false);
            TimeLabel.Text = "seconds until " + ActionNoun;
            StatusText.Text = "Final warning. Press Space or click to keep it on.";
            ShowPanel(MainPanel);
            if (settings.PlaySound == true && !headless) Platform.PlayWarningSound();
            BringToFront();
            ClaimSpace();
            _ = UpdateKeepAwake();
            UpdateActivityTimer();
            Refresh();
        }

        void TogglePause()
        {
            if (phase != Phase.Check || failed) return;
            paused = !paused;
            AppLog.Write(paused ? "Paused" : "Resumed");
            if (paused) pausedRemaining = Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds);
            else { deadline = DateTime.UtcNow.AddSeconds(pausedRemaining); activityBaseline = DateTime.UtcNow; }
            ShowPauseState();
            _ = UpdateKeepAwake();
            UpdateActivityTimer();
            Refresh();
        }

        void ShowPauseState()
        {
            PauseIcon.Data = (Geometry)Application.Current.FindResource(paused ? "PlayIcon" : "PauseIcon");
            PauseText.Text = paused ? "Resume" : "Pause";
            RingArc.Stroke = paused ? PausedRing : GreenRing;
            TimeLabel.Text = paused ? "paused" : "until next check";
            StatusText.Text = paused
                ? "Paused. Nothing happens until you resume."
                : ActivityStatus()
                  + $"If nobody answers: {settings.WarnSeconds}-second warning, then {ActionNoun}.";
            SetTrayPause(paused, enabled: true);
        }

        void Tick()
        {
            if (!paused && !failed)
            {
                double remaining = (deadline - DateTime.UtcNow).TotalSeconds;
                if (phase == Phase.Check)
                {
                    if (remaining <= 0) StartWarning();
                    else if (remaining <= HeadsUpSeconds && !headsUpDone) GiveHeadsUp();
                }
                else
                {
                    if (remaining <= 0) { _ = RunEndAction(); return; }
                    if ((DateTime.UtcNow - lastFront).TotalMilliseconds >= RefrontEveryMs) BringToFront();
                }
            }
            Refresh();
        }

        async Task RunEndAction()
        {
            timer.Stop();
            activityTimer.Stop();
            ReleaseSpace();
            failed = true;            // until we know otherwise: no keeping awake, no activity resets
            await UpdateKeepAwake();  // let go first, so it can't stand in the way of hibernating
            string error = await Platform.RunEndActionAsync(settings.EndAction);
            if (error == null)
            {
                // Let the system close the app as part of shutting down. Quitting at the
                // same moment races its close request, and Avalonia then throws "already
                // shutting down". If the app is still here in a minute (the shutdown was
                // cancelled, or it was a hibernate), quit then.
                AppLog.Write($"The {ActionNoun.ToLowerInvariant()} was started");
                RemoveTray();
                DispatcherTimer.RunOnce(() => Quit($"the {ActionNoun.ToLowerInvariant()} was started a minute ago"), TimeSpan.FromMinutes(1));
                return;
            }
            AppLog.Write($"{ActionNoun} failed: {error}");

            // Stay open so the failure is seen rather than silently doing nothing.
            TimeText.Text = "!";
            TimeLabel.Text = ActionNoun + " failed";
            StatusText.Text = error;
            ExtendBtn.Content = "Start again";
            if (tray != null) tray.ToolTipText = "Dead Man's Switch - " + ActionNoun + " failed";
            BringToFront();
        }

        // ----- drawing -----

        void Refresh()
        {
            if (failed) return;
            double remaining = paused ? pausedRemaining : Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds);
            int whole = (int)Math.Ceiling(remaining);
            string text = phase == Phase.Check ? FormatClock(whole) : whole.ToString();
            if (TimeText.Text != text)
            {
                TimeText.Text = text;
                if (tray != null)
                    tray.ToolTipText = paused ? "Dead Man's Switch - paused"
                        : phase == Phase.Check ? $"Dead Man's Switch - {text} until next check"
                        : $"Dead Man's Switch - {text} s until {ActionNoun}";
            }
            DrawRing(phaseSeconds > 0 ? remaining / phaseSeconds : 0);
            if (!draggingSlider)
            {
                syncingSlider = true;
                TimeSlider.Value = phase == Phase.Check ? remaining : 0;
                syncingSlider = false;
            }
        }

        static string FormatClock(int seconds) =>
            seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60}:{seconds % 60:00}";

        /// <summary>
        /// The user moved the slider: the countdown continues from there, to the
        /// nearest half minute and never less than one, paused or not.
        /// </summary>
        void SetRemainingFromSlider(double value)
        {
            if (phase != Phase.Check || failed) return;
            double seconds = Math.Max(SliderStepSeconds, Math.Round(value / SliderStepSeconds) * SliderStepSeconds);
            seconds = Math.Min(seconds, phaseSeconds);
            if (paused) pausedRemaining = seconds;
            else deadline = DateTime.UtcNow.AddSeconds(seconds);
            headsUpDone = seconds <= HeadsUpSeconds;   // set that short on purpose: no chime straight away
            Refresh();
        }

        // ----- heads-up, keeping awake, keyboard and mouse activity -----

        /// <summary>Shortly before the check runs out: a soft chime, and the window comes back up without taking focus.</summary>
        void GiveHeadsUp()
        {
            headsUpDone = true;
            if (settings.HeadsUp != true || headless) return;
            if (settings.PlaySound == true) Platform.PlayHeadsUpSound();
            Platform.ShowWithoutFocus(this);
        }

        /// <summary>Holds off system sleep while the timer counts (check or warning), not while paused, failed or closing.</summary>
        Task UpdateKeepAwake()
        {
            bool want = settings.KeepAwake == true && !paused && !failed && !quitting && !headless;
            if (want == keptAwake) return Task.CompletedTask;
            keptAwake = want;
            return Platform.SetKeepAwake(want);
        }

        bool ActivityAvailable => headless || Activity.Available;   // headless: the self-test feeds readings
        bool PerDevice => headless || Activity.PerDevice;
        bool MouseOn => settings.ActivityMouse == true;
        bool KeyboardOn => settings.ActivityKeyboard == true;
        bool ActivityOn => MouseOn || KeyboardOn;
        bool NeedsBoth => MouseOn && KeyboardOn && settings.ActivityNeedsAll == true;

        async Task ProbeActivity()
        {
            await Activity.ProbeAsync();
            ShowActivityAvailability();
            if (phase == Phase.Check && !failed) ShowPauseState();
            UpdateActivityTimer();
        }

        /// <summary>The first part of the status line, saying what resets the timer.</summary>
        string ActivityStatus()
        {
            if (!ActivityOn || !ActivityAvailable) return "";
            if (!PerDevice || (MouseOn && KeyboardOn && !NeedsBoth)) return "Using the mouse or keyboard resets it. ";
            if (NeedsBoth) return "Using both the mouse and the keyboard resets it. ";
            return MouseOn ? "Using the mouse resets it. " : "Using the keyboard resets it. ";
        }

        void ShowActivityAvailability()
        {
            bool available = ActivityAvailable;
            MouseBox.IsEnabled = KeyboardBox.IsEnabled = available;
            NeedsGrid.IsEnabled = available && PerDevice && MouseBox.IsChecked == true && KeyboardBox.IsChecked == true;
            NeedsGrid.Opacity = NeedsGrid.IsEnabled ? 1 : 0.4;   // only means something with both ticked
            ActivityNote.Text = !available
                ? "Not available here: this desktop doesn't tell apps when the keyboard and mouse were last used."
                : !PerDevice
                ? "This desktop only tells apps that the mouse or keyboard was used, not which one (Wayland desktops keep that private), so here using either resets the timer."
                : "Moving, clicking or scrolling counts as the mouse; any key as the keyboard. With both ticked, choose whether either one is enough or both are needed. Watching a video or reading without touching anything doesn't count.";
        }

        void UpdateActivityTimer()
        {
            bool want = ActivityOn && ActivityAvailable && !paused && !failed && !headless;
            if (want) activityTimer.Start();
            else activityTimer.Stop();
        }

        async Task CheckActivity()
        {
            if (readingActivity) return;   // the last reading hasn't come back yet
            readingActivity = true;
            try { EvaluateActivity(await Activity.ReadAsync(), Activity.PerDevice); }
            finally { readingActivity = false; }
        }

        /// <summary>
        /// Resets the timer when the chosen devices were used since it last reset:
        /// either one, or with "Both needed", each of them. Where the system can't
        /// tell the devices apart, any input counts. Input in this window while
        /// the timer counts doesn't: that's someone using the slider (or about to
        /// click a button that resets it anyway).
        /// </summary>
        void EvaluateActivity(InputTimes times, bool perDevice)
        {
            if (!ActivityOn || paused || failed) return;
            var now = DateTime.UtcNow;
            if (phase == Phase.Check && (draggingSlider || (IsActive && (IsPointerOver || TimeSlider.IsFocused))))
            {
                activityBaseline = now;
                return;
            }
            bool Used(DateTime? when) => when is DateTime w && w > activityBaseline;
            bool reset;
            if (!perDevice) reset = Used(times.Any);
            else
            {
                bool mouse = MouseOn && Used(times.Mouse), keyboard = KeyboardOn && Used(times.Keyboard);
                reset = NeedsBoth ? mouse && keyboard : mouse || keyboard;
            }
            if (!reset) return;
            if (phase == Phase.Warn) { ImHere(); return; }
            deadline = now.AddSeconds(phaseSeconds);
            activityBaseline = now;
            headsUpDone = false;
            Refresh();
        }

        /// <summary>
        /// Notches under the slider: a tall one each minute and a short one each
        /// half minute. Long check intervals would pack them into a solid bar, so
        /// then the half minutes are left out and the tall ones spaced further apart.
        /// </summary>
        void DrawTicks()
        {
            double width = TimeTicks.Bounds.Width;
            int minutes = (int)Math.Round(TimeSlider.Maximum / 60);
            TimeTicks.Children.Clear();
            if (width <= 0 || minutes <= 0) return;

            double usable = width - 2 * SliderThumbHalf;
            double perMinute = usable / minutes;
            int step = Array.Find(TickMinuteSteps, n => n * perMinute >= 5);
            if (step == 0) step = TickMinuteSteps[^1];

            void Tick(double minute, double height, IBrush brush)
            {
                var mark = new Avalonia.Controls.Shapes.Rectangle { Width = 1, Height = height, Fill = brush };
                Canvas.SetLeft(mark, Math.Round(SliderThumbHalf + minute * perMinute - 0.5));
                TimeTicks.Children.Add(mark);
            }

            if (step == 1 && perMinute / 2 >= 4)
                for (int m = 0; m < minutes; m++) Tick(m + 0.5, 4, HalfMinuteTick);
            for (int m = 0; m <= minutes; m += step) Tick(m, 8, MinuteTick);
            if (minutes % step != 0) Tick(minutes, 8, MinuteTick);
        }

        /// <summary>Draws the remaining fraction as an arc running clockwise from 12 o'clock.</summary>
        void DrawRing(double fraction)
        {
            fraction = Math.Max(0, Math.Min(0.99999, fraction));
            double r = (RingSize - RingThickness) / 2, c = RingSize / 2;
            double angle = fraction * 2 * Math.PI;
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(new Point(c, c - r), isFilled: false);
                g.ArcTo(new Point(c + r * Math.Sin(angle), c - r * Math.Cos(angle)), new Size(r, r), 0,
                        isLargeArc: fraction > 0.5, SweepDirection.Clockwise);
                g.EndFigure(isClosed: false);
            }
            RingArc.Data = geometry;
            RingArc.IsVisible = fraction > 0;
        }

        // ----- window, tray and closing -----

        /// <summary>
        /// Shows one panel. The others stay in the layout (invisible and inert)
        /// so the window keeps the size of the largest instead of jumping.
        /// </summary>
        void ShowPanel(Control panel)
        {
            if (panel == MainPanel && copiesWaiting && phase == Phase.Check && !headless)
            {
                copiesWaiting = false;
                Dispatcher.UIThread.Post(async () => await CheckOtherCopies(asked: false));
            }
            currentPanel = panel;
            foreach (var p in panels)
            {
                bool on = p == panel;
                p.Opacity = on ? 1 : 0;
                p.IsHitTestVisible = on;
                p.IsEnabled = on;
                p.ZIndex = on ? 1 : 0;
            }
        }

        /// <summary>
        /// Two-button rows are 3-column grids (button, gap, button). When one
        /// button is hidden, the other takes the whole row instead of its column.
        /// </summary>
        static void FillRow(Button button, bool alone, int column)
        {
            Grid.SetColumn(button, alone ? 0 : column);
            Grid.SetColumnSpan(button, alone ? 3 : 1);
        }

        /// <summary>Shows the window, from the tray, minimized or behind other windows.</summary>
        public void ShowWindow()
        {
            if (headless) return;
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            MaybeShowReleaseNotes();
        }

        void BringToFront()
        {
            lastFront = DateTime.UtcNow;
            if (headless) return;
            Platform.BringToFront(this);
            ExtendBtn.Focus();
        }

        /// <summary>
        /// During the final warning, Space anywhere resets the timer, even when
        /// Windows won't let this window take the foreground. If another app
        /// already owns Space as a hotkey, the window's own key handling remains.
        /// On Linux, Space works while the window has the keyboard.
        /// </summary>
        void ClaimSpace()
        {
            if (headless || spaceClaimed || !OperatingSystem.IsWindows()) return;
            if (TryGetPlatformHandle()?.Handle is IntPtr hWnd)
                spaceClaimed = WindowsNative.ClaimSpace(hWnd, SpaceHotkeyId);
        }

        void ReleaseSpace()
        {
            if (!spaceClaimed || !OperatingSystem.IsWindows()) return;
            if (TryGetPlatformHandle()?.Handle is IntPtr hWnd) WindowsNative.ReleaseSpace(hWnd, SpaceHotkeyId);
            spaceClaimed = false;
        }

        void EnsureTray()
        {
            if (tray != null || headless) return;
            var open = new NativeMenuItem("Open");
            open.Click += (s, e) => ShowWindow();
            var imHere = new NativeMenuItem("I'm here (reset timer)");
            imHere.Click += (s, e) => ImHere();
            trayPauseItem = new NativeMenuItem("Pause");
            trayPauseItem.Click += (s, e) => PauseOrResume();
            var copies = new NativeMenuItem("Remove other copies…");
            copies.Click += async (s, e) => { ShowWindow(); await CheckOtherCopies(asked: true); };
            var quit = new NativeMenuItem("Stop timer and quit");
            quit.Click += (s, e) => AskToConfirm(Confirm.Quit);

            string icon = OperatingSystem.IsWindows() ? "icon.ico" : "icon.png";
            tray = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://DeadMansSwitch/Assets/" + icon))),
                ToolTipText = "Dead Man's Switch",
                Menu = new NativeMenu { open, imHere, trayPauseItem, new NativeMenuItemSeparator(), copies, quit },
                IsVisible = true,
            };
            tray.Clicked += (s, e) => ShowWindow();
            TrayIcon.SetIcons(Application.Current, new TrayIcons { tray });
            SetTrayPause(paused, enabled: phase == Phase.Check && !failed);
        }

        void RemoveTray()
        {
            if (tray == null) return;
            tray.IsVisible = false;
            TrayIcon.SetIcons(Application.Current, new TrayIcons());
            tray.Dispose();
            tray = null;
        }

        void SetTrayPause(bool isPaused, bool enabled)
        {
            if (trayPauseItem == null) return;
            trayPauseItem.Header = isPaused ? "Resume" : "Pause";
            trayPauseItem.IsEnabled = enabled;
        }

        /// <summary>The × button: hide to the tray or quit, asking the first time.</summary>
        void RequestClose()
        {
            if (!Platform.TraySupported) { AskToConfirm(Confirm.Quit); return; }
            switch (settings.CloseToTray)
            {
                case true: HideToTray(); break;
                case false: AskToConfirm(Confirm.Quit); break;
                default: ShowPanel(AskTrayPanel); break;
            }
        }

        void AnswerTrayQuestion(bool toTray)
        {
            settings.CloseToTray = toTray;
            TrySave();
            ShowPanel(MainPanel);
            if (toTray) HideToTray();
            else Quit("closed with the window's x button");
        }

        void HideToTray()
        {
            EnsureTray();
            ShowPanel(MainPanel);
            Hide();
            AppLog.Write("Window closed to the tray: the timer keeps running");
        }

        void Quit(string why)
        {
            if (!quitting) AppLog.Write("Quit: " + why);
            ReleaseSpace();
            quitting = true;
            _ = UpdateKeepAwake();
            RemoveTray();
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                try { desktop.Shutdown(); }
                catch (InvalidOperationException) { }   // the system is already closing the app
            }
            else Close();
        }

        /// <summary>Resume needs no confirmation; pausing does.</summary>
        void PauseOrResume()
        {
            if (paused) TogglePause();
            else AskToConfirm(Confirm.Pause);
        }

        /// <summary>
        /// Shows the confirmation for pausing or for stopping the timer and
        /// quitting, opening the window first if it's in the tray.
        /// </summary>
        void AskToConfirm(Confirm what)
        {
            if (what == Confirm.Pause && (phase != Phase.Check || failed)) return;
            ShowWindow();
            pendingConfirm = what;
            ConfirmYesBtn.Classes.Set("amber", what == Confirm.Pause);
            ConfirmYesBtn.Classes.Set("red", what == Confirm.Quit);
            if (what == Confirm.Pause)
            {
                ConfirmIcon.Data = (Geometry)Application.Current.FindResource("PauseIcon");
                ConfirmIcon.Stroke = Amber;
                ConfirmTitle.Text = "Pause the timer?";
                ConfirmText.Text = $"While it's paused, the PC won't {ActionVerb} no matter how long nobody answers. Resume any time.";
                ConfirmYesBtn.Content = "Pause the timer";
            }
            else
            {
                ConfirmIcon.Data = (Geometry)Application.Current.FindResource("StopIcon");
                ConfirmIcon.Stroke = RedRing;
                ConfirmTitle.Text = "Stop the timer and quit?";
                ConfirmText.Text = $"Dead Man's Switch will close, and the PC won't {ActionVerb} when the time runs out.";
                ConfirmYesBtn.Content = "Stop and quit";
            }
            ShowPanel(ConfirmPanel);
        }

        void ConfirmYes()
        {
            var what = pendingConfirm;
            pendingConfirm = Confirm.None;
            ShowPanel(MainPanel);
            if (what == Confirm.Pause && !paused) TogglePause();   // ignored if the warning started meanwhile
            else if (what == Confirm.Quit) Quit("Stop and quit");
        }

        // ----- settings -----

        void ToggleSettings()
        {
            if (phase == Phase.Warn) return;   // the warning keeps the "I'm here" button on screen
            if (currentPanel == SettingsPanel) { ShowPanel(MainPanel); return; }
            FillSettingsForm(settings);
            removeTokenOnSave = false;
            TokenBox.Text = "";
            ShowTokenState();
            SettingsMsg.Text = "";
            SettingsScroll.Offset = default;
            ShowPanel(SettingsPanel);
        }

        /// <summary>The token itself is never shown; the box is for typing a new one.</summary>
        void ShowTokenState()
        {
            bool saved = settings.GitHubToken != null && !removeTokenOnSave;
            string storage = OperatingSystem.IsWindows()
                ? "stored encrypted for your Windows account"
                : "stored in your settings file, readable only by you";
            TokenStatus.Text = saved
                ? "A token is saved. Paste a new one to replace it."
                : removeTokenOnSave
                    ? "The saved token will be removed when you save."
                    : "Only needed if the repository is private, or GitHub starts limiting update checks. "
                      + $"It's checked with GitHub when you save, and {storage}.";
            RemoveTokenBtn.IsVisible = saved;
        }

        void FillSettingsForm(Settings from)
        {
            CheckMinBox.Text = from.CheckMinutes.ToString();
            WarnSecBox.Text = from.WarnSeconds.ToString();
            ShutdownOpt.IsChecked = from.EndAction == EndAction.Shutdown;
            RestartOpt.IsChecked = from.EndAction == EndAction.Restart;
            HibernateOpt.IsChecked = from.EndAction == EndAction.Hibernate;
            SoundBox.IsChecked = from.PlaySound;
            KeepAwakeBox.IsChecked = from.KeepAwake;
            MouseBox.IsChecked = from.ActivityMouse == true;
            KeyboardBox.IsChecked = from.ActivityKeyboard == true;
            BothOpt.IsChecked = from.ActivityNeedsAll == true;
            EitherOpt.IsChecked = from.ActivityNeedsAll != true;
            HeadsUpBox.IsChecked = from.HeadsUp;
            TrayBox.IsChecked = from.CloseToTray == true && Platform.TraySupported;
            UpdatesBox.IsChecked = from.CheckForUpdates;
            AutoInstallBox.IsChecked = from.AutoInstallUpdates;
        }

        void SetSettingsMessage(string text, bool error)
        {
            SettingsMsg.Foreground = error ? ErrorText : InfoText;
            SettingsMsg.Text = text;
        }

        async Task SaveSettings()
        {
            if (!int.TryParse(CheckMinBox.Text?.Trim(), out int minutes) || !Settings.ValidCheckMinutes(minutes))
            {
                SetSettingsMessage($"Check interval must be {Settings.MinCheckMinutes}-{Settings.MaxCheckMinutes} minutes.", error: true);
                return;
            }
            if (!int.TryParse(WarnSecBox.Text?.Trim(), out int seconds) || !Settings.ValidWarnSeconds(seconds))
            {
                SetSettingsMessage($"Final warning must be {Settings.MinWarnSeconds}-{Settings.MaxWarnSeconds} seconds.", error: true);
                return;
            }

            // A new token is only kept if GitHub accepts it.
            string newToken = TokenBox.Text?.Trim() ?? "";
            if (newToken.Length > 0)
            {
                SetSettingsMessage("Checking the token with GitHub...", error: false);
                SaveBtn.IsEnabled = false;
                string problem = await Updater.TestTokenAsync(newToken);
                SaveBtn.IsEnabled = true;
                if (problem != null) { SetSettingsMessage(problem, error: true); return; }
            }

            settings.CheckMinutes = minutes;
            settings.WarnSeconds = seconds;
            settings.EndAction = RestartOpt.IsChecked == true ? EndAction.Restart
                               : HibernateOpt.IsChecked == true ? EndAction.Hibernate
                               : EndAction.Shutdown;
            settings.PlaySound = SoundBox.IsChecked == true;
            settings.KeepAwake = KeepAwakeBox.IsChecked == true;
            if (ActivityAvailable)
            {
                settings.ActivityMouse = MouseBox.IsChecked == true;
                settings.ActivityKeyboard = KeyboardBox.IsChecked == true;
                settings.ActivityNeedsAll = BothOpt.IsChecked == true;
                settings.ResetOnActivity = settings.ActivityMouse == true || settings.ActivityKeyboard == true;
            }
            settings.HeadsUp = HeadsUpBox.IsChecked == true;
            if (Platform.TraySupported) settings.CloseToTray = TrayBox.IsChecked == true;
            settings.CheckForUpdates = UpdatesBox.IsChecked == true;
            settings.AutoInstallUpdates = AutoInstallBox.IsChecked == true;
            if (newToken.Length > 0) settings.GitHubToken = newToken;
            else if (removeTokenOnSave) settings.GitHubToken = null;

            try { settings.Save(); }
            catch (Exception ex)
            {
                SetSettingsMessage("Couldn't save settings: " + ex.Message, error: true);
                return;
            }
            AppLog.Write($"Settings saved: check every {settings.CheckMinutes} min, {settings.WarnSeconds}-second warning, then {ActionNoun.ToLowerInvariant()}");

            Updater.Token = settings.GitHubToken;
            if (settings.CloseToTray == true && Platform.TraySupported) EnsureTray();
            else RemoveTray();
            if (settings.CheckForUpdates == true) updateTimer.Start();
            else updateTimer.Stop();

            ShowPanel(MainPanel);
            if (phase == Phase.Check) StartCheck();   // a warning in progress keeps its length
            else { _ = UpdateKeepAwake(); UpdateActivityTimer(); }
        }

        // ----- changelog and updates -----

        /// <summary>Shows notes for releases not installed yet (if any), then this version's changelog.</summary>
        void ShowChangelog()
        {
            if (phase == Phase.Warn) return;
            var markdown = new StringBuilder();
            foreach (var notes in update?.Notes ?? new List<ReleaseNotes>())
                markdown.Append($"## [{notes.Version}] - Available now\n\n{notes.Body}\n\n");
            markdown.Append(Changelog.Installed());
            Changelog.Render(ChangelogContent, markdown.ToString());

            ChangelogUpdateBtn.IsVisible = update != null;
            FillRow(ChangelogCloseBtn, alone: update == null, column: 0);
            if (update != null) ChangelogUpdateBtn.Content = (update.CanInstall ? "Update to " : "Get ") + update.Version;
            ChangelogScroll.Offset = default;
            ShowPanel(ChangelogPanel);
        }

        /// <summary>Shows a newer release's notes once, when the window is open and not busy.</summary>
        void MaybeShowReleaseNotes()
        {
            if (update == null || settings.SeenReleaseNotesFor == update.Version) return;
            if (!IsVisible || phase == Phase.Warn || currentPanel == SettingsPanel
                || currentPanel == AskTrayPanel || currentPanel == ConfirmPanel) return;
            settings.SeenReleaseNotesFor = update.Version;
            TrySave();
            ShowChangelog();
        }

        /// <summary>
        /// Looks for a newer release. At launch (with automatic installs on, and
        /// where this copy can install it) it's installed straight away;
        /// otherwise it's offered with a banner and its notes.
        /// </summary>
        async Task CheckForUpdate(bool atLaunch = false)
        {
            var found = await Updater.CheckAsync();
            if (found == null) return;
            update = found;
            if (atLaunch && settings.AutoInstallUpdates == true && update.CanInstall && phase == Phase.Check)
            {
                await InstallUpdate();
                return;
            }
            UpdateText.Text = $"Version {update.Version} is available.";
            UpdateBtn.Content = update.CanInstall ? "Update" : "Download";
            UpdateBanner.IsVisible = true;
            if (currentPanel == ChangelogPanel) ShowChangelog();   // add the new notes to what's showing
            if (IsVisible) MaybeShowReleaseNotes();
        }

        /// <summary>Installs the update, or opens its download page where this copy can't install it (a build run from a folder).</summary>
        async Task InstallUpdate()
        {
            if (update == null) return;
            if (!update.CanInstall)
            {
                await Launcher.LaunchUriAsync(new Uri(update.PageUrl));
                return;
            }
            UpdateBtn.IsEnabled = ChangelogUpdateBtn.IsEnabled = false;
            UpdateText.Text = $"Updating to {update.Version}...";
            UpdateBanner.IsVisible = true;
            try
            {
                AppLog.Write($"Installing version {update.Version}");
                await Updater.InstallAsync(update);
                Quit($"restarting as version {update.Version}");
            }
            catch (Exception ex)
            {
                UpdateText.Text = "Update failed: " + ex.Message;
                UpdateBanner.IsVisible = true;
                ShowPanel(MainPanel);
                UpdateBtn.IsEnabled = ChangelogUpdateBtn.IsEnabled = true;
            }
        }

        // ----- other copies of the app -----

        List<InstalledCopy> otherCopies;
        bool checkingCopies;
        bool copiesWaiting;   // found while something else was on screen; shown on the way back to the timer

        /// <summary>Shortly after start, offer to remove other installs (once per set of copies, unless asked again).</summary>
        async Task CheckOtherCopiesSoon()
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            await CheckOtherCopies(asked: false);
        }

        /// <summary>
        /// Lists every install and shows the other ones. Unasked, it stays quiet
        /// when there are none, when it can't tell which copy is running, when
        /// they were already turned down, or while something else is on screen.
        /// </summary>
        async Task CheckOtherCopies(bool asked)
        {
            if (checkingCopies) return;
            checkingCopies = true;
            try
            {
                if (asked) ShowCopies(null, null, "Looking for other copies…", "");
                var copies = await Copies.ListAsync();
                if (copies == null)
                {
                    if (asked) ShowCopies(null, null, "Other copies can't be looked for from here.",
                        "This Flatpak isn't allowed to run commands outside its sandbox. Check with 'flatpak list' in a terminal.");
                    return;
                }
                var current = copies.FirstOrDefault(c => c.IsCurrent);
                var others = copies.Where(c => !c.IsCurrent).ToList();
                if (!asked && (others.Count == 0 || current == null || Copies.Signature(others) == settings.DismissedCopies))
                    return;
                if (!asked && (currentPanel != MainPanel || phase != Phase.Check))
                {
                    // e.g. "What's new" opens on the first start of a version: wait until it's closed.
                    copiesWaiting = true;
                    return;
                }
                ShowCopiesFound(current, others);
            }
            finally { checkingCopies = false; }
        }

        void ShowCopiesFound(InstalledCopy current, List<InstalledCopy> others)
        {
            otherCopies = others;
            if (others.Count == 0)
                ShowCopies(current, others, "No other copies are installed.", "");
            else if (current == null)
                ShowCopies(current, others, "Dead Man's Switch is installed more than once:",
                    "It can't tell which of these is running (for example, a portable copy or one run from a folder), so it won't remove any.");
            else
                ShowCopies(current, others, "Dead Man's Switch is also installed another way. Each copy updates separately, so the others go out of date:",
                    "Removing them keeps your settings. Removing a system-wide copy or a package asks for your password.",
                    canRemove: true);
        }

        void ShowCopies(InstalledCopy current, List<InstalledCopy> others, string intro, string note, bool canRemove = false)
        {
            CopiesIntro.Text = intro;
            CopiesNote.Text = note;
            CopiesList.Children.Clear();
            void Row(string text, bool muted) => CopiesList.Children.Add(new TextBlock
            {
                Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Foreground = (IBrush)Application.Current.FindResource(muted ? "MutedBrush" : "TextBrush"),
            });
            foreach (var c in others ?? new List<InstalledCopy>()) Row("•  " + c, muted: false);
            if (current != null) Row($"Keeping this copy: {current}", muted: true);
            CopiesRemoveBtn.IsVisible = canRemove;
            CopiesRemoveBtn.IsEnabled = CopiesNotNowBtn.IsEnabled = true;
            CopiesNotNowBtn.Content = canRemove ? "Not now" : "Close";
            FillRow(CopiesNotNowBtn, alone: !canRemove, column: 0);
            if (currentPanel != CopiesPanel && phase == Phase.Check) ShowPanel(CopiesPanel);
        }

        void CopiesNotNow()
        {
            // Not asked again until the set of other copies changes.
            if (CopiesRemoveBtn.IsVisible && otherCopies?.Count > 0)
            {
                settings.DismissedCopies = Copies.Signature(otherCopies);
                TrySave();
            }
            ShowPanel(MainPanel);
        }

        async Task RemoveOtherCopies()
        {
            if (otherCopies == null || otherCopies.Count == 0) return;
            CopiesRemoveBtn.IsEnabled = CopiesNotNowBtn.IsEnabled = false;
            var problems = new List<string>();
            foreach (var copy in otherCopies)
            {
                CopiesNote.Text = $"Removing: {copy.Label}…";
                if (await Copies.RemoveAsync(copy) is string problem) problems.Add($"{copy.Label}: {problem}");
            }

            // Look again and say what's left.
            var after = await Copies.ListAsync() ?? new List<InstalledCopy>();
            var current = after.FirstOrDefault(c => c.IsCurrent);
            var left = after.Where(c => !c.IsCurrent).ToList();
            ShowCopies(current, left,
                left.Count == 0 ? "Done. This is now the only copy installed." : "Not everything could be removed. Still installed:",
                string.Join("\n", problems));
            otherCopies = left;
            if (left.Count > 0) settings.DismissedCopies = null;   // still there: ask again next time
        }

        // ----- CI helpers -----

        static InstalledCopy[] SampleCopies() => new[]
        {
            new InstalledCopy { Key = "flatpak:user", Label = "Flatpak, installed for you", Version = Updater.Current.ToString(), IsCurrent = true },
            new InstalledCopy { Key = "flatpak:system", Label = "Flatpak, installed for all users", Version = "1.6" },
            new InstalledCopy { Key = "deb", Label = ".deb package", Version = "1.7" },
        };

        /// <summary>
        /// Renders each state to a PNG (used by --screenshot, so CI and the
        /// README can show the UI). Runs on the headless platform.
        /// </summary>
        public void SaveScreenshots(string dir)
        {
            Root.Transitions = null;   // no fades mid-capture
            System.IO.Directory.CreateDirectory(dir);

            void Shot(string name, double secondsLeft)
            {
                if (paused) pausedRemaining = secondsLeft;
                else deadline = DateTime.UtcNow.AddSeconds(secondsLeft);
                Refresh();
                SaveWithTransparency(System.IO.Path.Combine(dir, name + ".png"));
            }

            StartCheck();
            Shot("check", phaseSeconds * 0.62);
            TogglePause();
            Shot("paused", phaseSeconds * 0.62);
            TogglePause();
            ToggleSettings();
            Shot("settings", phaseSeconds * 0.62);
            SettingsScroll.Offset = new Vector(0, 215);
            Shot("settings-while-running", phaseSeconds * 0.62);
            SettingsScroll.Offset = new Vector(0, 10_000);
            Shot("settings-updates", phaseSeconds * 0.62);
            ShowChangelog();
            Shot("changelog", phaseSeconds * 0.62);
            ShowPanel(AskTrayPanel);
            Shot("tray-question", phaseSeconds * 0.62);
            ShowCopiesFound(SampleCopies()[0], SampleCopies().Skip(1).ToList());
            Shot("other-copies", phaseSeconds * 0.62);
            AskToConfirm(Confirm.Pause);
            Shot("confirm-pause", phaseSeconds * 0.62);
            AskToConfirm(Confirm.Quit);
            Shot("confirm-quit", phaseSeconds * 0.62);
            StartWarning();
            Shot("warning", 23.4);
        }

        /// <summary>
        /// The headless renderer drops transparency, so the rounded corners and
        /// shadow would land on black. Capturing on black and on white gives it
        /// back: a pixel's alpha is how little it changed between the two.
        /// </summary>
        void SaveWithTransparency(string path)
        {
            PixelFormat format = PixelFormat.Rgba8888;
            byte[] Capture(IBrush background, out PixelSize size, out int stride)
            {
                Background = background;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var frame = this.CaptureRenderedFrame();
                using var pixels = frame.Lock();
                size = pixels.Size;
                stride = pixels.RowBytes;
                format = pixels.Format;   // channel order varies by platform; alpha math below doesn't care
                var bytes = new byte[stride * size.Height];
                Marshal.Copy(pixels.Address, bytes, 0, bytes.Length);
                return bytes;
            }

            byte[] onBlack = Capture(Brushes.Black, out var size, out int stride);
            byte[] onWhite = Capture(Brushes.White, out _, out _);
            Background = Brushes.Transparent;

            using var result = new WriteableBitmap(size, new Vector(96, 96), format, AlphaFormat.Unpremul);
            using (var target = result.Lock())
            {
                var row = new byte[size.Width * 4];
                for (int y = 0; y < size.Height; y++)
                {
                    for (int x = 0; x < size.Width; x++)
                    {
                        int i = y * stride + x * 4;   // 4 bytes per pixel, alpha last
                        int alpha = Math.Clamp(255 - (onWhite[i + 1] - onBlack[i + 1]), 0, 255);
                        for (int c = 0; c < 3; c++)
                            row[x * 4 + c] = alpha == 0 ? (byte)0 : (byte)Math.Min(255, onBlack[i + c] * 255 / alpha);
                        row[x * 4 + 3] = (byte)alpha;
                    }
                    Marshal.Copy(row, 0, target.Address + y * target.RowBytes, row.Length);
                }
            }
            result.Save(path);
        }

        /// <summary>Runs the phases and panels without a real window (used by --selftest).</summary>
        public void SelfTest()
        {
            StartCheck();
            PauseOrResume();
            if (paused || currentPanel != ConfirmPanel) throw new Exception("Pause didn't ask for confirmation.");
            ConfirmYes();
            if (!paused) throw new Exception("Confirming pause did not pause.");
            PauseOrResume();
            if (paused) throw new Exception("Resume did not resume.");
            TimeSlider.Value = 90;   // as if dragged
            double left = (deadline - DateTime.UtcNow).TotalSeconds;
            if (left < 89 || left > 90.5) throw new Exception($"The slider set {left:0.0} s instead of 90.");
            TimeSlider.Value = 5;
            if ((deadline - DateTime.UtcNow).TotalSeconds < 29) throw new Exception("The slider went below 30 seconds.");
            AskToConfirm(Confirm.Quit);
            ShowPanel(MainPanel);   // "Keep the timer running"
            if (quitting) throw new Exception("Backing out of quit still quit.");
            ToggleSettings();
            FillSettingsForm(new Settings());
            ShowChangelog();
            if (ChangelogContent.Children.Count == 0) throw new Exception("The changelog rendered empty.");
            ShowCopiesFound(SampleCopies()[0], SampleCopies().Skip(1).ToList());
            if (currentPanel != CopiesPanel || !CopiesRemoveBtn.IsVisible || CopiesList.Children.Count != 3)
                throw new Exception("Other copies weren't offered for removal.");
            CopiesNotNow();
            if (settings.DismissedCopies != "deb|flatpak:system" || currentPanel != MainPanel)
                throw new Exception("\"Not now\" wasn't remembered.");
            settings.DismissedCopies = null;
            ShowCopiesFound(null, SampleCopies().ToList());
            if (CopiesRemoveBtn.IsVisible) throw new Exception("Offered to remove copies without knowing which one runs.");
            ShowPanel(MainPanel);
            ShowPanel(AskTrayPanel);
            StartWarning();
            ImHere();
            if (phase != Phase.Check) throw new Exception("I'm here did not leave the warning.");

            // Keyboard and mouse activity, as the input sources would report it.
            bool? wasMouse = settings.ActivityMouse, wasKeyboard = settings.ActivityKeyboard,
                  wasNeedsAll = settings.ActivityNeedsAll, wasHeadsUp = settings.HeadsUp;
            DateTime old = DateTime.UtcNow.AddMinutes(-5);
            DateTime Fresh() => DateTime.UtcNow.AddMilliseconds(5);
            bool WasReset() => (deadline - DateTime.UtcNow).TotalSeconds > phaseSeconds - 1;
            void Expect(bool reset, InputTimes times, bool perDevice, string what)
            {
                StartCheck();
                deadline = DateTime.UtcNow.AddSeconds(40);
                EvaluateActivity(times, perDevice);
                if (WasReset() != reset) throw new Exception(what);
            }

            settings.ActivityMouse = settings.ActivityKeyboard = true;
            settings.ActivityNeedsAll = false;
            Expect(false, new InputTimes(old, old, old), true, "Input from before the last reset reset the timer.");
            Expect(true, new InputTimes(Fresh(), old, Fresh()), true, "Mouse use didn't reset the timer (either one).");
            Expect(true, new InputTimes(old, Fresh(), Fresh()), true, "Keyboard use didn't reset the timer (either one).");
            settings.ActivityNeedsAll = true;
            Expect(false, new InputTimes(Fresh(), old, Fresh()), true, "Mouse alone reset the timer with both needed.");
            Expect(true, new InputTimes(Fresh(), Fresh(), Fresh()), true, "Mouse and keyboard together didn't reset the timer.");
            settings.ActivityMouse = false;
            Expect(false, new InputTimes(Fresh(), old, Fresh()), true, "Mouse use reset the timer with only the keyboard chosen.");
            Expect(true, new InputTimes(old, Fresh(), Fresh()), true, "Keyboard use didn't reset the timer with only the keyboard chosen.");
            Expect(true, new InputTimes(null, null, Fresh()), false, "Any input didn't count where devices can't be told apart.");
            settings.ActivityMouse = true;
            StartWarning();
            EvaluateActivity(new InputTimes(Fresh(), Fresh(), Fresh()), true);
            if (phase != Phase.Check) throw new Exception("Mouse and keyboard use didn't end the final warning.");
            settings.ActivityMouse = settings.ActivityKeyboard = false;
            Expect(false, new InputTimes(Fresh(), Fresh(), Fresh()), true, "Activity reset the timer with it turned off.");

            // The heads-up comes once, 30 seconds before the check runs out.
            settings.HeadsUp = true;
            StartCheck();
            deadline = DateTime.UtcNow.AddSeconds(HeadsUpSeconds + 5);
            Tick();
            if (headsUpDone) throw new Exception("The heads-up came too early.");
            deadline = DateTime.UtcNow.AddSeconds(HeadsUpSeconds - 1);
            Tick();
            if (!headsUpDone || phase != Phase.Check) throw new Exception("The heads-up didn't come.");
            settings.ActivityMouse = wasMouse;
            settings.ActivityKeyboard = wasKeyboard;
            settings.ActivityNeedsAll = wasNeedsAll;
            settings.HeadsUp = wasHeadsUp;
            StartCheck();
            timer.Stop();
        }
    }
}
