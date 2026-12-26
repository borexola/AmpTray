using System.Security.AccessControl;
using System.Threading;

namespace AmpTray.Platform;

/// <summary>
/// The named lock AmpTray shares with other programs that talk to the WireView (the official app
/// and other sensor tools), so that each takes its turn.
/// </summary>
/// <remarks>
/// A lock made with default security belongs to whoever made it first. Made by the background
/// service, which starts at boot as the system account, it could be opened by the system and by
/// administrators only: a program run by an ordinary signed-in user was refused, and the official
/// WireView app, which opens the lock without expecting a refusal, did not get to the device at
/// all. So the lock is made with access for every signed-in user, whichever AmpTray process makes
/// it. A lock that is already there keeps the rules it was made with: it may be another program's,
/// and is never changed. (The MSI PSU lock is left as it was: there a lock that is busy for half a
/// second stops PSU monitoring, so who may take it is not widened.)
/// </remarks>
internal static class SharedMutex
{
    /// <summary>
    /// System, administrators and every authenticated account (signed-in users, and services): everything.
    /// Not just "wait and release": a program that opens the lock with the Win32 CreateMutex asks
    /// for full access to one that exists and is refused outright when it does not get it. With
    /// full access goes the right to change these rules; the lock is cooperative anyway (whoever
    /// may take it may also keep it), holds nothing, and gives no access to the device itself.
    /// </summary>
    internal const string Access = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;AU)";

    /// <summary>
    /// Makes the lock with <see cref="Access"/>, or opens the one that is there. Throws as
    /// <see cref="Mutex"/>'s constructor does when one is there that may not be opened this way
    /// (the caller then tries <see cref="Mutex.OpenExisting(string)"/>).
    /// </summary>
    public static Mutex Create(string name)
    {
        var security = new MutexSecurity();
        security.SetSecurityDescriptorSddlForm(Access, AccessControlSections.Access);
        return MutexAcl.Create(initiallyOwned: false, name, out _, security);
    }
}
