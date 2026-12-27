# AmpTray user guide

[← Back to README](../README.md)

## Install

Download a [stable release](https://github.com/borexola/AmpTray/releases), or open a successful [beta build](https://github.com/borexola/AmpTray/actions/workflows/build.yml?query=branch%3Abeta) and download its **Artifacts**. Packages are self-contained: no .NET installation needed.

- **Windows 10/11 x64:** run the MSI installer, or extract the portable ZIP and launch `AmpTray.exe`.
- **Linux x64/arm64:** extract the archive, run `sudo ./install.sh`, then launch AmpTray from your applications menu. Log out and back in if device permissions need refreshing.

GNOME users may need the AppIndicator extension for the tray icon. Linux does not support MSI PSU monitoring or the RTSS overlay.

## Use the widget

| Action | Control |
| --- | --- |
| Move | Drag the widget |
| Expand or collapse | Double-click, or hover for the expand button |
| Open Settings | Hover for the gear button |
| Open the menu | Right-click the widget or tray icon |
| Show or hide | Click the tray icon, or configure a hotkey in Settings |
| Change view | Choose **Show as** in the menu |
| Toggle full screen | **F11** in a window; **Esc** leaves full screen |

Settings controls panels, appearance, opacity, text size, always-on-top behaviour and a global show/hide hotkey. Multiple cards can have their own look and placement. OLED options include pixel shift and dimming when idle.

The main floating widget starts compact. The PSU card remembers its expansion and keeps its selected panels in either layout.

## Readings and alerts

- **WireView:** per-wire current and voltage, temperatures, faults and power graphs.
- **NVIDIA GPU:** temperature, load, power, VRAM and expanded GPU details.
- **Logging and protection:** CSV logging, custom alerts and optional automatic shutdown, which is **off by default**.
- **Windows extras:** an FPS counter supplied by the background service, plus an optional in-game overlay through RivaTuner Statistics Server or, experimentally, AmpTray's own overlay window (**Draw with: AmpTray window**; it needs the installer's overlay option, which adds a certificate trusted for AmpTray only on this PC). Enable the overlay in **Settings → Window**.

Press **Acknowledge** to silence an alert. WireView fault clearing is off by default and requires explicit permission in Settings; otherwise device access is read-only.

English, French, Danish and Polish are available. **Settings → Logs** shows connections, faults, shutdown events and errors.

The tray's six live bars and WireView tooltip readings follow the **first connected WireView in
card order**, even when it belongs to another GPU or its card is hidden. If it disconnects,
the tray falls back to the next connected WireView.

## Linux automatic FPS — experimental

1. Open **Settings → Panels → Automatic FPS** (or **Card 1** when using multiple cards).
2. Enable **Vulkan FPS**, then launch or restart the game. Keep AmpTray running.
3. The main widget shows the application's name and FPS, without an in-game overlay or per-game launch options.

AmpTray registers a small, automatically loaded **Vulkan layer** for your user. It counts successful presentation calls on the busiest swapchain, samples about twice per second, and shows the busiest reporting application. It does **not** select the foreground window or measure frames actually displayed by the compositor. If several applications are rendering, check the name beside the counter. Readings expire after two seconds without samples.

- Supports 64-bit native Vulkan; designed for 64-bit Proton/Wine games using **DXVK or VKD3D**. Works independently of NVIDIA telemetry.
- Native X11/Xwayland and Wayland rendering have been checked with software Vulkan. A container that hides your session's runtime folder, as the Steam runtime does, has also been checked that way. **Real Proton games, Flatpak/Snap and hardware-driver combinations still need compatibility testing.** A sandbox must expose the layer library and its manifest, and share the desktop's network namespace.
- OpenGL, 32-bit Vulkan applications, software renderers without Vulkan, and games that disable third-party layers are not covered. `n/a` means no current sample, not zero FPS.
- Switching off removes the registration and receiver. Quit also removes them; the setting is remembered for the next AmpTray launch. A running game's loaded layer remains until that game exits. Start AmpTray before launching games.
- For a specific incompatible game, the optional environment variable `AMPTRAY_FPS_DISABLE=1` tells the Vulkan loader to omit this layer. Normal use requires no launch variables.

