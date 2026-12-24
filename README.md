# AmpTray for WireView Pro II

An unofficial desktop widget and tray icon for the Thermal Grizzly WireView Pro II 12V-2x6 power meter, with NVIDIA GPU stats alongside. Windows beta/development builds also support experimental, opt-in MSI MPG Ai1300TS PCIE5 PSU telemetry. WireView access is read-only unless you explicitly allow fault clearing; PSU access is telemetry-only. For Windows and Linux; MSI PSU monitoring is Windows-only. Not affiliated with Thermal Grizzly, NVIDIA or MSI.

<p align="center">  
  <img src="docs/widget-expanded.png" alt="Expanded view" />&nbsp;&nbsp;&nbsp;
  <img src="docs/widget-compact.png" alt="Compact view" />
</p>

## What it shows

- Current and voltage on each of the six wires, scaled to what one wire may carry under the cable rating
- GPU temperature at the top, plus load, power and VRAM; clocks, fan, throttle reasons and more when expanded
- The four WireView temperatures and the device's active and logged faults
- A live power graph with the cable reading and the driver's GPU board power on one chart
- Board power split between the 12V-2x6 cable and the PCIe slot, and session peaks and energy

Also: CSV logging, a full-screen alarm on faults, alerts on your own limits, auto-shutdown on your own thresholds, seven themes, English, French, Danish and Polish, and an update banner when a new release is out.

## WireView device access

The widget identifies the device (raise RTS, read its welcome string) and reads the sensor block (`0x04`). The one thing it can change on the device is the fault list, and only after you have allowed it in Settings (it is off by default): pressing **Clear** reads the device's settings (`0x05`, read only), sends the clear-faults request (`0x0E`) and then a redraw of the device's current screen (`0x0C 0xEF`), so the fault leaves its display too; nothing sends these on its own. There is no code path for writing config, calibration, flash, bootloader or any other screen command. The port is opened per read under a shared lock (the `Global\Access_USB_Sensors` mutex on Windows, so the official app and the widget can run together; `/run/amptray/device.lock` on Linux, shared by the widget and the service). GPU data comes from the driver's own NVML; only read calls are declared.

## Experimental MSI PSU monitoring (Windows beta/development builds)

Supported model: **MSI MPG Ai1300TS PCIE5**, connected by USB. Other MSI PSU models are not supported by this reader. Monitoring is **off by default**:

1. Open **Settings → Window**. The PSU option appears only when a compatible USB interface is detected on that PC.
2. Select **Enable read-only PSU monitoring** and read the risk notice. Only accepting it enables telemetry and exposes the PSU card and its settings.
3. Open **Settings → PSU** to choose the readings and card visibility.

Detection uses Windows device metadata, without opening or polling the PSU; reopening Settings or revisiting a page refreshes detection. The accepted choice is remembered. Disabling monitoring cancels reads and removes the PSU card and settings. A remembered choice alone does not open a device or show a PSU card when that device is absent.

The current source uses the same card styling as the WireView/GPU widget. Show both cards, or hide either using **Show PSU card** and **Show WireView / GPU card**. GPU readings remain available on the PSU card when the main card is hidden. The PSU card has its own placement, compact/expanded layout, appearance settings and floating/window/full-screen views. Hiding the last other card restores the main card; the global tray/hotkey show/hide still controls the selected cards together. These shared-card UI changes are newer than the initial PSU-support beta.

Using only one connector? Turn off **Connector 1 currents** or **Connector 2 currents** on the PSU page to hide the unused section. Zero-current sections are not hidden automatically. The current bars use a fixed 0–10 A display scale, not a safety limit.

The reader sends only the fixed sensor query (`51 E0`, with Windows HID report-ID zero and padding). It cannot change fan controls, protection settings, firmware or configuration, or clear PSU faults. No undocumented initialization handshake is sent: firmware that requires one may not answer. A failed/busy/unsupported exchange stops monitoring rather than trying other commands.

