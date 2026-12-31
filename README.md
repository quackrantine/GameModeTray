# GameModeTray

A small Windows tray app that switches your PC between **Work mode** and configurable performance
presets (**modes** such as *Multiplayer* or *Ultra Performance*). One left-click on the tray icon frees
RAM / VRAM by closing the apps that get in the way, and one more click reopens them in the state they
were in.

No installer, no admin rights, no dependencies: a single `GameModeTray.exe` (self-contained, ~47 MB).

## Download

Grab the latest **`GameModeTray.exe`** from the
[Releases page](https://github.com/quackrantine/GameModeTray/releases/latest). It is a single
self-contained file (win-x64, .NET runtime bundled) — no installer and no .NET install needed. Put it
anywhere and run it; it sits in the notification area and offers *Start with Windows*.

## Using it

- **Left-click** the tray icon: Work → default mode (Multiplayer), any mode → Work.
- **Right-click**: switch to Work or any mode, see RAM / VRAM, what the active/target mode closes,
  Settings, Start with Windows, Exit.
- The tray icon changes per mode: blue briefcase = Work, coloured glyph = mode (green gamepad for
  Multiplayer, red bolt for Ultra Performance, ...).
- Starting `GameModeTray.exe` again while it is running just opens Settings.
- Start with Windows is registered under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

### Built-in modes (first run)

| Mode | Closes | Keeps |
|---|---|---|
| **Multiplayer** (default) | Telegram, Zen Browser (others closed in ultra only), Chrome (if installed) | Discord, NVIDIA Broadcast, Steam, everything else |
| **Ultra Performance** | Telegram, Discord, Zen Browser, Chrome, NVIDIA Broadcast, qBittorrent | Steam and unmanaged apps |
| **Work** | nothing (reopens everything the previous mode closed) | — |

Everything is editable: add, rename, delete modes, tick which apps each mode closes, edit launch
arguments, close style (close gracefully / close gracefully then force-close / force-close), power
plan per mode, memory trim per mode.

Default close styles: Telegram, Discord and NVIDIA Broadcast are force-closed because they hide to
the tray instead of exiting; browsers are asked to close; qBittorrent is asked to close first and
force-closed after the grace period if it is still open.

## Scanning apps

**Settings → Add apps...** opens a scan dialog with two views:

- **Running now** — user programs running at this moment with RAM (private bytes), dedicated VRAM,
  GPU utilization and a status for the mode you are editing:
  - `Closes in this mode` — will be closed when you switch to it
  - `Kept by this mode — in the way` / `Not managed — in the way` — heavy (≥150 MB RAM, ≥100 MB VRAM
    or ≥3% GPU) but not closed by this mode; highlighted in red
  - `Kept by this mode (light)` / `Not managed (light)` — not worth closing
  - Ticking / unticking a row adds or removes the app from this mode. Heavy in-the-way apps are
    listed first.
- **Installed apps** — programs found in the Start Menu, the uninstall registry and currently running
  processes (helper/updater/uninstaller executables are filtered out). Tick several and click Apply
  to add them to the mode.

GPU figures come from the built-in Windows performance counters (`GPU Process Memory` and
`GPU Engine`), so they work on any WDDM GPU without vendor SDKs. RAM is private committed memory, so
it stays meaningful after working sets are trimmed.

The same scan is available from the command line: `GameModeTray.exe scan [mode]`.

## What a switch does

Switching to a mode:

1. Closes every app ticked for that mode that is currently running:
   - **Close gracefully** (`graceful`) — posts `WM_CLOSE` to the app's visible windows and waits
     (10 s for browsers, 4 s otherwise). It never force-kills; if the app refuses to close it is
     reported and left open.
   - **Close gracefully, then force-close** (`graceful-kill`) — asks the app to close and waits the
     same grace period, then terminates whatever is still running. If the app has no visible window
     (a tray-only app), there is nothing to ask and it is force-closed right away. This is the
     default for qBittorrent.
   - **Force-close** (`kill`) — terminates the process tree immediately. This is the default for
     Telegram, Discord and NVIDIA Broadcast, which only hide their window when asked to close.
   - ⚠ Force-closing (immediately or as the fallback) can lose unsaved work or interrupt active
     downloads in apps that do not save their state. The Edit app box shows a warning for these two
     styles; pick **Close gracefully** for anything you are unsure about.
   - Firefox-based browsers (Zen, Firefox, ...) get their session files backed up and their open tab
     URLs captured. If the browser is not set to "restore previous session" on startup, the captured
     URLs are passed on relaunch. At most 50 URLs are captured; when more tabs were open the notice
     appears in the switch summary, `log.txt` and `GameModeTray.exe tabs`.
2. Reopens apps that the *previous* mode closed but this mode keeps (e.g. Ultra Performance →
   Multiplayer reopens Discord and NVIDIA Broadcast). Every reopened app gets a quick **health
   check**: the tray waits for the app's process to appear (up to 10 s, launchers take a moment) and
   stay up for about 1.5 s afterwards. If it exits immediately or never starts, the switch reports
   it in the notification / CLI output and writes `Health check failed for <app>` to `log.txt`
   instead of failing silently.
3. Switches the power plan if the mode uses a different one than the active plan (Ultimate
   Performance by default; per mode or global). The plan that was active before is remembered.
4. Optionally trims working sets of user processes to release cached RAM.
5. Saves `state.json` immediately, so the reopen list survives a crash or restart of the tray app.

Switching to Work reopens everything that was closed (Telegram, browsers, ...), restores the power
plan and clears the list. Apps that were not running before are never launched. Switching to the mode
you are already in changes nothing.

## Command line

`GameModeTray.exe` is a GUI-subsystem app; the same exe is also the CLI (like `HDRCmd` for `HDRTray`).
CLI commands talk to the running tray instance over the named pipe `GameModeTray.Pipe`.

```
GameModeTray.exe gaming          Switch to the default mode (the left-click target)
GameModeTray.exe mode <id|name>  Switch to a specific mode, e.g. "mode ultra" or "mode multiplayer"
GameModeTray.exe modes           List configured modes
GameModeTray.exe work            Reopen everything and restore the power plan
GameModeTray.exe toggle          Toggle Work <-> default mode
GameModeTray.exe status          Show mode, RAM, VRAM, power plan, modes and managed apps
GameModeTray.exe scan [mode]     Show which running apps are in the way for a mode
GameModeTray.exe settings        Open the Settings window of the running instance
GameModeTray.exe exit            Quit the tray app
GameModeTray.exe tabs [filter]   List tabs captured from a Zen/Firefox session (reads the profile)
GameModeTray.exe installed [text] List installed programs found by the scanner
GameModeTray.exe help            Show help
```

Switch commands print what was closed/reopened and the RAM/VRAM change. Exit code `0` = ok,
`1` = tray app not running, `2` = unknown mode/command.

> When run from `cmd.exe`, a GUI-subsystem program returns to the prompt immediately; run it from
> PowerShell (or redirect output) if you want to wait for the result.

## Files

`%LOCALAPPDATA%\GameModeTray\`

| File | Purpose |
|---|---|
| `config.json` | modes, apps, global options (edited by Settings; also hand-editable) |
| `state.json` | active mode, what to reopen, previous power plan, previous power plan name |
| `log.txt` | switch log (rotated to `log.txt.old` at 256 KB) |
| `session-backup\<ruleId>\` | copies of Zen/Firefox session files taken before the browser is closed |

### config.json (version 2)

```jsonc
{
  "version": 2,
  "startWithWindows": true,
  "showNotifications": true,
  "defaultModeId": "multiplayer",          // left-click target from Work
  "powerPlan": { "defaultGamingPlanGuid": "...", "defaultGamingPlanName": "Ultimate Performance" },
  "modes": [
    {
      "id": "multiplayer",                 // "work" is reserved
      "name": "Multiplayer",
      "glyph": "Gamepad",                  // Gamepad, People, Bolt, Star, Gear, Wrench, Play, Shield
      "color": "Green",                    // Green, Orange, Red, Purple, Teal, Pink, Blue, Slate
      "trimMemory": true,
      "powerPlanGuid": "",                 // "" = default gaming plan, "-" = don't change, or a plan GUID
      "powerPlanName": ""
    }
  ],
  "apps": [
    {
      "id": "…",
      "name": "Telegram",
      "processNames": ["Telegram"],        // without .exe
      "launchPath": "%APPDATA%\\Telegram Desktop\\Telegram.exe",
      "launchArgs": "",
      "closeMethod": "kill",               // "graceful", "graceful-kill" or "kill"
      "browserKind": "none",               // "none", "firefox", "chromium"
      "canLaunch": true,
      "closeInModes": ["multiplayer", "ultra"]
    }
  ]
}
```

`closeInModes` is the per-mode membership: an app is closed in every mode listed there and reopened
when you leave that mode. Adding a mode in Settings copies the current mode's app selection as a
starting point. Invalid or stale ids are repaired on load. Hand-edited configs are picked up after
restarting the tray app (Settings → Save also reloads).

Modes whose `powerPlanGuid` is `""` use `powerPlan.defaultGamingPlanGuid` (if empty: Ultimate
Performance, else High performance). To use a plan that is not listed by `powercfg /list`, create it
first, e.g. `powercfg -duplicatescheme e9a42b02-d5df-448d-aa00-03f14749eb61` for Ultimate Performance.

## Build

Requires the .NET 10 SDK (Windows).

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist
```

`dist\GameModeTray.exe` is the only file needed. `app.ico` is generated with
`GameModeTray.exe make-ico app.ico`; `GameModeTray.exe icon-preview sheet.png` renders a contact sheet
of all mode glyphs and colours.

Source layout:

| File | Role |
|---|---|
| `Program.cs` | entry point, CLI dispatch, single-instance mutex |
| `TrayApplication.cs` | tray icon, menu, balloon tips, pipe server |
| `ModeController.cs` | switch logic (close, reopen, power plan, trim), status text |
| `RunningAppsScanner.cs`, `GpuCounters.cs` | running-app scan + PDH GPU counters + "in the way" logic |
| `InstalledApps.cs` | installed-program scan (Start Menu shortcuts, uninstall registry, running apps) |
| `MainForm.cs`, `PickerForm.cs`, `EditAppForm.cs` | barebones WinForms UI, built in code |
| `ProcessHelper.cs`, `BrowserSession.cs`, `PowerPlan.cs`, `SystemInfo.cs`, `Proc.cs`, `NativeMethods.cs` | helpers |
| `ConfigStore.cs`, `Models.cs` | JSON config/state, defaults, normalisation |
| `IconFactory.cs` | runtime-drawn tray icons and `app.ico` |
| `CliCommands.cs` | CLI front-end and pipe client |

## Known limits

- Not all tray apps behave like normal windows; for those use force-close (`kill`) or
  graceful-then-force-close (`graceful-kill`).
- Closing Zen/Firefox with `graceful` is done by asking the window to close; if the browser shows a
  "confirm close" prompt, the switch reports it as still open instead of forcing it. With
  `graceful-kill` it is force-closed after the grace period.
- Tab capture reads Firefox's `sessionstore` files (mozLz4), limited to the first 50 non-internal
  URLs; truncation is reported in the switch summary, `log.txt` and `tabs` output.
- The relaunch health check waits up to 10 s for a reopened app to start and 1.5 s for it to stay
  up. A very slow app can therefore get a warning even though it opens later, and rules whose
  `processNames` do not match the app's real executable are reported as not starting.
- The per-app GPU counters depend on Windows' GPU performance counters being enabled (they are by
  default on Windows 10/11 with WDDM 2.x drivers).
- Modes are not hotkeys; switching is via tray click or CLI.
