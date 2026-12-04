using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace AmpTray.Avalonia;

/// <summary>
/// Tells the window manager that one of the app's windows belongs to another (WM_TRANSIENT_FOR), so
/// it stays in front of it: Settings over a full-screen panel that is always on top, whatever is clicked.
///
/// Avalonia's own owner is not used for this: it can only be given when a window is shown, and it
/// hides the owned window together with its owner, while the panel comes and goes with the view.
/// </summary>
internal static class X11Owner
{
    private const string X11 = "libX11.so.6";

    [DllImport(X11)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11)] private static extern int XSetTransientForHint(IntPtr display, IntPtr window, IntPtr owner);
    [DllImport(X11)] private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport(X11)] private static extern int XDeleteProperty(IntPtr display, IntPtr window, IntPtr property);
    [DllImport(X11)] private static extern int XSync(IntPtr display, bool discard);

    /// <summary>Makes <paramref name="dialog"/> belong to <paramref name="owner"/>, or to no window (null). Both have to be on screen.</summary>
    public static void Set(Window dialog, Window? owner)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (dialog.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } child) return;
        IntPtr parent = IntPtr.Zero;
        if (owner != null)
        {
            if (owner.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } p) return;
            parent = p.Handle;
        }
        try
        {
            IntPtr display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            try
            {
                if (parent != IntPtr.Zero) XSetTransientForHint(display, child.Handle, parent);
                else XDeleteProperty(display, child.Handle, XInternAtom(display, "WM_TRANSIENT_FOR", false));
                XSync(display, false);
            }
            finally { XCloseDisplay(display); }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
