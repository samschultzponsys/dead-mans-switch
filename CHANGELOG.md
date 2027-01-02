# Changelog

All notable changes to Dead Man's Switch are recorded here.
Versions are `MAJOR.MINOR` with a single-digit minor that rolls over after 9
(`1.1 … 1.9, 2.0, 2.1 …`). See the README's "Versioning" section.

## [Unreleased]

## [2.2] - 2027-01-02

### Fixed
- **No crash entry when the PC shuts down.** After starting the shutdown the
  app quit at the same moment Windows asked it to close, and Avalonia logged
  "Application is already shutting down" as a crash. The app now lets the
  system close it, and quits on its own only if it's still running a minute
  later (a cancelled shutdown, or after hibernating).

## [2.1] - 2026-12-27

### Added
- **Activity log.** The app writes a short record of what it did: starts,
  quits (and how), closing to the tray, pauses, warnings, answers and the
  shutdown itself. It's `activity.log` next to the settings file, so after a
  surprise shutdown you can see whether the app did it. See "Was it the app?"
  in the README.
- **Windows shutdowns are labelled.** The app's shutdown or restart now carries
  the comment "Dead Man's Switch 2.1: nobody answered in time", which shows in
  Windows' System log (event 1074).

### Fixed
- **An old copy could run next to a new one.** Versions 1.5 and earlier used a
  different check for "already running", so an old exe left in Downloads could
  run alongside 2.x with its own timer. Quitting one left the other counting
  down. 2.1 holds both checks: starting an old copy now brings up the new one,
  and if an old copy is already running, 2.1 brings it up and explains instead
  of starting a second timer.
- **Two Linux installs could both run.** A .deb or .rpm copy and a Flatpak copy
  didn't see each other. Every install now claims the same name on the session
  bus, so the second one says another copy is running instead of starting its
  own timer.
- **Clock changes no longer move the deadline.** The timer counted against
  local time, so a daylight-saving change, a time sync or a manual clock change
  could shorten the timer or cut the final warning short. It now counts in UTC.

## [2.0] - 2026-12-16

### Added
- **Choose which devices reset the timer.** "Mouse or keyboard use resets the
  timer" is now **Using these resets the timer**, with Mouse and Keyboard
  ticks. With both ticked, choose **Either one** (as before) or **Both
  needed**: the mouse and the keyboard must each be used before the timer
  resets. Windows and Linux X11 sessions can tell the devices apart. Wayland
  desktops (GNOME, KDE) don't tell apps which device was used, so there any
  input counts and "Both needed" is greyed out. If you had the old setting
  on, both are ticked with "Either one".
- `--watch-activity` prints what the app sees of mouse and keyboard use, to
  check a desktop.

### Fixed
- The "Other copies installed" dialog didn't appear on the first start of a
  new version, because "What's new" was showing. It now waits until you're
  back at the timer.

## [1.9] - 2026-12-16

### Added
- **The Flatpak updates itself.** Like the other downloads, it installs new
  versions at launch (with "Install them automatically" on) or from the
  Update button. The update goes into the same installation it runs from (for
  you, or for all users), so it never adds a second copy. Flatpaks of 1.8 and
  earlier need this one update by hand.
- **Removing other copies.** If the app is installed more than once (Flatpak
  for you and for all users, a .deb or .rpm next to the Flatpak, or Windows
  for you and for all users), it offers to remove the others, keeping the one
  that's running and all settings. It asks about 15 seconds after opening, and
  can be run any time from Settings or the tray menu.

## [1.8] - 2026-12-15

### Added
- **Keep the PC awake.** While the timer counts down, the PC no longer goes to
  sleep on its own, so a download or server you left running carries on. The
  screen can still turn off, and choosing Sleep yourself still works. Your own
  sleep settings apply again while paused or once the app is closed. On by
  default; turn it off in Settings.
- **Mouse or keyboard use resets the timer.** Optional (off by default): any
  click, key press or mouse movement counts as "I'm here", so the window only
  interrupts you once you've stepped away. Watching a video or reading
  without touching anything doesn't count, so the timer still runs. Any
  input also ends the final warning. On Linux this needs GNOME, KDE or an
  X11 session.
- **Heads-up.** 30 seconds before a check runs out, a soft chime plays and the
  window comes back up from the tray or taskbar without taking the keyboard
  from what you're doing. On by default; turn it off in Settings.

### Changed
- "Play a sound" now covers the heads-up chime as well as the final warning.

## [1.7] - 2026-11-20

### Added
- **Time slider.** A slider under the ring shows the time left until the next
  check and lets you drag it to adjust it on the fly, from 30 seconds up to the
  full check interval. It snaps to half minutes, with a notch at every minute
  and a smaller one at every half minute (long intervals show fewer notches).
  Arrow keys move it by 30 seconds. It works while paused, and is greyed out
  during the final warning.

## [1.6] - 2026-11-18

### Added
- **Linux.** Releases now include a `.deb` (Debian, Ubuntu, Mint), an `.rpm`
  (Fedora, openSUSE) and a Flatpak bundle for any distribution. Shutting down
  goes through systemd-logind, the same way the desktop's power menu does.
  `.deb` and `.rpm` installs update themselves through the system's package
  manager (it asks for your password); the Flatpak's update button opens the
  download page. On Linux, Space resets the final warning while the window has
  the keyboard; the tray icon needs a desktop that shows tray icons (GNOME
  needs the AppIndicator extension).

