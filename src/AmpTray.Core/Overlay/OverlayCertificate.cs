using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AmpTray.Overlay;

/// <summary>
/// The certificate the installer makes on the user's PC to sign AmpTray's overlay program, so that Windows lets it show
/// above games (uiAccess needs a signature Windows trusts on this PC). It is made new on every install, signs that one
/// file, and its private key is deleted right after: only the public certificate stays, in the PC's trusted roots.
/// It cannot issue other certificates and is good for signing code only.
/// </summary>
public static class OverlayCertificate
{
    public const string CommonName = "AmpTray overlay (this PC only)";
    public const string Subject = "CN=" + CommonName;
    public const string CodeSigningOid = "1.3.6.1.5.5.7.3.3";
    private const string CommonNameOid = "2.5.4.3";
    public const int KeyBits = 3072;
    /// <summary>No time stamp is put on the signature, so it is good only while the certificate is.</summary>
    public const int ValidYears = 50;

    /// <summary>The self-signed certificate for <paramref name="key"/>, with the key attached as the platform does it.</summary>
    public static X509Certificate2 Create(RSA key, DateTimeOffset now)
    {
        var request = new CertificateRequest(new X500DistinguishedName(Subject), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(CodeSigningOid) }, critical: false));
        return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(ValidYears));
    }

    /// <summary>
    /// Windows' answer to "is this signature good" that can be a root certificate added a moment ago and not seen yet:
    /// 0x800B0109 (the root is not trusted) and 0x800B010A (no chain to a trusted root). Only these are asked again.
    /// </summary>
    public static bool RootNotSeenYet(int verifyResult) => verifyResult is unchecked((int)0x800B0109) or unchecked((int)0x800B010A);

    /// <summary>The certificate without its private key: what goes into the trusted roots.</summary>
    public static X509Certificate2 PublicOnly(X509Certificate2 certificate) => X509CertificateLoader.LoadCertificate(certificate.RawData);

    /// <summary>
    /// One of ours: issued to and by exactly <see cref="Subject"/>, and for code signing only. Used to find what an
    /// earlier install left, so it must never match anyone else's certificate.
    /// </summary>
    public static bool IsOurs(X509Certificate2 certificate)
    {
        try
        {
            if (!IsOurName(certificate.SubjectName) || !IsOurName(certificate.IssuerName)) return false;
            var usages = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToList();
            return usages.Count == 1 && usages[0].EnhancedKeyUsages.Count == 1 && usages[0].EnhancedKeyUsages[0].Value == CodeSigningOid;
        }
        catch
        {
            return false; // a certificate that cannot be read is not ours
        }
    }

    private static bool IsOurName(X500DistinguishedName name)
    {
        var parts = name.EnumerateRelativeDistinguishedNames().ToList();
        return parts.Count == 1 && !parts[0].HasMultipleElements
            && parts[0].GetSingleElementType().Value == CommonNameOid && parts[0].GetSingleElementValue() == CommonName;
    }
}
