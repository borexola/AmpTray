using System;
using System.Collections.Generic;
using AmpTray.Platform;
using AmpTray.Psu;

namespace AmpTray;

public partial class App : IMsiPsuSettingsHost
{
    // Internal injection seam used by the VM harness; no command-line or environment bypass of consent.
    internal static Func<IMsiPsuAccess> MsiPsuAccessFactory { get; set; } = () => new WindowsMsiPsuAccess();
    private IMsiPsuAccess? _msiPsuAccess;
    private MsiPsuMonitor? _msiPsuMonitor;
    private MsiPsuWindow? _msiPsuWindow;

    public IReadOnlyList<MsiPsuDevice> DiscoverMsiPsus() =>
        (_msiPsuAccess ??= MsiPsuAccessFactory()).Discover();
    public MsiPsuState MsiPsuState => _msiPsuMonitor?.State ?? new(false, null, "");

    private void ApplyMsiPsu()
    {
        var options = _settings.MsiPsu;
        bool present = false;
        if (options.CanMonitor)
        {
            try
            {
                foreach (var device in DiscoverMsiPsus())
                    if (string.Equals(device.Id, options.DeviceId, StringComparison.OrdinalIgnoreCase)) present = true;
            }
            catch { /* Unknown presence is not permission to expose or open the saved device. */ }
        }
        if (!options.CanMonitor || !present)
        {
            // Keep an accepted preference across temporary disconnection, but no worker/panel on a
            // PC where the selected PSU is absent. Discovery never opens a device.
            _msiPsuMonitor?.Configure(new MsiPsuSettings(), _settings.PollMs);
            _msiPsuWindow?.CloseForDisable();
            _msiPsuWindow = null;
            return;
        }
        if (_msiPsuMonitor == null)
        {
            _msiPsuMonitor = new(_msiPsuAccess ??= MsiPsuAccessFactory());
            _msiPsuMonitor.Changed += () =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.BeginInvoke(() =>
                    {
                        // Read current state, so a queued sample cannot resurrect a disabled panel.
                        if (_settings.MsiPsu.CanMonitor) _msiPsuWindow?.Update(MsiPsuState);
                    });
            };
        }
        _msiPsuMonitor.Configure(options, _settings.PollMs);
        if (_msiPsuWindow == null)
        {
            _msiPsuWindow = new(options);
            _msiPsuWindow.HideRequested += () => { options.ShowPanel = false; _msiPsuWindow?.Hide(); _settings.Save(); _settingsWindow?.SyncFromSettings(); };
            _msiPsuWindow.SettingsRequested += () => OpenSettings("PSU");
            _msiPsuWindow.PositionSaved += () => _settings.Save();
        }
        _msiPsuWindow.Update(MsiPsuState);
        ShowMsiPsu();
    }

    private void ShowMsiPsu(bool restore = false)
    {
        if (_msiPsuWindow == null) return;
        if (_settings.MsiPsu.CanMonitor && _settings.MsiPsu.ShowPanel && _settings.Visible)
        {
            _msiPsuWindow.Reveal(restore);
        }
        else _msiPsuWindow.Hide();
    }

    private void CloseMsiPsu()
    {
        _msiPsuMonitor?.Dispose();
        // Give cancelled overlapped I/O time to release the shared mutex before process teardown.
        // Opening a native device is not interruptible, so application Exit remains bounded.
        try { _msiPsuMonitor?.Completion.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _msiPsuWindow?.CloseForDisable();
        _msiPsuWindow = null;
    }
}
