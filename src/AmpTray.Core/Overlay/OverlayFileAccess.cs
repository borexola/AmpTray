using System;
using System.Collections.Generic;

namespace AmpTray.Overlay;

/// <summary>One entry of a file's or folder's access list, as far as <see cref="OverlayFileAccess"/> needs it.</summary>
/// <param name="Sid">Who it is for, as S-1-…</param>
/// <param name="Allow">True for an entry that allows; one that denies can only take rights away.</param>
/// <param name="Mask">The rights (Windows access mask).</param>
/// <param name="InheritOnly">The entry does nothing here; it is only handed down to what is created inside.</param>
public readonly record struct OverlayAccessEntry(string Sid, bool Allow, uint Mask, bool InheritOnly = false);

/// <summary>
/// Whether the overlay program may be signed where it is. Windows trusts the signed program with more than the user
/// who starts it has, so it must sit where ordinary users cannot change it: the installer's folder under Program
/// Files, with the access list Windows gives that. Signing is refused anywhere else, for example in a folder someone
/// opened up for all users.
/// </summary>
public static class OverlayFileAccess
{
    public const string System = "S-1-5-18";
    public const string Administrators = "S-1-5-32-544";
    public const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    public const string CreatorOwner = "S-1-3-0";

    // Rights that let their holder change the file or folder, or who may: write (add a file), append (add a folder),
    // write extended attributes, delete what is inside, write attributes, delete, change permissions, take ownership,
    // and the generic forms that include them.
    private const uint WriteData = 0x2, AppendData = 0x4, WriteEa = 0x10, DeleteChild = 0x40, WriteAttributes = 0x100;
    private const uint Delete = 0x10000, WriteDac = 0x40000, WriteOwner = 0x80000;
    private const uint GenericAll = 0x10000000, GenericWrite = 0x40000000, MaximumAllowed = 0x02000000;
    public const uint ChangeRights = WriteData | AppendData | WriteEa | DeleteChild | WriteAttributes | Delete | WriteDac | WriteOwner
        | GenericAll | GenericWrite | MaximumAllowed;

    private static bool Trusted(string sid) =>
        string.Equals(sid, System, StringComparison.OrdinalIgnoreCase)
        || string.Equals(sid, Administrators, StringComparison.OrdinalIgnoreCase)
        || string.Equals(sid, TrustedInstaller, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Null when only Windows itself (SYSTEM, TrustedInstaller) and administrators own the file or folder and may
    /// change it; otherwise why not, with the account's SID. <paramref name="entries"/> null means there is no access
    /// list at all, which lets everyone do everything.
    /// </summary>
    public static string? Problem(string ownerSid, IReadOnlyList<OverlayAccessEntry>? entries)
    {
        // The owner may always change the permissions, whatever the list says.
        if (!Trusted(ownerSid)) return $"its owner is {ownerSid}";
        if (entries == null) return "it has no access list";
        foreach (var entry in entries)
        {
            if (!entry.Allow || (entry.Mask & ChangeRights) == 0 || Trusted(entry.Sid)) continue;
            // CREATOR OWNER, handed down only: it gives nothing here. It becomes an entry for whoever creates a file
            // inside, and creating one takes a write right in this folder, which this very rule leaves to the
            // trusted accounts. Such a new file is then looked at on its own.
            if (entry.InheritOnly && string.Equals(entry.Sid, CreatorOwner, StringComparison.OrdinalIgnoreCase)) continue;
            return $"{entry.Sid} may change it (rights 0x{entry.Mask:X})";
        }
        return null;
    }
}