The manifest is `amptray_fps.json` under `$XDG_CONFIG_HOME/vulkan/implicit_layer.d` (normally `~/.config/vulkan/implicit_layer.d`). It points to `libamptray_fps.so` beside AmpTray. Samples travel through a local Unix socket named after `$XDG_RUNTIME_DIR` (an abstract address, so no file is created); AmpTray accepts them only from your own user. Nothing is logged to disk or sent over the network. Disable FPS or quit AmpTray before moving a portable installation or uninstalling it. After an abnormal exit, removing that one manifest manually disables automatic loading.

## MSI PSU setup — experimental

AmpTray for Windows supports the **MSI MPG Ai1300TS PCIE5 over USB**. Monitoring is off by default.

1. Open **Settings → Window**. The option appears only when a compatible PSU is detected.
2. Enable **read-only PSU monitoring** and accept the risk notice.
3. Open **Settings → PSU** to choose readings, visibility and appearance.

Show both the PSU and WireView/GPU cards, or hide either independently. GPU readings remain available on the PSU card. If you use only one connector, turn off the unused **Connector 1 currents** or **Connector 2 currents** section.

The card shows PSU output, efficiency, internal temperature, fan speed, rail voltages and two groups of connector currents. These are not GPU-end connector temperatures or individual pin-voltage measurements.

Each connector shows **ΔA**: the highest minus lowest current across its six pins, calculated separately for each connector.

### PSU alarms and automatic shutdown

- **Settings → Alerts → PSU alarm thresholds:** add a rule, choose the reading, above/below threshold and hold time. Uses the same sound, flash, notification and **Acknowledge** controls as WireView.
- **Settings → Auto shutdown → PSU shutdown thresholds:** add independent rules, then use **Armed** and **Before shutting down** at the top of the page. Shutdown is off by default. Rules need at least 10 seconds and two fresh readings; use **Cancel** to suppress an active occurrence until it clears.
- Readings include each connector's highest pin current and current delta, PSU internal temperature, output power, rail voltages and fan speed. Hiding a connector does not disable its rules.

The **Windows background service** reads the PSU and keeps armed shutdown rules running after **Quit** and before sign-in. Enable background monitoring in **Settings → Window**. The app displays the service's readings; with no running service, it reads the PSU itself and must stay open for protection. Alarms require the app to remain open.

Existing PSU users must accept the updated notice once to allow background monitoring. Missing or stale readings stop rule timing and cancel a PSU countdown; unavailable telemetry is not protection. If the PSU reader loses contact with the device (no reply, unplugged, or in use by another program), AmpTray closes the connection and tries again by itself: after 2 seconds, then at growing intervals of up to a minute. A rule you cancelled stays cancelled through such a break, until its reading is seen back in range. Thresholds are user choices, not manufacturer safety ratings.

No PSU settings, fan controls or firmware are changed: automatic shutdown shuts down **Windows**. PSU readings are not included in CSV logging or in-game overlays.

**Use at your own risk.** Read-only does not mean risk-free; the author accepts no responsibility for damage, loss or other consequences.

## Background monitoring and Quit

**Quit closes the widget, not the installed background service.** The service continues monitoring, logging and configured shutdown protection. Manage background monitoring in **Settings → Window**.

On Windows, `AmpTray.exe /service` and its `PresentMon.exe` FPS helper may remain running after Quit. To identify the service, enable the **Command line** column in Task Manager → **Details** and look for `/service`.

On Linux, the background service is `amptray-monitor`. The desktop widget can also run without it.

## Build from source

Requires the **.NET 10 SDK**. Run from the repository root:

| Platform | Build | Test | Package |
| --- | --- | --- | --- |
| Windows | `dotnet build` | `dotnet test` | `.\build\build.ps1` |
| Linux | `dotnet build src/AmpTray.Avalonia` | `dotnet test tests/AmpTray.Core.Tests` | `./build/build-linux.sh` |

Linux packaging also needs a C compiler and Vulkan headers (`build-essential libvulkan-dev` on Ubuntu). Building both architectures on x64 additionally needs `gcc-aarch64-linux-gnu`; use `RIDS=linux-x64` for only x64. For a development build, run `sh build/linux/build-fps-layer.sh src/AmpTray.Avalonia/bin/Debug/net10.0/libamptray_fps.so` after `dotnet build`. The native library is bundled in release tarballs; end users do not need development packages.

## License

[MIT](../LICENSE). Unofficial; not affiliated with Thermal Grizzly, NVIDIA or MSI. Third-party components retain their own licenses, including [Intel PresentMon](../build/PresentMon-LICENSE.txt).
