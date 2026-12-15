using System.Globalization;

namespace Groovelight.Core.Library;

/// <summary>
/// When an automatic backup is due (the Mac's BackupSchedule). At night, a daily backup runs once in the window (02:00 to
/// 06:00 by default), a little earlier each day being fine so it does not drift out of it; a window missed because the
/// computer was off or asleep is made up for once the backup is half a day late. Any time: once the interval has passed.
/// Times are local.
/// </summary>
public sealed record BackupSchedule(TimeSpan Interval, BackupSchedule.Window When, int NightStart = 2, int NightEnd = 6)
{
    public enum Window { Night, AnyTime }

    /// <summary>How early a backup in the night window may run (so a daily one stays in the window).</summary>
    public static readonly TimeSpan EarlyBy = TimeSpan.FromHours(6);
    /// <summary>How late a backup waits for the window before running anyway.</summary>
    public static readonly TimeSpan CatchUpAfter = TimeSpan.FromHours(12);

    public static string RawValue(Window window) => window == Window.Night ? "night" : "anyTime";

    public static Window ParseWindow(string? value) => value == "anyTime" ? Window.AnyTime : Window.Night;

    public bool IsDue(DateTime? lastBackup, DateTime now)
    {
        if (lastBackup is not { } last) return true;
        var since = now - last;
        return When switch
        {
            Window.AnyTime => since >= Interval,
            _ => (IsInWindow(now) && since >= Interval - EarlyBy) || since >= Interval + CatchUpAfter,
        };
    }

    /// <summary>When the next backup after <paramref name="lastBackup"/> runs, if the computer is on then (same kind as given).</summary>
    public DateTime NextRun(DateTime lastBackup)
    {
        if (When == Window.AnyTime) return lastBackup + Interval;
        var earliest = lastBackup + Interval - EarlyBy;
        if (IsInWindow(earliest)) return earliest;
        var start = earliest.Date.AddHours(NightStart);
        if (start < earliest) start = start.AddDays(1);
        return start;
    }

    public bool IsInWindow(DateTime date)
    {
        var hour = date.Hour;
        return NightStart <= NightEnd ? hour >= NightStart && hour < NightEnd : hour >= NightStart || hour < NightEnd;
    }
}

/// <summary>
/// A folder chosen for automatic backups (a NAS share, another disk; the Mac's BackupDestination). Data backups go in its
/// <c>Data</c> folder; the music mirror goes beside it in <c>Music</c>. Backups are written under a hidden temporary name
/// and renamed when whole, so a backup cut short (the share gone, the computer asleep) never counts as one.
/// </summary>
public sealed class BackupDestination(string path)
{
    public const string DataFolderName = "Data";
    internal const string Prefix = "Groovelight Backup ";
    internal const string PartialSuffix = ".partial";

    public string Path { get; } = path;

    public string DataFolder => System.IO.Path.Combine(Path, DataFolderName);
    /// <summary>The covers shared by the backups in <c>Data</c> (each backup lists the ones it uses).</summary>
    public string SharedArtwork => LibraryBackup.SharedArtwork(DataFolder);

    /// <summary>
    /// Creates the <c>Data</c> folder, moves backups made before it existed (at the top of the folder) into it, and removes
    /// backups left half-written.
    /// </summary>
    public void Prepare()
    {
        Directory.CreateDirectory(DataFolder);
        foreach (var old in Backups(Path))
        {
            var target = System.IO.Path.Combine(DataFolder, System.IO.Path.GetFileName(old));
            if (Directory.Exists(target)) continue;
            try { Directory.Move(old, target); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        foreach (var item in Directory.EnumerateFileSystemEntries(DataFolder))
        {
            var name = System.IO.Path.GetFileName(item);
            if (name.StartsWith('.') && name.EndsWith(PartialSuffix, StringComparison.Ordinal)) Delete(item);
        }
    }

    /// <summary>Writes a backup with <paramref name="write"/> (given where to write it) into <c>Data</c>, then keeps the newest <paramref name="keep"/>.</summary>
    public string BackUp(DateTime date, int keep, Action<string> write)
    {
        Prepare();
        var name = FileName(date);
        var partial = System.IO.Path.Combine(DataFolder, $".{name}{PartialSuffix}");
        var final = System.IO.Path.Combine(DataFolder, name);
        try
        {
            write(partial);
            Delete(final);
            Directory.Move(partial, final);
        }
        catch
        {
            Delete(partial);
            throw;
        }
        Prune(DataFolder, keep);
        if (Directory.Exists(SharedArtwork)) LibraryBackup.PruneSharedArtwork(SharedArtwork, Backups(DataFolder));
        return final;
    }

    /// <summary>The space left where the backups go (null when the drive does not say).</summary>
    public long? AvailableCapacity => AvailableSpace(Path);

    /// <summary>Free space on the drive or share holding <paramref name="folder"/> (UNC paths too).</summary>
    public static long? AvailableSpace(string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows() && Native.GetDiskFreeSpaceEx(folder.EndsWith('\\') ? folder : folder + "\\", out var available, out _, out _))
                return (long)available;
            if (System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(folder)) is { Length: > 0 } root) return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Whether the folder is there and can be written to (a share that is not connected, or read only, is not).</summary>
    public bool IsWritable
    {
        get
        {
            if (!Directory.Exists(Path)) return false;
            var probe = System.IO.Path.Combine(Path, $".groovelight-write-{Guid.NewGuid():N}");
            try
            {
                File.WriteAllBytes(probe, []);
                File.Delete(probe);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>The newest backup in <c>Data</c>, or at the top of the folder for one not prepared yet.</summary>
    public string? NewestBackup =>
        Backups(DataFolder).Concat(Backups(Path)).MaxBy(path => System.IO.Path.GetFileName(path), StringComparer.Ordinal);

    /// <summary>When the newest backup in the folder was made (UTC; null when there is none).</summary>
    public DateTime? NewestBackupDate
    {
        get
        {
            if (NewestBackup is not { } newest) return null;
            try { return LibraryBackup.ReadManifest(newest).CreatedAt.ToUniversalTime(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or LibraryBackup.BackupException) { }
            var stamp = System.IO.Path.GetFileName(newest)[Prefix.Length..^(LibraryBackup.FileExtension.Length + 1)];
            return DateTime.TryParseExact(stamp, "yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date) ? date.ToUniversalTime() : null;
        }
    }

    /// <summary>"Groovelight Backup 2026-11-11 03.00.groovelightbackup" (names sort by date; local time).</summary>
    public static string FileName(DateTime date) =>
        $"{Prefix}{(date.Kind == DateTimeKind.Utc ? date.ToLocalTime() : date).ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture)}.{LibraryBackup.FileExtension}";

    /// <summary>Backups in <paramref name="folder"/>, oldest first.</summary>
    public static List<string> Backups(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        try
        {
            return Directory.EnumerateDirectories(folder, $"{Prefix}*.{LibraryBackup.FileExtension}")
                .Where(path => System.IO.Path.GetFileName(path).StartsWith(Prefix, StringComparison.Ordinal))
                .OrderBy(path => System.IO.Path.GetFileName(path), StringComparer.Ordinal).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Removes all but the newest <paramref name="keep"/> backups in <paramref name="folder"/>.</summary>
    public static void Prune(string folder, int keep)
    {
        var backups = Backups(folder);
        foreach (var old in backups.Take(backups.Count - Math.Max(1, keep))) Delete(old);
    }

    private static void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static class Native
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
    }
}