### Changed
- Rebuilt on .NET 8 and Avalonia, so Windows and Linux run the same app. It
  looks the same as before, now with the Inter font everywhere, and includes
  everything it needs, so nothing else has to be installed.
- The Windows download is larger (about 14 MB, up from 2 MB), because it now
  carries its own copy of .NET.
- The tray no longer shows a "still running" balloon the first time the window
  is hidden.

## [1.5] - 2026-11-02

### Changed
- **One download.** Releases now ship only `DeadMansSwitch-Setup-1.5.exe`. Its
  first page asks whether to **install** the app or set it up as **portable**
  in a folder you choose. A portable copy adds nothing to Windows and keeps its
  settings in its own folder, starting from the settings you had before.
- Updates always go through the installer, so portable copies update in their
  own folder too.

### Added
- **Automatic updates at launch.** With "Install them automatically" on (the
  default), the app installs a newer version as soon as it opens, then reopens.
  While running it still just offers updates, so a countdown is never
  interrupted.
- **GitHub token** in Settings, for update checks and downloads if the
  repository is private or GitHub limits anonymous checks. It's checked with
  GitHub when you save and stored encrypted for your Windows account.

### Upgrading from 1.4 or earlier
- Older versions look for downloads that releases no longer include, so they
  won't find 1.5 on their own. Run `DeadMansSwitch-Setup-1.5.exe` once; from
  then on updates are automatic.

## [1.4] - 2026-11-02

### Added
- **Installer**: `DeadMansSwitch-Setup-1.4.exe` installs the app for your
  Windows account (no admin needed), adds it to the Start menu (and the
  desktop, if you tick the box), and lists it in Settings > Apps so it can be
  uninstalled. Installed copies update by running the new installer quietly
  and reopen afterwards. The portable exe is still available.
- **Pause** and **Stop & quit** ask for confirmation first, from the window
  and from the tray menu. Closing the window with × when it's set to quit
  asks too. Resume doesn't, and Esc backs out of a confirmation.

### Changed
- Pause and Stop are now distinct outlined buttons with icons: amber for
  Pause, red for Stop.

### Fixed
- The taskbar button showed no icon.

## [1.3] - 2026-10-29

### Fixed
- Space only reset the final warning the first time; later presses opened a
  small window menu instead. Bringing the window to the front simulated an
  Alt key press every 2 seconds, and when that landed on the app's own window
  it switched on Windows' keyboard menu mode. The app now only uses that as a
  last resort while another window is in front, and ignores menu mode entirely.

### Changed
- During the final warning, **Space resets the timer from anywhere**, even if
  another app has the keyboard or Windows won't let the window come forward.
  Space works normally again as soon as the warning ends.
- **Enter** also resets the timer during the final warning.

## [1.2] - 2026-10-29

### Added
- Tray icon, if you want it. The first time you close the window, the app asks
  whether to keep running in the tray or quit, and remembers your answer
  (change it in Settings). From the tray: click to open, or right-click for
  I'm here, Pause and Quit. Hover to see the time left. The final warning
  still pops the window up.
- **Pause** button to freeze the countdown; **Resume** carries on from where it was.
- Press **Space** during the final warning to reset the timer.
- **Reset to defaults** in Settings.
- Click the version in the title bar to see what's new. The changelog also
  opens by itself the first time a new version runs, and when a newer
  version is out but not installed yet, with an Update button.
- Checks for updates every 6 hours while running, not just at start.
- Only one copy runs at a time; starting it again brings up the one already running.

### Changed
- Downloads carry the version in the file name, e.g. `DeadMansSwitch-1.2.exe`.
  Updating a file named that way saves the new version under its own name
  and removes the old one.
- "Stop timer and close" is now "Stop timer and quit"; the × button follows
  your tray choice.

## [1.1] - 2026-10-29

First versioned release, rewritten as a native Windows app (C# / WPF on
.NET Framework 4.8) instead of a PowerShell script packaged with ps2exe. That
packaging was often flagged by antivirus.

### Changed
- Renamed from "Shutdown Guard" to **Dead Man's Switch**. The exe is now
  `DeadMansSwitch.exe`.
- New look: a dark, rounded window with a countdown ring and large digits in
  place of the two bars. The window turns red during the final warning.

### Added
- Settings panel (gear button): check interval, final-warning length, what
  happens at the end (shut down, restart or hibernate), the warning sound and
  update checks. Saved to `%APPDATA%\DeadMansSwitch\settings.json` and used
  every time the app opens.
- Automatic updates: when the app opens it checks this repo's latest GitHub
  Release and shows a banner if there's a newer version. One click downloads it,
  swaps it in and restarts.
- App icon, embedded in the exe, and the version shown in the title bar and the
  exe's file properties.
- `tools/Bump-Version.ps1` to move to the next version and date the changelog.
- GitHub Actions build on Windows for every push, with a self-test
  (`--selftest`). A push to `main` with a new `VERSION` publishes that release.

### Fixed
- The button said "add 10 minutes" but restarted a 5-minute period.
- If the shutdown command fails, the app now shows the error and stays open
  instead of closing silently.

## [0.0] - pre-versioning

The original `DeadManSwitchWin.exe`: a WPF window with a 5-minute "next check"
bar, a 60-second final warning that forces itself to the foreground and plays
a sound, and a forced shutdown (`shutdown /s /f /t 0`) if nobody responds.
