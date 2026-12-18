using System;
using System.Collections.Generic;
using System.Text;
using Avalonia.Controls;

namespace AmpTray.Avalonia;

/// <summary>One entry of the app menu; the same list renders as the tray's native menu and the widget's context menu.</summary>
public sealed class MenuEntry
{
    public static readonly MenuEntry Separator = new() { IsSeparator = true, Text = () => "" };

    public required Func<string> Text { get; init; }
    public Func<bool>? Visible { get; init; }
    public Func<bool>? Checked { get; init; }
    public Func<bool>? Enabled { get; init; }
    public Action? Click { get; init; }
    public List<MenuEntry>? Children { get; init; }
    /// <summary>A submenu whose entries are worked out each time the menu is built (the list of screens).</summary>
    public Func<List<MenuEntry>>? ChildrenNow { get; init; }
    /// <summary>Entries worked out each time the menu is built and put in this entry's place (one per other card); this entry itself shows nothing.</summary>
    public Func<List<MenuEntry>>? InlineNow { get; init; }
    public bool IsSeparator { get; init; }
    /// <summary>
    /// What the click acts on when the text does not say it all (a screen's key, a card's id). Part of
    /// <see cref="MenuModel.Signature"/>: a menu whose entry now means another screen or card is replaced.
    /// </summary>
    public string Tag { get; init; } = "";
}

/// <summary>Builds Avalonia menus from <see cref="MenuEntry"/> lists. Texts and checks are read at build time, so rebuild to refresh.</summary>
public static class MenuModel
{
    public static ContextMenu ToContextMenu(IEnumerable<MenuEntry> entries)
    {
        var menu = new ContextMenu();
        foreach (var item in Items(entries)) menu.Items.Add(item);
        return menu;
    }

    private static IEnumerable<Control> Items(IEnumerable<MenuEntry> entries)
    {
        foreach (var e in Flatten(entries))
        {
            if (e.Visible != null && !e.Visible()) continue;
            if (e.IsSeparator) { yield return new Separator(); continue; }
            var m = new MenuItem { Header = e.Text() };
            if (e.Checked != null) { m.ToggleType = MenuItemToggleType.CheckBox; m.IsChecked = e.Checked(); }
            if (e.Enabled != null) m.IsEnabled = e.Enabled();
            if ((e.Children ?? e.ChildrenNow?.Invoke()) is { } children) foreach (var c in Items(children)) m.Items.Add(c);
            if (e.Click is Action click) m.Click += (_, _) => click();
            yield return m;
        }
    }

    /// <summary>The entries with every <see cref="MenuEntry.InlineNow"/> replaced by the entries it gives now.</summary>
    private static IEnumerable<MenuEntry> Flatten(IEnumerable<MenuEntry> entries)
    {
        foreach (var e in entries)
        {
            if (e.InlineNow == null) { yield return e; continue; }
            foreach (var inner in e.InlineNow()) yield return inner;
        }
    }

    public static NativeMenu ToNativeMenu(IEnumerable<MenuEntry> entries)
    {
        var menu = new NativeMenu();
        foreach (var e in Flatten(entries))
        {
            if (e.Visible != null && !e.Visible()) continue;
            if (e.IsSeparator) { menu.Items.Add(new NativeMenuItemSeparator()); continue; }
            var m = new NativeMenuItem(e.Text());
            if (e.Checked != null) { m.ToggleType = NativeMenuItemToggleType.CheckBox; m.IsChecked = e.Checked(); }
            if (e.Enabled != null) m.IsEnabled = e.Enabled();
            if ((e.Children ?? e.ChildrenNow?.Invoke()) is { } children) m.Menu = ToNativeMenu(children);
            if (e.Click is Action click) m.Click += (_, _) => click();
            menu.Items.Add(m);
        }
        return menu;
    }

    /// <summary>
    /// What a menu built from <paramref name="entries"/> now would show and do: every shown entry's text, check and enabled
    /// state, what its click acts on (<see cref="MenuEntry.Tag"/>), and its submenu's. Two equal signatures mean two menus
    /// that look and act the same, so the tray's need not be replaced (replacing it makes the desktop rebuild a menu that is open).
    /// </summary>
    public static string Signature(IEnumerable<MenuEntry> entries)
    {
        var sb = new StringBuilder();
        AppendSignature(sb, entries);
        return sb.ToString();
    }

    /// <summary>The same entries, in the same order, as <see cref="ToNativeMenu"/> puts in a menu.</summary>
    private static void AppendSignature(StringBuilder sb, IEnumerable<MenuEntry> entries)
    {
        foreach (var e in Flatten(entries))
        {
            if (e.Visible != null && !e.Visible()) continue;
            if (e.IsSeparator) { sb.Append("-\n"); continue; }
            // The text's length first, so no text can pass for the marks that follow it.
            string text = e.Text();
            sb.Append(text.Length).Append(':').Append(text);
            if (e.Tag.Length > 0) sb.Append("|t").Append(e.Tag.Length).Append(':').Append(e.Tag);
            if (e.Checked != null) sb.Append(e.Checked() ? "|c1" : "|c0");
            if (e.Enabled != null) sb.Append(e.Enabled() ? "|e1" : "|e0");
            if ((e.Children ?? e.ChildrenNow?.Invoke()) is { } children)
            {
                sb.Append('[');
                AppendSignature(sb, children);
                sb.Append(']');
            }
            sb.Append('\n');
        }
    }
}
