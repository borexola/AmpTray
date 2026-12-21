using System;
using System.Runtime.InteropServices;

namespace AmpTray.OverlayApp;

/// <summary>
/// The Windows functions the overlay uses. Plain values and pointers only (BOOL is an int), so that nothing has to be
/// converted on the way and no marshalling code is generated.
/// </summary>
internal static unsafe class Native
{
    // ===== kernel32 / advapi32 =====
    public const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;
    public const uint SYNCHRONIZE = 0x00100000;
    public const uint TOKEN_QUERY = 0x0008;
    public const int TokenUIAccess = 26;
    public const uint WAIT_TIMEOUT = 0x102;

    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern int SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] public static extern int SetDllDirectoryW(string path);
    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern IntPtr OpenProcess(uint access, int inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern int CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", ExactSpelling = true)] public static extern IntPtr GetModuleHandleW(char* name);
    [DllImport("advapi32.dll", ExactSpelling = true)] public static extern int OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", ExactSpelling = true)] public static extern int GetTokenInformation(IntPtr token, int infoClass, void* value, int length, uint* returned);

    // ===== user32 =====
    public const uint WM_DESTROY = 0x0002, WM_MOUSEACTIVATE = 0x0021, WM_NCHITTEST = 0x0084, WM_TIMER = 0x0113, WM_APP = 0x8000;
    public const int MA_NOACTIVATE = 3, HTTRANSPARENT = -1;
    public const uint WS_POPUP = 0x80000000;
    public const int WS_CAPTION = 0x00C00000;
    public const uint WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    public const int GWL_STYLE = -16;
    public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const int MDT_EFFECTIVE_DPI = 0;
    public const int DWMWA_CLOAKED = 14;
    public const uint ULW_ALPHA = 2;
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int W, H; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; public uint lPrivate; }
    [StructLayout(LayoutKind.Sequential)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", ExactSpelling = true)] public static extern ushort RegisterClassExW(WNDCLASSEXW* c);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern IntPtr CreateWindowExW(uint exStyle, char* className, char* title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int GetMessageW(MSG* msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int TranslateMessage(MSG* msg);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern IntPtr DispatchMessageW(MSG* msg);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int PostMessageW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint milliseconds, IntPtr callback);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int KillTimer(IntPtr hWnd, UIntPtr id);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int ShowWindow(IntPtr hWnd, int how);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, delegate* unmanaged<IntPtr, uint, IntPtr, int, int, uint, uint, void> callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int GetWindowLongW(IntPtr hWnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int GetWindowRect(IntPtr hWnd, RECT* rect);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, uint* pid);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int GetClassNameW(IntPtr hWnd, char* name, int max);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int GetMonitorInfoW(IntPtr monitor, MONITORINFO* info);
    [DllImport("user32.dll", ExactSpelling = true)] public static extern int UpdateLayeredWindow(IntPtr hWnd, IntPtr screenDc, POINT* at, SIZE* size, IntPtr sourceDc, POINT* sourceAt, uint key, BLENDFUNCTION* blend, uint flags);
    [DllImport("shcore.dll", ExactSpelling = true)] public static extern int GetDpiForMonitor(IntPtr monitor, int type, uint* dpiX, uint* dpiY);
    [DllImport("dwmapi.dll", ExactSpelling = true)] public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, void* value, int size);

    // ===== gdi32 =====
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll", ExactSpelling = true)] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll", ExactSpelling = true)] public static extern int DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", ExactSpelling = true)] public static extern IntPtr CreateDIBSection(IntPtr dc, BITMAPINFOHEADER* info, uint usage, void** bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll", ExactSpelling = true)] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll", ExactSpelling = true)] public static extern int DeleteObject(IntPtr obj);

    // ===== GDI+ (gdiplus.dll, flat API): text as outlines, anti-aliased, into our own pixels =====
    public const int UnitPixel = 2;
    public const int FontStyleRegular = 0, FontStyleBold = 1;
    public const int SmoothingModeAntiAlias = 4, PixelOffsetModeHalf = 4, TextRenderingHintAntiAlias = 4;
    public const int LineJoinRound = 2, FillModeWinding = 1;
    public const int StringFormatFlagsMeasureTrailingSpaces = 0x0800, StringFormatFlagsNoWrap = 0x1000, StringFormatFlagsNoClip = 0x4000;
    /// <summary>32 bits per pixel, alpha already multiplied in: what a layered window takes.</summary>
    public const int PixelFormat32bppPARGB = 0x000E200B;

    [StructLayout(LayoutKind.Sequential)] public struct RectF { public float X, Y, W, H; }
    [StructLayout(LayoutKind.Sequential)] public struct GdiplusStartupInput { public uint Version; public IntPtr DebugCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }

    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdiplusStartup(UIntPtr* token, GdiplusStartupInput* input, void* output);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCreateFontFamilyFromName(char* name, IntPtr collection, IntPtr* family);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipGetGenericFontFamilySansSerif(IntPtr* family);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipGetEmHeight(IntPtr family, int style, ushort* value);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipGetLineSpacing(IntPtr family, int style, ushort* value);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCreateFont(IntPtr family, float emSize, int style, int unit, IntPtr* font);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDeleteFont(IntPtr font);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipStringFormatGetGenericTypographic(IntPtr* format);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCloneStringFormat(IntPtr format, IntPtr* clone);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipSetStringFormatFlags(IntPtr format, int flags);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, void* scan0, IntPtr* bitmap);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDisposeImage(IntPtr image);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipGetImageGraphicsContext(IntPtr image, IntPtr* graphics);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDeleteGraphics(IntPtr graphics);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipSetSmoothingMode(IntPtr graphics, int mode);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipSetPixelOffsetMode(IntPtr graphics, int mode);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipSetTextRenderingHint(IntPtr graphics, int hint);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipMeasureString(IntPtr graphics, char* text, int length, IntPtr font, RectF* layout, IntPtr format, RectF* bounds, int* chars, int* lines);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCreatePath(int fillMode, IntPtr* path);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDeletePath(IntPtr path);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipAddPathString(IntPtr path, char* text, int length, IntPtr family, int style, float emSize, RectF* layout, IntPtr format);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCreatePen1(uint argb, float width, int unit, IntPtr* pen);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipSetPenLineJoin(IntPtr pen, int join);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDeletePen(IntPtr pen);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipCreateSolidFill(uint argb, IntPtr* brush);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDeleteBrush(IntPtr brush);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipDrawPath(IntPtr graphics, IntPtr pen, IntPtr path);
    [DllImport("gdiplus.dll", ExactSpelling = true)] public static extern int GdipFillPath(IntPtr graphics, IntPtr brush, IntPtr path);
}
