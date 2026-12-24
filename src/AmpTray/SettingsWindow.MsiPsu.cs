using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using AmpTray.Psu;

namespace AmpTray;

public interface IMsiPsuSettingsHost
{
    IReadOnlyList<MsiPsuDevice> DiscoverMsiPsus();
    MsiPsuState MsiPsuState { get; }
}

public partial class SettingsWindow
{
    private IReadOnlyList<MsiPsuDevice> _msiPsuDevices = Array.Empty<MsiPsuDevice>();
    private bool HasMsiPsu => _msiPsuDevices.Count != 0;

    private void ReadMsiPsus()
    {
        try { _msiPsuDevices = (_host as IMsiPsuSettingsHost)?.DiscoverMsiPsus() ?? Array.Empty<MsiPsuDevice>(); }
        catch { _msiPsuDevices = Array.Empty<MsiPsuDevice>(); }
    }

    internal const string PsuRiskNotice =
        "Experimental read-only monitoring for the MSI MPG Ai1300TS PCIE5.\n\n" +
        "AmpTray sends sensor-query messages to read PSU telemetry. It does not change PSU settings, fan controls, protection settings or firmware, and cannot clear PSU faults.\n\n" +
        "This is unofficial software, not tested or endorsed by MSI. Read-only does not mean risk-free. You use it at your own risk. The author accepts no responsibility for damage, loss or other consequences.\n\n" +
        "Monitoring runs while AmpTray is open and remains enabled on future launches until you switch it off. It does not provide PSU fault protection or automatic shutdown.\n\n" +
        "Enable read-only monitoring?";

    private void BuildMsiPsuEntry()
    {
        if (!HasMsiPsu || _host is not IMsiPsuSettingsHost) return;
        Header(Loc.T("Optional PSU monitoring"), Loc.T("MSI MPG Ai1300TS PCIE5 — Windows USB detection only until you opt in."));
        var options = _s.MsiPsu;
        var enable = Switch(options.CanMonitor, Labelled(Loc.T("Enable read-only PSU monitoring"),
            Loc.T("Off by default. Enabling requires accepting the risk notice.")));
        AutomationProperties.SetName(enable, "Enable read-only PSU monitoring");
        Page.Children.Add(enable);
        if (!options.CanMonitor)
        {
            var devices = _msiPsuDevices;
            // Device paths/serial numbers are identifiers, never labels or diagnostic text.
            var picker = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 6) };
            for (int i = 0; i < devices.Count; i++)
                picker.Items.Add(new ComboBoxItem { Content = "MSI MPG Ai1300TS PCIE5" + (devices.Count > 1 ? $" ({i + 1})" : ""), Tag = devices[i] });
            picker.SelectedIndex = devices.Count == 1 ? 0 : -1;
            if (devices.Count > 1) { Label(Loc.T("Choose the detected PSU")); Page.Children.Add(picker); }
            Note(devices.Count > 0 ? Loc.T("Compatible USB device detected. Detection does not open or poll the PSU.")
                : Loc.T("No compatible PSU detected. Check its USB data connection, then refresh."));
            enable.IsEnabled = devices.Count > 0;
            var refresh = new Button { Content = Loc.T("Refresh PSU detection"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left };
            refresh.Click += (_, _) => ShowPage("Window");
            Page.Children.Add(refresh);
            enable.Click += (_, _) =>
            {
                enable.IsChecked = false; // requesting the dialog is not permission to read
                if (picker.SelectedItem is not ComboBoxItem { Tag: MsiPsuDevice device }) return;
                if (MessageBox.Show(this, Loc.T(PsuRiskNotice), Loc.T("Read-only PSU monitoring — accept the risk"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                options.DeviceId = device.Id;
                options.AcceptedNotice = MsiPsuSettings.CurrentConsent;
                options.Enabled = true;
                options.Look = WidgetLook.From(_s);
                Changed();
                ShowPage("PSU");
            };
        }
        else
        {
            enable.Click += (_, _) =>
            {
                options.Disable();
                Changed();
                ShowPage("Window");
            };
            var open = new Button { Content = Loc.T("PSU panels and settings"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left };
            open.Click += (_, _) => ShowPage("PSU");
            Page.Children.Add(open);
        }
    }

    private void BuildMsiPsuPage()
    {
        if (!HasMsiPsu || !_s.MsiPsu.CanMonitor || _host is not IMsiPsuSettingsHost host) return;
        var options = _s.MsiPsu;
        Header("MSI MPG Ai1300TS PCIE5", Loc.T("Experimental • read-only • enabled at your own risk"));
        Toggle(Loc.T("Show PSU card"), Loc.T("Its own floating widget, placed and expanded on its own."),
            () => options.ShowPanel, v => options.ShowPanel = v);
        Toggle(Loc.T("Show WireView / GPU card"), Loc.T("GPU readings remain available on the PSU card."),
            () => _s.MainWidgetShows, v => _s.MainWidgetShown = v);
        if (Page.Children[Page.Children.Count - 1] is CheckBox mainShow)
        {
            void EnableMainSwitch() => mainShow.IsEnabled = _s.PsuWidgetAvailable || _s.ExtraCards.Any(c => c.Shows);
            EnableMainSwitch();
            _syncs.Add(EnableMainSwitch);
        }
        Segmented(Loc.T("Show as"), new[] { (Loc.T("Floating widget"), Ui.ViewModes.Widget), (Loc.T("Window"), Ui.ViewModes.Window),
            (Loc.T("Full screen"), Ui.ViewModes.FullScreen) }, () => options.View, v => options.View = v);
        Header(Loc.T("Panels"), null);
        Toggle(Loc.T("PSU summary"), Loc.T("Whole-PSU output, efficiency, internal temperature, fan and shared rail voltages."),
            () => options.ShowSummary, v => options.ShowSummary = v);
        Toggle(Loc.T("Connector 1 currents"), Loc.T("Six PSU-side current channels, in the manufacturer's numbering."),
            () => options.ShowConnector1, v => options.ShowConnector1 = v);
        Toggle(Loc.T("Connector 2 currents"), null, () => options.ShowConnector2, v => options.ShowConnector2 = v);
        Toggle(Loc.T("GPU"), Loc.T("GPU readings remain available on the PSU card."),
            () => options.Look.ShowGpu, v => options.Look.ShowGpu = v);
        Toggle(Loc.T("GPU temperature"), null, () => options.Look.ShowGpuTemp, v => options.Look.ShowGpuTemp = v);
        Header(Loc.T("Floating widget"), null);
        WidgetRows(options.Look, first: false);
        Header(Loc.T("Read-only PSU monitoring — accept the risk"), null);
        Note(Loc.T("The author accepts no responsibility for damage, loss or other consequences."));
        var stop = new Button { Content = Loc.T("Disable PSU monitoring"), Style = Res("PillButton"), HorizontalAlignment = HorizontalAlignment.Left };
        stop.Click += (_, _) => { options.Disable(); Changed(); ShowPage("Window"); };
        Page.Children.Add(stop);
        Note(Loc.T("PSU temperature is not GPU connector temperature. Rail voltage is shared, not measured separately at each pin. These readings do not feed WireView fault, logging or auto-shutdown rules."));
        Note(Loc.T("Only telemetry queries are sent. AmpTray does not initialise or configure the PSU. If it is not ready, monitoring stops; no additional commands are tried."));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(status);
        void Update()
        {
            var state = host.MsiPsuState;
            status.Text = state.Sample != null ? Loc.T("Receiving read-only PSU telemetry.")
                : Loc.T(state.Status);
        }
        Update();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Update();
        timer.Start();
        _leave.Add(timer.Stop);
    }
}
