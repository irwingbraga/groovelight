using System.Runtime.InteropServices;
using System.Text;

namespace Groovelight.Model;

/// <summary>
/// Connecting to the NAS's shared folder with a user and password kept by Groovelight (in Windows Credential Manager), for
/// backups (the Mac's NASConnection): the share is connected when it is not, with no dialog, so a backup at night does not
/// depend on Explorer having remembered a password. A share already connected (by Explorer, as any user) is used as it is.
/// </summary>
public static class NasConnection
{
    /// <summary>The Credential Manager entries' prefix ("Groovelight NAS: user@host").</summary>
    private const string TargetPrefix = "Groovelight NAS: ";

    public sealed record Login(string Share, string User, string Password);

    public sealed class Failure(string message) : Exception(message)
    {
        public static Failure Refused(string user) => new($"The NAS refused the user {user}. Check the user and password in Settings, Backup.");
        public static Failure NotFound(string share) => new($"The NAS has no shared folder {share}.");
        public static Failure Unreachable(string host) => new($"{host} is not reachable. Is the NAS on and on this network?");
        public static Failure Other(int code) => new($"Could not connect to the NAS (error {code}).");
    }

    // MARK: Shares

    /// <summary>
    /// The share (\\host\share) typed as "nas.local/Backups", "\\nas.local\Backups" or "smb://nas.local/Backups". Null when
    /// it does not name a host and a shared folder.
    /// </summary>
    public static string? ShareFromText(string text)
    {
        var value = text.Trim();
        if (value.StartsWith("smb://", StringComparison.OrdinalIgnoreCase)) value = value[6..];
        value = value.Replace('/', '\\').Trim('\\');
        // A user typed in ("user@nas.local\Backups") is not part of the share.
        if (value.IndexOf('@') is var at and >= 0 && at < value.IndexOf('\\')) value = value[(at + 1)..];
        var parts = value.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0].Length > 0 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }

    /// <summary>The share a folder is on: its UNC start, or the share a mapped drive letter stands for. Null on a local disk.</summary>
    public static string? ShareOf(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal)) return ShareFromText(path);
        if (path.Length >= 2 && path[1] == ':' && OperatingSystem.IsWindows())
        {
            var remote = new StringBuilder(260);
            var length = remote.Capacity;
            if (WNetGetConnection(path[..2], remote, ref length) == 0) return ShareFromText(remote.ToString());
        }
        return null;
    }

    public static string Host(string share) => share.TrimStart('\\').Split('\\')[0];

    // MARK: The saved login

    private static string Target(string user, string share) => $"{TargetPrefix}{user}@{Host(share)}";

    public static string? Password(string user, string share)
    {
        if (!OperatingSystem.IsWindows() || !CredRead(Target(user, share), CredTypeGeneric, 0, out var pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.CredentialBlobSize == 0 ? "" : Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    /// <summary>Saves the password (null removes it).</summary>
    public static void SavePassword(string? password, string user, string share)
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Target(user, share);
        if (password is null)
        {
            CredDelete(target, CredTypeGeneric, 0);
            return;
        }
        var blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var credential = new Credential
            {
                Type = CredTypeGeneric, TargetName = target, UserName = user, CredentialBlob = blob,
                CredentialBlobSize = (uint)(password.Length * 2), Persist = CredPersistLocalMachine,
                Comment = "Groovelight backups to the NAS",
            };
            if (!CredWrite(ref credential, 0)) throw new IOException($"Could not save the password (error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(blob);
        }
    }

    // MARK: Connecting

    /// <summary>
    /// Connects to the share with the login when it is not reachable already (for this session only: nothing is mapped or
    /// remembered by Windows). Throws a <see cref="Failure"/> saying why it could not.
    /// </summary>
    public static void Connect(Login login)
    {
        if (!OperatingSystem.IsWindows() || Directory.Exists(login.Share)) return;
        var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = login.Share };
        var result = WNetAddConnection2(ref resource, login.Password, login.User, 0);
        switch (result)
        {
            // Connected, or already connected (as this user, or as another one: Windows allows one user per server, and that
            // connection is used as it is).
            case 0 or 85 or 1219:
                return;
            case 5 or 86 or 1326 or 1327 or 1330 or 1331 or 1907:
                throw Failure.Refused(login.User);
            case 67:
                throw Failure.NotFound(login.Share);
            case 53 or 1203 or 1222 or 1231 or 1232:
                throw Failure.Unreachable(Host(login.Share));
            default:
                throw Failure.Other(result);
        }
    }

    // MARK: Win32

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const uint ResourceTypeDisk = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public uint Scope;
        public uint Type;
        public uint DisplayType;
        public uint Usage;
        public string? LocalName;
        public string RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("mpr.dll", EntryPoint = "WNetAddConnection2W", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string password, string user, uint flags);

    [DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
}
