using System;
using System.Runtime.InteropServices;

namespace AmpTray.Platform;

/// <summary>Asks Windows whether a file carries a signature it trusts on this PC (WinVerifyTrust). No window, no network.</summary>
internal static class Authenticode
{
    /// <summary>0 when the file's signature is valid and leads to a trusted root; otherwise Windows' error (0x800B0100 = not signed, 0x800B0109 = root not trusted).</summary>
    /// <param name="handle">The file already open for reading, to look at exactly that one; or none, to open it by its path.</param>
    public static int Verify(string path, Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null)
    {
        IntPtr file = Marshal.StringToCoTaskMemUni(path);
        IntPtr info = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = file,
                hFile = handle?.DangerousGetHandle() ?? IntPtr.Zero,
            }, info, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = info,
                dwStateAction = WTD_STATEACTION_VERIFY,
                dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL,
            };
            var action = GenericVerifyV2;
            int result = WinVerifyTrust(InvalidHandle, ref action, ref data);
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(InvalidHandle, ref action, ref data);
            return result;
        }
        catch (Exception ex)
        {
            return ex.HResult != 0 ? ex.HResult : unchecked((int)0x80004005);
        }
        finally
        {
            Marshal.FreeCoTaskMem(info);
            Marshal.FreeCoTaskMem(file);
            GC.KeepAlive(handle);
        }
    }

    public static bool IsTrusted(string path) => Verify(path) == 0;

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
    private static readonly IntPtr InvalidHandle = new(-1); // no window to ask anything in
    private const uint WTD_UI_NONE = 2, WTD_REVOKE_NONE = 0, WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1, WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x10, WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath, hFile, pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData, pSIPClientData;
        public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData, pwszURLReference;
        public uint dwProvFlags, dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
}
