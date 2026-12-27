using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using AmpTray.Platform;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// The locks shared with other programs (the official WireView app, other sensor tools). Made by
/// the background service with default security they were closed to every ordinary user's program,
/// and the official app could not get to the device while the service ran.
/// </summary>
public sealed class SharedMutexTests
{
    // Names of the tests' own, in this session only: never the locks an installed AmpTray uses.
    private readonly string _name = @"Local\AmpTrayTest-" + Guid.NewGuid().ToString("N");

    private static MutexRights RightsOf(Mutex mutex, WellKnownSidType who)
    {
        var sid = new SecurityIdentifier(who, null);
        MutexRights rights = 0;
        foreach (MutexAccessRule rule in mutex.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(sid)) rights |= rule.MutexRights;
        return rights;
    }

    [Fact]
    public void The_lock_is_made_open_to_every_signed_in_user()
    {
        using var made = SharedMutex.Create(_name);
        Assert.Equal(MutexRights.FullControl, RightsOf(made, WellKnownSidType.AuthenticatedUserSid));
        Assert.Equal(MutexRights.FullControl, RightsOf(made, WellKnownSidType.LocalSystemSid));
        Assert.Equal(MutexRights.FullControl, RightsOf(made, WellKnownSidType.BuiltinAdministratorsSid));
        // And to nobody else: three entries, all of them "allow".
        var rules = made.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<MutexAccessRule>().ToList();
        Assert.Equal(3, rules.Count);
        Assert.All(rules, rule => Assert.Equal(AccessControlType.Allow, rule.AccessControlType));
    }

