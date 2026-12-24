# AmpTray user guide

[← Back to README](../README.md)

## Install

Download a [stable release](https://github.com/borexola/AmpTray/releases), or open a successful [beta build](https://github.com/borexola/AmpTray/actions/workflows/build.yml?query=branch%3Abeta) and download its **Artifacts**. Packages are self-contained: no .NET installation needed.

- **Windows 10/11 x64:** run the MSI installer, or extract the portable ZIP and launch `AmpTray.exe`.
- **Linux x64/arm64:** extract the archive, run `sudo ./install.sh`, then launch AmpTray from your applications menu. Log out and back in if device permissions need refreshing.

GNOME users may need the AppIndicator extension for the tray icon. Linux does not support MSI PSU monitoring, the FPS counter or the RTSS overlay.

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
- **Windows extras:** an FPS counter supplied by the background service, plus an optional in-game overlay requiring RivaTuner Statistics Server. Enable the overlay in **Settings → Window**.

Press **Acknowledge** to silence an alert. WireView fault clearing is off by default and requires explicit permission in Settings; otherwise device access is read-only.

English, French, Danish and Polish are available. **Settings → Logs** shows connections, faults, shutdown events and errors.

## MSI PSU setup — experimental

Windows beta builds support the **MSI MPG Ai1300TS PCIE5 over USB**. Monitoring is off by default.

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

The updated **Windows background service** reads the PSU and keeps armed shutdown rules running after **Quit** and before sign-in. Install the matching beta MSI and enable background monitoring in **Settings → Window**. The app displays the service's readings; with no running service, it reads the PSU itself and must stay open for protection. Alarms require the app to remain open.

Existing PSU users must accept the updated notice once to allow background monitoring. Missing or stale readings stop rule timing and cancel a PSU countdown; unavailable telemetry is not protection. Thresholds are user choices, not manufacturer safety ratings.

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

## License

[MIT](../LICENSE). Unofficial; not affiliated with Thermal Grizzly, NVIDIA or MSI. Third-party components retain their own licenses, including [Intel PresentMon](../build/PresentMon-LICENSE.txt).