The card shows two groups of six PSU-side currents and whole-PSU output, efficiency, internal temperature, fan speed and shared rail voltages. These are not GPU-end connector temperatures or individual pin-voltage readings. PSU telemetry does not drive WireView alerts, CSV logging, overlays or automatic shutdown, and the background service does not read the PSU. Existing WireView/GPU alert and shutdown banners can also appear on the PSU card; they are not triggered by PSU readings.

An [issue #14 tester](https://github.com/borexola/AmpTray/issues/14#issuecomment-8041001189) reports successful detection and readings matching HWiNFO64 on Windows 11. That is one reported setup, not independent validation across firmware versions; cold-start readiness and long-running stability remain unverified.

This is unofficial, experimental software, not tested or endorsed by MSI. Read-only does not mean risk-free. Use it at your own risk; the author accepts no responsibility for damage, loss or other consequences.

## Install

Download from [Releases](https://github.com/borexola/AmpTray/releases):

- `AmpTray-<version>-x64.msi`: installer with Start Menu entry, clean upgrades and uninstall
- `AmpTray-<version>-win-x64-portable.zip`: unzip anywhere and run `AmpTray.exe`
- `AmpTray-<version>-linux-x64.tar.gz` / `-linux-arm64.tar.gz`: the widget and the background service for Linux, see [Linux](#linux)

All are self-contained (no .NET install needed); the Windows builds need Windows 10/11 x64. The installer's first page picks the widget language; unattended: `msiexec /i AmpTray-<version>-x64.msi /qn APPLANGUAGE=fr`.

## Use

- Drag to move. Double-click to switch between compact and expanded; the main floating widget always starts compact. Its compact view shows only the panels you pick in Settings, while expanded shows everything. The PSU card remembers its expansion and keeps its panel choices in either layout. Hover for the expand and settings buttons.
- Opacity goes down to 5 %. Only the panel background fades: text, bars and gauges stay solid and get an outline once the background is thin, so the readings stay legible over anything behind the widget. By default the widget turns solid while the mouse is over it. The same setting applies to full screen: below 100 % the wallpaper, and anything else behind the panel, shows through. A window with a title bar is always solid.
- Text size (Settings → Window) goes from 70 % to 150 %. For the floating widget it makes the whole widget larger or smaller, text, bars and graph together, and the widget keeps the edge it sits against. A window and full screen have their own setting, because there the panels are already scaled to fill the space, and 100 % is the largest at which they fit as designed. Below 100 % everything is drawn that much smaller, and the room goes to the bars, the graph and the gaps. Above 100 % the columns get narrower, so the text takes room from the bars and the gaps: that helps where the width is the limit, about a tenth on a 2560 × 720 strip with every panel shown, and little or nothing where the height of the screen is the limit. Settings says so when the text is as large as it gets. For much larger text there, show fewer panels: *Use these choices in the expanded view too* (Settings → Panels) lets the expanded view in a window or full screen leave out the panels you switched off, and what is left grows to fill the screen. In the floating widget, expanded keeps showing everything.
- For OLED screens, where anything that stays lit in one place burns in: the widget moves by one pixel a minute around its position, within 8 × 8 pixels, so static text and bars wear the panel evenly (Pixel shift, on by default; the saved position is not affected). The OLED theme has a true black background and a foreground at about half the light of the default one. Dim when idle (off by default, dark themes) fades the readings after 3 minutes with everything OK and the mouse elsewhere; hovering, a warning, a fault or a pending shutdown brings them straight back.
- The GPU temperature and the FPS counter in the top bar can each be turned off (Settings → Panels → Top bar). With several monitors you can pick which screen's game the FPS counter follows; by default it follows the app in the foreground.
- **Several GPUs and WireViews:** with more than one NVIDIA GPU, or more than one WireView, Settings lists them as cards. A card is a GPU and the WireView on its power cable, or either of them alone. Every GPU in the PC gets a card of its own, and a second WireView can be added as one (*Add card*); each card's page says which GPU and which WireView it has, and a WireView can be moved to another card there. Card 1 is the one the tray icon, the window and full screen follow. Every other card can show a floating widget of its own (*Show widget* on its page, on by default for a card with a WireView), placed, expanded and styled on its own, and card 1's widget can be switched off as long as another card's is on. The fault alerts, custom alerts, auto shutdown rules and CSV logging cover every card, and so does the background service. With one GPU and one WireView nothing of this shows.
- **In-game overlay** (Beta, Windows only, off by default): shows the readings, alerts and the shutdown countdown inside games, also in exclusive full screen, through RivaTuner Statistics Server (RTSS). RTSS is not part of AmpTray: install it from Guru3D or with `winget install Guru3D.RTSS`, then turn the overlay on in Settings → Window → In-game overlay. The page says whether RTSS is installed and running. With the overlay off, AmpTray writes nothing to RTSS.
- Besides the floating widget there are two more ways to show it, under **Show as** in the menu and in Settings → Window. **Window** is an ordinary window with a title bar and a taskbar entry: resize it, maximize it or snap it to a side or a corner like any other app. **Full screen** covers one screen without borders, for a sensor panel such as a Xeneon Edge or a spare monitor; pick the screen in Settings or with *Full screen on …* in the menu. In both, the panels are arranged in as many columns as lets the text be largest and scaled to fill the space, whatever the shape: three columns on a 2560 × 720 strip, one on the same panel turned upright, two on a 16:9 screen, and the power graph takes the room that is left. In a window, F11 or the button in its header switches full screen on and off, and Esc leaves it; the header buttons show while the mouse moves over the window. Compact and expanded work as they do in the widget, and a window or full screen comes back the way it was left. The floating widget stays the default, and Lock belongs to it alone. If the chosen screen is not connected, the panels wait in a normal window until it is.
- Right-click the widget or tray icon for the menu. Left-click the tray icon to show or hide the widget.
- **Hotkey** (off until you set one): Settings → Window → *Hotkey to show and hide AmpTray*. Click the button and press the combo you want, for example Ctrl+Alt+W. It works while a game or another app has the keyboard, in all three views, and AmpTray comes up without taking the keyboard from what is in front. It takes Ctrl, Alt, Shift (and Super on Linux) with a letter, a digit, an arrow key, Home, End, Page Up, Page Down, Insert, Delete or Space, or F1 to F24, Pause and Scroll Lock also on their own. Combos the system needs are refused, and Settings says so when another app already has the one you chose. AmpTray only ever hears that one combo: the system watches for it, there is no keyboard hook, and nothing runs until it is pressed. A few games switch off the hotkeys of other apps while they run. On Linux, see [Hotkey on Linux](#hotkey-on-linux).
- Settings pages: Panels, Theme, Alerts, Logging, Auto shutdown, Window (always on top, hotkey, click-through, opacity, text size, pixel shift, dim when idle, refresh rate, start with Windows, language, update check) and About (version you are running, manual update check, links). With several cards each card has a page too. The Settings window can be resized from its edges and maximized with a double-click on its title bar, and it opens at the size you left it.
- Switches: `/settings`, `/settings:Theme`, `/test-alert` (on Linux `--settings`, `--settings:Theme`, `--test-alert`).

## Starting with Windows and running before sign-in

- The widget registers itself to start when you sign in (Settings → Window → Start with Windows turns it off).
- A Windows window cannot exist before someone signs in, so protection from boot is handled by a **background service**: the same exe started as `AmpTray.exe /service` under LocalSystem. It polls the device and GPU, writes the CSV log and applies the auto-shutdown rules exactly like the widget, using the same read-only requests. While it runs, it is the one that issues the shutdown (with Windows' own countdown when a countdown is configured) and the widget shows the banner and can still cancel.
- The installer offers the service as a checkbox (on by default; `INSTALLSERVICE=0` for unattended installs). Settings → Window → Background monitoring turns it on or off later, which asks for administrator approval.
- The service reads `C:\ProgramData\AmpTray\service.json`, which the widget keeps in sync with your settings, and logs to `service.log` next to it.
- The service also provides the **FPS counter** shown at the top of the widget. It runs Intel's PresentMon (shipped as `PresentMon.exe`, MIT licence), the reference tool that counts presented frames from the Windows graphics trace, and reports frames per second for the game in the foreground (or on the chosen monitor). Without the service the slot shows n/a.

## Fault alerts

On an active device fault every monitor gets a pulsing red frame (Windows), the widget flashes, a two-tone alarm loops and a desktop notification appears. Works with the widget hidden in the tray. Press **Acknowledge** to stop it; a different new fault alerts again. A fault marked **logged** is latched on the device: it stays there after its cause is gone, until the device is power-cycled or you clear it from the widget. Clearing is off by default: under Settings → Window → Device access, accept the risk and turn on **Allow clearing device faults**. From then on a **Clear** button appears in the Faults panel (and *Clear device faults* in the tray menu) whenever the device reports a fault. Clear resets the device's active and logged faults; one whose cause is still present is raised again at once. It never gets in the way of the device's own protection: while a fault that the device is set to power the PC off for (its soft or hard power action) is active, Clear sends nothing and tells you which fault that is. If the device's settings cannot be read, nothing is cleared either.

### Custom alerts

Settings → Alerts → **Custom alerts** raises the same alert on a limit of your own, for example an external probe on the GPU side of the cable above 70 °C. **Add alert**, then pick:

- the reading: one of the four temperature sensors (IN, OUT, TS1, TS2) or any of them, the highest wire current, the spread between the wires, the lowest wire voltage, total power, or the GPU's temperature or power (NVIDIA);
- **at or above** or **at or below**, and the limit;
- for how many seconds the reading has to stay there before the alert starts (0 to 3600);
- optionally a name, which is what the alert then says: `GPU connector: TS1 ≥ 70 °C`.

A custom alert flashes, sounds and notifies with the options of the Alerts page, and the sensor it is about turns red on the widget. Acknowledge stops it; it alerts again once the reading has been back within the limit for 10 seconds and then passes it again. Up to 12 alerts, each with its own switch. They are checked by the widget, so they need it running (hidden in the tray is fine); the background service does not raise them. A probe that is not plugged in never raises one, and nothing is ever sent to the device.

## Auto shutdown (off by default)

Arm it in Settings or the tray menu. It runs `shutdown /s /f /t 0` (Windows) or `systemctl poweroff` (Linux) when a rule holds for its duration: a WireView temperature, N or more wires above a current, a selected device fault, total power, or GPU temperature. Safeguards: at least 10 s and 2 readings in a row from the rule's own source; an amber countdown banner with Cancel and a notification while timing; short dips below the threshold don't reset the timer; timers reset on disconnect, sleep/resume and clock changes; an optional 10/30/60 s on-screen countdown; every event logged to `shutdown_events.log`; a dry-run test button.

## Linux

<p align="center">
  <img src="docs/widget-linux.png" alt="The Linux widget, expanded, on GNOME" width="440" />
</p>

The Linux build has two parts, in one tarball:

- `amptray`, the desktop widget: the same widget as on Windows (wires, temperatures, GPU, power graph, faults, themes, alerts, auto-shutdown countdown, settings), built with Avalonia. It runs on X11 and on Wayland (through XWayland).
- `amptray-monitor`, the background service: polls the WireView (the same two read-only requests) and the NVIDIA GPU through NVML, writes the CSV logs and runs the auto-shutdown rules from boot, with nobody signed in. It runs under systemd as root so it can power the machine off.

### Install

```bash
tar xzf AmpTray-<version>-linux-x64.tar.gz && cd amptray-<version>-linux-x64 && sudo ./install.sh
```

The installer puts both programs in `/opt/amptray` (symlinked as `amptray` and `amptray-monitor` on the path), enables and starts the `amptray-monitor` service, adds **AmpTray** to the application menu, installs a udev rule so a WireView's `/dev/ttyACM*` is readable by the `dialout` group and the signed-in user, and creates the lock file (`/run/amptray/device.lock`) the widget and the service take turns on. The user who ran `sudo` joins the `amptray` group so the widget can push its settings to the service; log out and back in once for that to stick (an ACL makes it work right away where `setfacl` exists). Needs systemd and a glibc distribution (Ubuntu 22.04+, Fedora, Debian 12+, Arch); x64 and arm64 tarballs are provided. Running `install.sh` again upgrades; `sudo ./uninstall.sh` removes everything (`--purge` also deletes the service's settings and logs).

### Run

- Start **AmpTray** from the application menu, or run `amptray` in a terminal. The widget appears near the top right of the primary screen and remembers where you drag it. Starting it again while it runs just shows the existing widget.
- The tray icon (live bar chart of the six wires) needs a status-notifier host: KDE, Cinnamon and others have one built in; on GNOME install the *AppIndicator and KStatusNotifierItem Support* extension. Without one, everything is in the widget's right-click menu, and the widget can be hidden only while a [hotkey](#hotkey-on-linux) is set.
- Settings → Window → *Start at login* adds the widget to `~/.config/autostart`. *Run from boot as a systemd service* turns `amptray-monitor` on or off; it asks for your password through `pkexec`.
- Alerts use `pw-play`, `paplay` or `aplay` for the alarm and `notify-send` for notifications; the Alerts page says so when one of them is missing.
- Switches: `--settings` or `--settings:Theme` opens Settings, `--test-alert` fires the 5 s test alert, `--test-shutdown` runs the dry-run countdown, `--toggle` shows or hides the widget that is running, `--version` prints the version.
- Check the device without the widget: `sudo amptray-monitor --probe` prints one reading from the device and the GPU. `systemctl status amptray-monitor` and `journalctl -u amptray-monitor -f` show the service.

The widget works without the service too (it polls the device itself); the service adds logging and protection from boot and while nobody is signed in.

### Hotkey on Linux

- **Wayland**: the desktop watches for the combo, through its GlobalShortcuts portal (GNOME 48 and later, KDE Plasma 6, Hyprland). It asks you to confirm a new combo in a window of its own, where you can also pick another one, and lists it in its settings afterwards.
- **X11**: the X server does, and nothing needs confirming.
- **Desktops without the portal** (Sway, COSMIC, older GNOME): bind a key to the command `amptray --toggle` in the desktop's own keyboard settings. On Sway: `bindsym --no-repeat Ctrl+Alt+w exec amptray --toggle`.

### Where things are

- Widget settings, event log and crash history: `~/.config/AmpTray/` (`settings.json`, `amptray.log`, `crashes.json`). Widget CSV logs: `~/Documents/AmpTray/Logs`.
- Service settings and logs: `/var/lib/amptray/` (`service.json`, `service.log`, `Logs/` for its CSV files, `cancel-shutdown.flag`).
- The service's `service.json` is created on first start with the rules off and re-read within a few seconds of a change; the widget writes it whenever its own settings change, so arming, logging and the refresh rate stay in sync. The fields are the ones the Windows widget writes for its service: `PollMs`, `GpuIndex`, `GpuId` (the chosen GPU's NVML UUID; empty means the one at `GpuIndex`), `WireViewSerial` (card 1's WireView; empty means any that no other card has), `ExtraCards` (the other cards, each with its `GpuId` and `WireViewSerial`), `LogEnabled`, `LogIntervalSeconds`, `LogFolder` (default `/var/lib/amptray/Logs`) and `Shutdown` with `Enabled`, `CountdownSeconds` and the rules (`TempRule`/`TempAboveC`/`TempMinutes`, `WireRule`/`WireCount`/`WireAboveA`/`WireMinutes`, `FaultRule`/`FaultMask`/`FaultMinutes`, `PowerRule`/`PowerAboveW`/`PowerMinutes`, `GpuTempRule`/`GpuTempAboveC`/`GpuTempMinutes`).
- While the service runs it is the one that powers the PC off; the widget shows the countdown and its Cancel reaches the service through `/var/lib/amptray/cancel-shutdown.flag` (touching that file by hand works too). A countdown is also announced with `wall`. Events go to `service.log`, `journalctl -u amptray-monitor` and the widget's Settings → Logs page.

### Not on Linux

MSI PSU monitoring, the FPS counter (it needs Windows' graphics trace), the in-game overlay (it needs RivaTuner Statistics Server), click-through, the full-screen red frame on every monitor (the widget itself still flashes), and the Windows service installer. Lowering the opacity fades the panel background without the text outline the Windows widget draws, and a see-through full screen needs a compositing desktop (GNOME, KDE and most others are).

## Build

Needs the .NET 10 SDK. `dotnet build` at the root builds `AmpTray.slnx` on Windows (on Linux build the projects individually, the WPF app needs Windows); `dotnet run --project src/AmpTray.Avalonia` starts the Linux widget from source; `.\build\build.ps1` publishes, zips and builds the MSI into `artifacts\out` (installs WiX 5 locally if needed); `./build/build-linux.sh` (on Linux) publishes the Linux programs and packs the tarballs. The Windows app lives in `src\AmpTray`; everything that needs no window (device protocol, NVML, shutdown rules, logging, settings, the background monitor, and the pure readout/theme helpers in `AmpTray.Ui`) lives in `src\AmpTray.Core`, which targets plain .NET and reaches the OS only through `IPlatform`. `src\AmpTray.Linux` holds the Linux side (`LinuxPlatform` with the flock device lock, systemd and autostart helpers), `src\AmpTray.Monitor` is the service and `src\AmpTray.Avalonia` the Linux widget (`amptray --screenshot:<file.png>` renders it to a file for checking the look, with `--panel:<width>x<height>` as the window view at that size). The installer and scripts in `build`, screenshots in `docs`. Unit tests run with `dotnet test`: `tests\AmpTray.Core.Tests` (plain .NET, runs on both platforms) and `tests\AmpTray.Tests` (the WPF side). The Build workflow runs them on Windows and Linux before packaging: the Windows job builds the MSI and the portable zip, the Linux job builds the two tarballs, and every run keeps all of them as artifacts. Pushing a tag `vX.Y.Z` makes the workflow publish all four files as a GitHub release.

<details>
<summary>More screenshots</summary>
<p align="center">
  <img src="docs/settings-panels.png" alt="Settings, Panels page" width="400" />&nbsp;
  <img src="docs/settings-auto-shutdown.png" alt="Settings, Auto shutdown page" width="400" />
</p>
<p align="center">
  <img src="docs/widget-expanded-fr.png" alt="Expanded view in French" width="300" />&nbsp;
  <img src="docs/widget-wires.png" alt="Per-wire readings" width="400" />
</p>
</details>

## Logs and crash recovery

Settings → Logs shows what the widget and the background service have been doing: device connections, faults, shutdown rules, updates and errors, filterable by level, source and text. The list follows new events while you are scrolled to the end. The underlying files (`amptray.log` next to the settings, `service.log` in ProgramData) hold one JSON object per line and never grow past 2 MB; the oldest lines are dropped. If the widget crashes it writes the exception to the log and starts a fresh copy of itself; after three crashes within ten minutes it stays closed instead of looping.

## Legal

*WireView* and *Thermal Grizzly* are trademarks of Thermal Grizzly Holding GmbH; *NVIDIA* and *GeForce* are trademarks of NVIDIA Corporation, used only to identify the hardware this tool works with. Nothing from the official software or firmware is included; the requests it sends were determined for interoperability and the code is original. Built with .NET (MIT), System.IO.Ports (MIT), Microsoft TraceEvent (MIT), Avalonia with SkiaSharp and HarfBuzzSharp (MIT) and the Inter font (OFL) for the Linux widget, WiX Toolset (MS-RL, build time only) and GitHub Actions; the Windows build ships Intel PresentMon (MIT, see `PresentMon-LICENSE.txt`). Licensed under the MIT License.