    [Fact]
    public void A_lock_that_is_already_there_is_opened_and_keeps_its_own_rules()
    {
        // Somebody else was first, with rules of their own.
        var theirs = new MutexSecurity();
        theirs.SetSecurityDescriptorSddlForm("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;IU)", AccessControlSections.Access);
        using var first = MutexAcl.Create(false, _name, out bool created, theirs);
        Assert.True(created);
        string before = first.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        using var ours = SharedMutex.Create(_name);
        Assert.Equal(before, first.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Equal(0, (int)RightsOf(ours, WellKnownSidType.AuthenticatedUserSid));

        // The same lock: while one holds it the other waits.
        Assert.True(first.WaitOne(0));
        bool taken = true;
        var other = new Thread(() => taken = ours.WaitOne(50));
        other.Start();
        other.Join();
        first.ReleaseMutex();
        Assert.False(taken);
    }

    [Fact]
    public void Two_holders_of_the_device_lock_take_turns()
    {
        using var one = WindowsPlatform.OpenDeviceLock(_name, out string? problem);
        Assert.Null(problem);
        Assert.NotNull(one);
        Assert.True(one!.Wait(0));
        bool whileHeld = true, afterRelease = false;
        using var tried = new ManualResetEventSlim(false);
        using var released = new ManualResetEventSlim(false);
        var other = new Thread(() =>
        {
            using var two = WindowsPlatform.OpenDeviceLock(_name, out _);
            whileHeld = two!.Wait(50);
            tried.Set();
            released.Wait(TimeSpan.FromSeconds(30));
            afterRelease = two.Wait(2000);
            if (afterRelease) two.Release();
        });
        other.Start();
        Assert.True(tried.Wait(TimeSpan.FromSeconds(30)), "the other holder never tried"); // it has tried, and failed, before we let go
        one.Release();
        released.Set();
        other.Join();
        Assert.False(whileHeld);
        Assert.True(afterRelease);
    }

    [Fact]
    public void A_lock_that_may_not_be_opened_is_a_problem_to_report_not_an_exception()
    {
        // A lock under the same name that lets in the local service account and nobody else.
        var closed = new MutexSecurity();
        closed.SetSecurityDescriptorSddlForm("D:(A;;GA;;;LS)", AccessControlSections.Access);
        using var theirs = MutexAcl.Create(false, _name, out bool created, closed);
        Assert.True(created);

        Assert.Null(WindowsPlatform.OpenDeviceLock(_name, out string? problem));
        Assert.False(string.IsNullOrEmpty(problem)); // the caller goes on without the lock and says so
    }

    [Fact]
    public void A_name_taken_by_something_that_is_no_lock_is_a_problem_to_report_too()
    {
        using var theirs = new EventWaitHandle(false, EventResetMode.ManualReset, _name);
        Assert.Null(WindowsPlatform.OpenDeviceLock(_name, out string? problem));
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void A_lock_that_only_lets_us_wait_and_release_is_used()
    {
        // Somebody else's lock that gives signed-in users no more than taking it and letting go.
        var narrow = new MutexSecurity();
        narrow.SetSecurityDescriptorSddlForm("D:(A;;0x100001;;;AU)", AccessControlSections.Access);
        using var theirs = MutexAcl.Create(false, _name, out bool created, narrow);
        Assert.True(created);

        using var ours = WindowsPlatform.OpenDeviceLock(_name, out string? problem);
        Assert.Null(problem);
        Assert.NotNull(ours);
        Assert.True(ours!.Wait(0));
        ours.Release();
    }

    // ---- a program that is let in for being a signed-in user's, and for nothing else

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)] private static extern int OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int CreateWellKnownSid(int type, IntPtr domain, IntPtr sid, ref uint size);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int CreateRestrictedToken(IntPtr token, uint flags, uint disableCount, [In] SidAndAttributes[] disable,
        uint deleteCount, IntPtr delete, uint restrictCount, [In] SidAndAttributes[] restrict, out IntPtr restricted);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int ImpersonateLoggedOnUser(IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int RevertToSelf();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenMutexW(uint access, int inherit, string name);

    private const uint MutexAllAccess = 0x1F0001; // what CreateMutex asks of a lock that exists
    private const int AccessDenied = 5;

    private static IntPtr WellKnown(int type)
    {
        uint size = 68;
        IntPtr sid = Marshal.AllocHGlobal((int)size);
        Assert.NotEqual(0, CreateWellKnownSid(type, IntPtr.Zero, sid, ref size));
        return sid;
    }

    /// <summary>
    /// Asks for the lock with a token cut down to "a signed-in user": the Administrators group
    /// switched to "deny only", the privileges dropped (all but the one every account has, to pass
    /// through folders), and restricted so that Windows grants only what the lock's rules give to
    /// Authenticated Users or Everyone. Whoever runs the tests (an administrator, the system
    /// account), what the account itself or its groups are allowed does not count. It is still this
    /// account in this session: another user in another session is the VM probe's business.
    /// Returns the Windows error, 0 when the lock was opened.
    /// </summary>
    private static int OpenAsNothingButASignedInUser(string name, uint access)
    {
        const uint Duplicate = 0x0002, Query = 0x0008, DisableMaxPrivilege = 0x1;
        const int Everyone = 1, AuthenticatedUsers = 17, BuiltinAdministrators = 26;
        Assert.NotEqual(0, OpenProcessToken(GetCurrentProcess(), Duplicate | Query, out IntPtr token));
        IntPtr administrators = WellKnown(BuiltinAdministrators), users = WellKnown(AuthenticatedUsers), everyone = WellKnown(Everyone);
        IntPtr restricted = IntPtr.Zero;
        try
        {
            var disable = new[] { new SidAndAttributes { Sid = administrators } };
            // Everyone as well: the folder of names the lock is found in opens to Everyone.
            var only = new[] { new SidAndAttributes { Sid = users }, new SidAndAttributes { Sid = everyone } };
            Assert.NotEqual(0, CreateRestrictedToken(token, DisableMaxPrivilege, 1, disable, 0, IntPtr.Zero, (uint)only.Length, only, out restricted));
            int error = -1;
            // On a thread of its own, so that no other test ever runs as this user.
            var asUser = new Thread(() =>
            {
                if (ImpersonateLoggedOnUser(restricted) == 0) { error = -Marshal.GetLastPInvokeError(); return; }
                try
                {
                    IntPtr handle = OpenMutexW(access, 0, name);
                    error = handle == IntPtr.Zero ? Marshal.GetLastPInvokeError() : 0;
                    if (handle != IntPtr.Zero) CloseHandle(handle);
                }
                finally { RevertToSelf(); }
            });
            asUser.Start();
            asUser.Join();
            return error;
        }
        finally
        {
            if (restricted != IntPtr.Zero) CloseHandle(restricted);
            CloseHandle(token);
            Marshal.FreeHGlobal(administrators);
            Marshal.FreeHGlobal(users);
            Marshal.FreeHGlobal(everyone);
        }
    }

    [Fact]
    public void A_signed_in_users_program_gets_the_full_access_it_asks_for()
    {
        using var made = SharedMutex.Create(_name);
        Assert.Equal(0, OpenAsNothingButASignedInUser(_name, MutexAllAccess));
    }

    [Fact]
    public void A_lock_made_the_old_way_refuses_that_same_program()
    {
        // As it was, exactly: the rules a lock got when the background service made it with default
        // security (read from one made by a system service). This is what the official app met.
        var old = new MutexSecurity();
        old.SetSecurityDescriptorSddlForm("D:(A;;0x1f0001;;;SY)(A;;0x120001;;;BA)", AccessControlSections.Access);
        using var asBefore = MutexAcl.Create(false, _name, out bool created, old);
        Assert.True(created);
        Assert.Equal(AccessDenied, OpenAsNothingButASignedInUser(_name, MutexAllAccess));
        Assert.Equal(AccessDenied, OpenAsNothingButASignedInUser(_name, 0x00100000)); // not even to wait for it
    }
}
