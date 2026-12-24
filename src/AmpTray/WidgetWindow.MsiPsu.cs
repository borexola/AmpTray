using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using AmpTray.Psu;

namespace AmpTray;

public partial class WidgetWindow
{
    private MsiPsuSettings? _psuOptions;
    private MsiPsuState _psuState = new(false, null, "");
    private StackPanel? _psuSummary, _psuFirst, _psuSecond;
    private TextBlock? _psuSummaryTitle, _psuFirstTitle, _psuSecondTitle, _psuNote;
    private readonly List<TextBlock> _psuSummaryValues = new();
    private readonly List<(TextBlock Value, ScaleTransform Fill)> _psuCurrents = new();
    private TextBlock? _psuDelta1, _psuDelta2;

    /// <summary>Use the same widget shell/view engine for PSU telemetry, without manufacturing WireView samples.</summary>
    internal void ConfigureMsiPsu(MsiPsuSettings options)
    {
        _psuOptions = options;
        if (_psuSummary == null)
        {
            _psuSummary = PsuSection(out _psuSummaryTitle);
            for (int i = 0; i < 3; i++)
            {
                var value = new TextBlock { FontSize = 11, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap };
                value.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                _psuSummaryValues.Add(value);
                _psuSummary.Children.Add(value);
            }
            _psuFirst = PsuSection(out _psuFirstTitle);
            _psuSecond = PsuSection(out _psuSecondTitle);
            AddPsuCurrents(_psuFirst);
            AddPsuCurrents(_psuSecond);
            _psuDelta1 = AddPsuDelta(_psuFirst);
            _psuDelta2 = AddPsuDelta(_psuSecond);
            _psuNote = new TextBlock { FontSize = 10, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
            _psuNote.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            // A section of its own stays visible when either connector group is hidden.
            var noteSection = new StackPanel();
            noteSection.Children.Add(_psuNote);
            Body.Children.Insert(1, _psuSummary);
            Body.Children.Insert(2, _psuFirst);
            Body.Children.Insert(3, _psuSecond);
            Body.Children.Insert(4, noteSection);
        }
        SetMeterless(true); // no GPU cable-power comparison, WireView voltages or faults
        SetPanels(false, false, false, false, options.Look.ShowGpu);
        _psuSummary.Visibility = Vis(options.ShowSummary);
        _psuFirst!.Visibility = Vis(options.ShowConnector1);
        _psuSecond!.Visibility = Vis(options.ShowConnector2);
        StatusDot.Visibility = MeterTitle.Visibility = TotalPower.Visibility = StatusText.Visibility = Visibility.Visible;
        TotalCurrent.Visibility = Visibility.Collapsed;
        MeterTitle.FontSize = 10;
        StatusText.TextWrapping = TextWrapping.Wrap;
        StatusText.MaxWidth = 250;
        SetRecording(false, null);
        SetClearFaultsAllowed(false);
        AutomationProperties.SetName(SettingsButton, "PSU settings");
        RenderMsiPsu();
    }

    internal void ShowMsiPsu(MsiPsuState state)
    {
        _psuState = state;
        RenderMsiPsu();
    }

    private void RenderMsiPsu()
    {
        if (_psuOptions == null || _psuSummary == null) return;
        var sample = _psuState.Sample;
        MeterTitle.Text = "MSI Ai1300TS";
        MeterTitle.ToolTip = "MSI MPG Ai1300TS PCIE5";
        SettingsButton.ToolTip = Loc.T("PSU settings");
        TotalPower.Text = PsuValue(sample?.OutputPowerW, "0.0", "W");
        TotalPower.ToolTip = Loc.T("Whole PSU");
        Ref(TotalPower, TextBlock.ForegroundProperty, sample == null ? "TextMuted" : "TextPrimary");
        Ref(StatusDot, System.Windows.Shapes.Shape.FillProperty, sample == null ? "IdleBrush" : "GraphBrush");
        StatusText.Text = sample == null ? Loc.T(_psuState.Status) : Loc.T("Experimental • read-only");
        _psuSummaryTitle!.Text = Loc.T("Whole PSU");
        _psuSummaryValues[0].Text = Loc.T("Efficiency") + "  " + PsuValue(sample?.EfficiencyPercent, "0.0", "%")
            + "     " + Loc.T("Fan") + "  " + PsuValue(sample?.FanRpm, "0", "RPM");
        _psuSummaryValues[1].Text = Loc.T("Internal temperature") + "  " + PsuValue(sample?.TemperatureC, "0.0", "°C");
        _psuSummaryValues[2].Text = "+12 V  " + PsuValue(sample?.Voltage12V, "0.000", "V")
            + "   +5 V  " + PsuValue(sample?.Voltage5V, "0.000", "V")
            + "   +3.3 V  " + PsuValue(sample?.Voltage3V3, "0.000", "V");
        _psuFirstTitle!.Text = Loc.T("Connector 1 — PSU-side currents");
        _psuSecondTitle!.Text = Loc.T("Connector 2 — PSU-side currents");
        _psuNote!.Text = Loc.T("No connector temperature or per-pin voltage sensors.");
        _psuDelta1!.Text = "ΔA  " + PsuValue(sample?.Connector1DeltaA, "0.000", "A");
        _psuDelta2!.Text = "ΔA  " + PsuValue(sample?.Connector2DeltaA, "0.000", "A");
        for (int i = 0; i < 12; i++)
        {
            double? value = sample == null ? null : i < 6 ? sample.Connector1Amps[i] : sample.Connector2Amps[i - 6];
            _psuCurrents[i].Value.Text = PsuValue(value, "0.000", "A");
            // Fixed display scale only, not a safety/protection threshold.
            _psuCurrents[i].Fill.ScaleX = Math.Clamp((value ?? 0) / 10, 0, 1);
        }
    }

    private static TextBlock AddPsuDelta(StackPanel panel)
    {
        var text = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0),
            ToolTip = Loc.T("Current delta: highest minus lowest of the six pins on this connector.") };
        text.SetResourceReference(TextBlock.ForegroundProperty, "GraphBrush");
        panel.Children.Add(text);
        return text;
    }

    private static StackPanel PsuSection(out TextBlock title)
    {
        var panel = new StackPanel();
        var divider = new Border();
        divider.SetResourceReference(StyleProperty, "Divider");
        panel.Children.Add(divider);
        title = new TextBlock { TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(StyleProperty, "SectionLabel");
        panel.Children.Add(title);
        return panel;
    }

    private void AddPsuCurrents(StackPanel panel)
    {
        for (int i = 0; i < 6; i++)
        {
            var row = new Grid { Height = 22 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            var number = new TextBlock { Text = (i + 1).ToString(CultureInfo.InvariantCulture), FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center };
            number.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            row.Children.Add(number);
            var track = new Border { Height = 5, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0), ClipToBounds = true };
            track.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            Grid.SetColumn(track, 1);
            var fill = new ScaleTransform(0, 1);
            var bar = new Border { CornerRadius = new CornerRadius(2), RenderTransform = fill };
            bar.SetResourceReference(Border.BackgroundProperty, "GraphBrush");
            track.Child = bar;
            track.ToolTip = Loc.T("Display scale: 0–10 A. Not a safety limit.");
            row.Children.Add(track);
            var text = new TextBlock { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            Grid.SetColumn(text, 2);
            row.Children.Add(text);
            panel.Children.Add(row);
            _psuCurrents.Add((text, fill));
        }
    }

    private static string PsuValue(double? value, string format, string unit) =>
        value is double v && double.IsFinite(v) ? v.ToString(format, CultureInfo.CurrentCulture) + " " + unit : Loc.T("n/a");
}
