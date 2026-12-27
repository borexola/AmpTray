using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AmpTray.Logging;
using AmpTray.Overlay;
using AmpTray.Service;
using Microsoft.Win32.SafeHandles;

namespace AmpTray.Platform;

/// <summary>
/// Signs AmpTray's overlay program on this PC so that Windows gives it uiAccess (its window then shows above games).
/// Run by the installer, elevated: <c>AmpTray.exe /sign-overlay</c> after the files are in place, and
/// <c>AmpTray.exe /unsign-overlay</c> on removal. It makes a key and a certificate (<see cref="OverlayCertificate"/>),
/// signs that one file, puts the public certificate into the PC's trusted roots and deletes the key: nothing else can
/// ever be signed with it. It signs only where ordinary users can change neither the folder nor the file
/// (<see cref="OverlayFileAccess"/>), and through one open handle, so the file looked at is the file signed.
/// Steps are logged to the service log (no key material).
/// </summary>
public static class OverlaySigning
{
    public const string OverlayExe = "AmpTray.Overlay.exe";
    private const int Ok = 0, Failed = 1, NotInstalled = 2, NoOverlay = 3, NotProtected = 4;
    private const int VerifyTries = 10, VerifyWaitMs = 500;

    /// <summary>Elevated entry point (AmpTray.exe /sign-overlay). Returns a process exit code.</summary>
    public static int Sign()
    {
        string? folder = OwnFolderUnderProgramFiles();
        if (folder == null)
        {
            Log(LogLevel.Warning, "Overlay signing refused: AmpTray is not installed under Program Files");
            return NotInstalled;
        }
        string exe = Path.Combine(folder, OverlayExe);
        if (!File.Exists(exe))
        {
            Log(LogLevel.Warning, "Overlay signing failed: the overlay program is not there");
            return NoOverlay;
        }

        // Held open from the look at its access list to the last look at its signature: others may read it meanwhile,
        // nobody can write, replace or delete it.
        FileStream file;
        try
        {
            string? problem = AccessProblem(new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
            if (problem != null)
            {
                Log(LogLevel.Warning, $"Overlay signing refused: AmpTray's folder is not protected from ordinary users: {problem}");
                return NotProtected;
            }
            file = new FileStream(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "Overlay signing failed: the folder or the overlay program could not be looked at: " + ex.Message);
            return Failed;
        }
        using var held = file;
        try
        {
            string? problem = (File.GetAttributes(file.SafeFileHandle) & FileAttributes.ReparsePoint) != 0
                ? "it is a link"
                : AccessProblem(file.GetAccessControl());
            if (problem != null)
            {
                Log(LogLevel.Warning, $"Overlay signing refused: the overlay program is not protected from ordinary users: {problem}");
                return NotProtected;
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "Overlay signing failed: the overlay program could not be looked at: " + ex.Message);
            return Failed;
        }

        string container = "AmpTray-overlay-" + Guid.NewGuid().ToString("N");
        CngKey? key = null;
        string? added = null;
        bool done = false, keyHandled = false, keyGone = false;
        try
        {
            int removed = RemoveCertificates();
            if (removed > 0) Log(LogLevel.Info, $"Overlay signing: removed {removed} earlier certificate(s)");

            key = CngKey.Create(CngAlgorithm.Rsa, container, new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                ExportPolicy = CngExportPolicies.None,
                Parameters = { new CngProperty("Length", BitConverter.GetBytes(OverlayCertificate.KeyBits), CngPropertyOptions.None) },
            });
            using var rsa = new RSACng(key);
            using var certificate = OverlayCertificate.Create(rsa, DateTimeOffset.UtcNow);
            string thumbprint = certificate.Thumbprint;
            Log(LogLevel.Info, $"Overlay signing: certificate {thumbprint} made, valid to {certificate.NotAfter:yyyy-MM-dd}");

            SignFile(exe, file.SafeFileHandle, certificate);
            Log(LogLevel.Info, "Overlay signing: the overlay program is signed");

            using (var pub = OverlayCertificate.PublicOnly(certificate))
            using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                store.Add(pub);
                added = thumbprint;
            }
            Log(LogLevel.Info, "Overlay signing: the certificate is trusted on this PC");

            file.Flush(true);
            // The key goes before the signature is looked at: nothing more is signed with it whatever comes next.
            keyGone = DeleteKey(key, container);
            keyHandled = true;
            if (!keyGone) throw new InvalidOperationException("the signing key could not be deleted");
            Log(LogLevel.Info, "Overlay signing: the signing key is deleted");

            // Windows may need a moment to see a root certificate that was only just added (seen once, right after
            // another certificate of ours was removed): "root not trusted" is asked again, on the same open file.
            // Any other answer is final at once.
            int verify = 0, tries = 0;
            while (true)
            {
                tries++;
                verify = Authenticode.Verify(exe, file.SafeFileHandle);
                if (!OverlayCertificate.RootNotSeenYet(verify) || tries >= VerifyTries) break;
                System.Threading.Thread.Sleep(VerifyWaitMs);
            }
            Log(LogLevel.Info, $"Overlay signing: Windows looked at the signature {tries} time(s)");
            if (verify != 0) throw new InvalidOperationException($"Windows does not accept the signature (0x{verify:X8}) after {tries} tries");
            done = true;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "Overlay signing failed: " + ex.Message);
        }
        finally
        {
            // The key goes whatever happened: with it gone the certificate can sign nothing more.
            if (!keyHandled)
            {
                keyGone = DeleteKey(key, container);
                if (keyGone) Log(LogLevel.Info, "Overlay signing: the signing key is deleted");
            }
            if (!keyGone)
            {
                Log(LogLevel.Error, "Overlay signing failed: the signing key could not be deleted; the certificate is not kept");
                done = false;
            }
            if (!done && added != null)
            {
                try { RemoveCertificates(); }
                catch (Exception ex) { Log(LogLevel.Error, "Overlay signing failed: the certificate could not be removed again: " + ex.Message); }
            }
        }
        if (done) Log(LogLevel.Info, "Overlay signing done: Windows accepts the overlay program's signature");
        return done ? Ok : Failed;
    }

    /// <summary>Elevated entry point (AmpTray.exe /unsign-overlay): takes our certificates out of the trusted roots. Nothing to remove is fine.</summary>
    public static int Unsign()
    {
        try
        {
            int removed = RemoveCertificates();
            if (removed > 0) Log(LogLevel.Info, $"Overlay certificate removed ({removed})");
            return Ok;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "Overlay certificate removal failed: " + ex.Message);
            return Failed;
        }
    }

    /// <summary>The folder of this exe when it is under Program Files (where Windows allows uiAccess), else null.</summary>
    private static string? OwnFolderUnderProgramFiles()
    {
        string? exe = Environment.ProcessPath;
        string? folder = exe == null ? null : Path.GetDirectoryName(Path.GetFullPath(exe));
        if (folder == null) return null;
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(p => p.Length > 0).Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar);
        return roots.Any(root => (folder + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase)) ? folder : null;
    }

    /// <summary>Null when only Windows and administrators own it and may change it (<see cref="OverlayFileAccess"/>); otherwise why not.</summary>
    private static string? AccessProblem(FileSystemSecurity security)
    {
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        string owner = raw.Owner?.Value ?? "";
        if (raw.DiscretionaryAcl == null) return OverlayFileAccess.Problem(owner, null);
        var entries = new List<OverlayAccessEntry>();
        foreach (GenericAce ace in raw.DiscretionaryAcl)
        {
            if (ace is CommonAce common && common.AceQualifier is AceQualifier.AccessAllowed or AceQualifier.AccessDenied)
                entries.Add(new OverlayAccessEntry(common.SecurityIdentifier.Value, common.AceQualifier == AceQualifier.AccessAllowed,
                    unchecked((uint)common.AccessMask), (common.AceFlags & AceFlags.InheritOnly) != 0));
            else if (ace.AceType is AceType.AccessDenied or AceType.AccessDeniedObject or AceType.AccessDeniedCallback or AceType.AccessDeniedCallbackObject)
                continue; // takes rights away only
            else
                return $"its access list has an entry of a kind not known here ({ace.AceType})";
        }
        return OverlayFileAccess.Problem(owner, entries);
    }

    /// <summary>Removes every certificate of ours (<see cref="OverlayCertificate.IsOurs"/>) from the PC's trusted roots; returns how many.</summary>
    private static int RemoveCertificates()
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        var ours = new List<X509Certificate2>();
        foreach (var certificate in store.Certificates)
        {
            if (OverlayCertificate.IsOurs(certificate)) ours.Add(certificate);
            else certificate.Dispose();
        }
        foreach (var certificate in ours)
        {
            store.Remove(certificate);
            certificate.Dispose();
        }
        return ours.Count;
    }

    /// <summary>Deletes the key container and looks that it is gone. True when no such key is left.</summary>
    private static bool DeleteKey(CngKey? key, string container)
    {
        try { key?.Delete(); }
        catch { /* looked at below */ }
        try
        {
            if (!CngKey.Exists(container, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey)) return true;
            // The handle was unusable: open the container by name and delete that.
            CngKey.Open(container, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey).Delete();
            return !CngKey.Exists(container, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey);
        }
        catch
        {
            return false;
        }
    }

    private static void Log(LogLevel level, string message) => ServiceSettings.Log(level, "overlay-sign", message);

    // ===== Authenticode signature (mssign32.dll), SHA-256, no time stamp =====

    private static void SignFile(string path, SafeFileHandle handle, X509Certificate2 certificate)
    {
        IntPtr file = Marshal.StringToCoTaskMemUni(path);
        IntPtr index = Marshal.AllocCoTaskMem(sizeof(uint));
        IntPtr fileInfo = Marshal.AllocCoTaskMem(Marshal.SizeOf<SIGNER_FILE_INFO>());
        IntPtr storeInfo = Marshal.AllocCoTaskMem(Marshal.SizeOf<SIGNER_CERT_STORE_INFO>());
        IntPtr context = IntPtr.Zero;
        try
        {
            Marshal.WriteInt32(index, 0);
            Marshal.StructureToPtr(new SIGNER_FILE_INFO
            {
                cbSize = (uint)Marshal.SizeOf<SIGNER_FILE_INFO>(),
                pwszFileName = file,
                // Signed through this handle: Windows does not open the path again.
                hFile = handle.DangerousGetHandle(),
            }, fileInfo, false);
            Marshal.StructureToPtr(new SIGNER_CERT_STORE_INFO
            {
                cbSize = (uint)Marshal.SizeOf<SIGNER_CERT_STORE_INFO>(),
                pSigningCert = certificate.Handle,
                dwCertPolicy = SIGNER_CERT_POLICY_CHAIN,
            }, storeInfo, false);
            var subject = new SIGNER_SUBJECT_INFO
            {
                cbSize = (uint)Marshal.SizeOf<SIGNER_SUBJECT_INFO>(),
                pdwIndex = index,
                dwSubjectChoice = SIGNER_SUBJECT_FILE,
                pSignerFileInfo = fileInfo,
            };
            var signer = new SIGNER_CERT { cbSize = (uint)Marshal.SizeOf<SIGNER_CERT>(), dwCertChoice = SIGNER_CERT_STORE, pCertStoreInfo = storeInfo };
            var signature = new SIGNER_SIGNATURE_INFO { cbSize = (uint)Marshal.SizeOf<SIGNER_SIGNATURE_INFO>(), algidHash = CALG_SHA_256, dwAttrChoice = SIGNER_NO_ATTR };
            int hr = SignerSignEx2(0, ref subject, ref signer, ref signature, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out context, IntPtr.Zero, IntPtr.Zero);
            if (hr != 0) throw new InvalidOperationException($"the file could not be signed (0x{hr:X8})");
        }
        finally
        {
            if (context != IntPtr.Zero) SignerFreeSignerContext(context);
            Marshal.FreeCoTaskMem(storeInfo);
            Marshal.FreeCoTaskMem(fileInfo);
            Marshal.FreeCoTaskMem(index);
            Marshal.FreeCoTaskMem(file);
            GC.KeepAlive(certificate);
            GC.KeepAlive(handle);
        }
    }

    private const uint SIGNER_SUBJECT_FILE = 1, SIGNER_CERT_STORE = 2, SIGNER_CERT_POLICY_CHAIN = 2, SIGNER_NO_ATTR = 0;
    private const uint CALG_SHA_256 = 0x0000800C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIGNER_FILE_INFO
    {
        public uint cbSize;
        public IntPtr pwszFileName, hFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIGNER_SUBJECT_INFO
    {
        public uint cbSize;
        public IntPtr pdwIndex;
        public uint dwSubjectChoice;
        public IntPtr pSignerFileInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIGNER_CERT_STORE_INFO
    {
        public uint cbSize;
        public IntPtr pSigningCert;
        public uint dwCertPolicy;
        public IntPtr hCertStore;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIGNER_CERT
    {
        public uint cbSize, dwCertChoice;
        public IntPtr pCertStoreInfo, hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIGNER_SIGNATURE_INFO
    {
        public uint cbSize, algidHash, dwAttrChoice;
        public IntPtr pAttrAuthcode, psAuthenticated, psUnauthenticated;
    }

    [DllImport("mssign32.dll", ExactSpelling = true)]
    private static extern int SignerSignEx2(uint flags, ref SIGNER_SUBJECT_INFO subject, ref SIGNER_CERT signer, ref SIGNER_SIGNATURE_INFO signature,
        IntPtr provider, uint timestampFlags, IntPtr timestampAlgorithmOid, IntPtr timestampUrl, IntPtr request, IntPtr sipData,
        out IntPtr signerContext, IntPtr cryptoPolicy, IntPtr reserved);

    [DllImport("mssign32.dll", ExactSpelling = true)]
    private static extern int SignerFreeSignerContext(IntPtr signerContext);
}
