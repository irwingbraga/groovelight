using Groovelight.Core;
using Groovelight.Core.Library;

namespace Groovelight.Tests;

/// <summary>
/// Automatic backups to a NAS (the Mac's BackupDestinationTests and LibraryMirrorTests): when they are due, the
/// <c>Data</c> folder and its shared covers, and the music mirror (copies, renames, files set aside, offline folders and
/// big drops left alone, runs cut short resumed, damaged copies repaired, putting files back).
/// </summary>
public class NasBackupTests
{
    private static DateTime Date(int day, int hour, int minute = 0) => new(2026, 11, day, hour, minute, 0, DateTimeKind.Local);

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // MARK: Schedule

    [Fact]
    public void NightlyBackupsRunInTheWindowEachNight()
    {
        var schedule = new BackupSchedule(Day, BackupSchedule.Window.Night);
        // Last night at 03:10: not again during the day, then in tonight's window, even a little earlier than 03:10.
        var last = Date(10, 3, 10);
        Assert.False(schedule.IsDue(last, Date(10, 14)));
        Assert.False(schedule.IsDue(last, Date(10, 23, 30)));
        Assert.True(schedule.IsDue(last, Date(11, 2, 5)));
        // Not twice in the same window.
        Assert.False(schedule.IsDue(Date(11, 2, 5), Date(11, 4)));
    }

    [Fact]
    public void AMissedWindowIsMadeUpForHalfADayLate()
    {
        var schedule = new BackupSchedule(Day, BackupSchedule.Window.Night);
        var last = Date(10, 3);
        Assert.False(schedule.IsDue(last, Date(11, 9)));
        Assert.True(schedule.IsDue(last, Date(11, 15, 1)));
    }

    [Fact]
    public void WeeklyAndAnyTimeSchedules()
    {
        var weekly = new BackupSchedule(7 * Day, BackupSchedule.Window.Night);
        Assert.False(weekly.IsDue(Date(10, 3), Date(11, 3)));
        Assert.True(weekly.IsDue(Date(3, 3), Date(10, 2, 30)));
        var anyTime = new BackupSchedule(Day, BackupSchedule.Window.AnyTime);
        Assert.False(anyTime.IsDue(Date(10, 12), Date(11, 11)));
        Assert.True(anyTime.IsDue(Date(10, 12), Date(11, 12)));
        Assert.True(weekly.IsDue(null, Date(10, 12)));
    }

    [Fact]
    public void TheNextRun()
    {
        var nightly = new BackupSchedule(Day, BackupSchedule.Window.Night);
        Assert.Equal(Date(11, 2), nightly.NextRun(Date(10, 3, 10)));
        // Made late in the day (a missed night): the next one is still the night after.
        Assert.Equal(Date(12, 2), nightly.NextRun(Date(10, 15)));
        Assert.Equal(Date(11, 15), new BackupSchedule(Day, BackupSchedule.Window.AnyTime).NextRun(Date(10, 15)));
    }

    [Fact]
    public void WindowsAcrossMidnight()
    {
        var schedule = new BackupSchedule(Day, BackupSchedule.Window.Night, 23, 5);
        Assert.True(schedule.IsInWindow(Date(10, 23, 30)));
        Assert.True(schedule.IsInWindow(Date(11, 4)));
        Assert.False(schedule.IsInWindow(Date(11, 5)));
        Assert.False(schedule.IsInWindow(Date(11, 12)));
    }

    // MARK: Destination

    private static void WritePackage(string path)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "Library.sqlite"), "db");
    }

    [Fact]
    public void BackupsGoInTheDataFolderAndOlderOnesMoveThere()
    {
        using var scratch = new ScratchFolder();
        var old = scratch.Combine(BackupDestination.FileName(Date(1, 3)));
        WritePackage(old);
        File.WriteAllText(scratch.Combine("notes.txt"), "mine");

        var destination = new BackupDestination(scratch.Path);
        var made = destination.BackUp(Date(2, 3), 5, WritePackage);
        Assert.Equal("Data", Path.GetFileName(Path.GetDirectoryName(made)));
        Assert.Equal([BackupDestination.FileName(Date(1, 3)), BackupDestination.FileName(Date(2, 3))],
                     BackupDestination.Backups(destination.DataFolder).Select(Path.GetFileName));
        Assert.False(Directory.Exists(old));
        Assert.True(File.Exists(scratch.Combine("notes.txt")));
        Assert.Equal(BackupDestination.FileName(Date(2, 3)), Path.GetFileName(destination.NewestBackup));
    }

    [Fact]
    public void ABackupCutShortLeavesNothing()
    {
        using var scratch = new ScratchFolder();
        var destination = new BackupDestination(scratch.Path);
        Assert.Throws<IOException>(() => destination.BackUp(Date(2, 3), 5, path =>
        {
            WritePackage(path);
            throw new IOException("gone");
        }));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination.DataFolder));

        // One left by a crash is removed next time.
        var leftover = Path.Combine(destination.DataFolder, $".{BackupDestination.FileName(Date(3, 3))}.partial");
        WritePackage(leftover);
        destination.Prepare();
        Assert.False(Directory.Exists(leftover));
    }

    [Fact]
    public void KeepsTheNewest()
    {
        using var scratch = new ScratchFolder();
        var destination = new BackupDestination(scratch.Path);
        for (var night = 1; night <= 4; night++) destination.BackUp(Date(night, 3), 2, WritePackage);
        Assert.Equal([BackupDestination.FileName(Date(3, 3)), BackupDestination.FileName(Date(4, 3))],
                     BackupDestination.Backups(destination.DataFolder).Select(Path.GetFileName));
        Assert.True(destination.IsWritable);
        Assert.True(destination.AvailableCapacity > 0);
    }

    [Fact]
    public void BackupsOnANasShareTheirCovers()
    {
        using var scratch = new ScratchFolder();
        var artworkDirectory = scratch.Combine("Artwork");
        var artwork = new ArtworkCache(artworkDirectory);
        var cover = artwork.Store(AudioFixtures.PngData())!;
        using var database = LibraryDatabase.Open(scratch.Combine("Library.sqlite"));
        var preferences = PropertyList.Write(new Dictionary<string, object?>());
        var destination = new BackupDestination(scratch.Combine("NAS"));
        (string Path, int Steps) BackUp(DateTime date)
        {
            var steps = 0;
            var path = destination.BackUp(date, 2, partial =>
                LibraryBackup.Write(database, artworkDirectory, preferences, "1.0", partial, destination.SharedArtwork, (_, total) => steps = total));
            return (path, steps);
        }

        // The first copies the originals only, beside the backup; the next one copies no cover again.
        var first = BackUp(Date(1, 3));
        Assert.Equal([$"{cover}.img"], Directory.GetFiles(destination.SharedArtwork).Select(Path.GetFileName));
        Assert.Equal(4, first.Steps);
        Assert.False(Directory.Exists(Path.Combine(first.Path, "Artwork")));
        Assert.Equal([$"{cover}.img"], LibraryBackup.ReadManifest(first.Path).ArtworkFiles);
        var second = BackUp(Date(2, 3));
        Assert.Equal(3, second.Steps);

        // Restored with the thumbnails made again.
        var restored = scratch.Combine("Restored");
        using (var newLibrary = LibraryDatabase.Open(scratch.Combine("New.sqlite"))) LibraryBackup.Restore(second.Path, newLibrary, restored);
        var cache = new ArtworkCache(restored);
        Assert.True(cache.Has(cover) && File.Exists(cache.PathFor(cover, ArtworkCache.Size.Large)));

        // A cover gone from the library is removed once no backup kept uses it.
        File.Delete(artwork.PathFor(cover, null));
        BackUp(Date(3, 3));
        Assert.True(File.Exists(Path.Combine(destination.SharedArtwork, $"{cover}.img")));
        BackUp(Date(4, 3));
        Assert.False(File.Exists(Path.Combine(destination.SharedArtwork, $"{cover}.img")));
        Assert.Equal(2, BackupDestination.Backups(destination.DataFolder).Count);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    // MARK: Mirror

    private sealed class Setup : IDisposable
    {
        private readonly ScratchFolder scratch = new();
        public string Library => scratch.Combine("Library", "FLAC");
        public string Nas => scratch.Combine("NAS", "Groovelight");
        public string State => scratch.Combine("State", "Mirror.json");
        public string Music => Path.Combine(Nas, "Music");
        public string Mirror => Path.Combine(Music, "FLAC");
        public string Base => scratch.Path;

        public Setup(int files = 3)
        {
            Directory.CreateDirectory(Library);
            Directory.CreateDirectory(Nas);
            for (var index = 0; index < files; index++) Write($"Artist/Album/{index + 1:00} Song.flac", $"song {index}");
        }

        public void Write(string path, string text, DateTime? date = null)
        {
            var file = Path.Combine(Library, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
            File.SetLastWriteTimeUtc(file, date ?? DateTime.UnixEpoch.AddSeconds(1_700_000_000));
        }

        public string LibraryFile(string path) => Path.Combine(Library, path);

        public string MirrorFile(string path) => Path.Combine(Mirror, path);

        public Task<LibraryMirror.Report> RunAsync(Dictionary<string, string?>? sources = null, LibraryMirror.Options? options = null, DateTime? now = null) =>
            LibraryMirror.RunAsync(sources ?? new Dictionary<string, string?> { [Library] = Library }, Nas, State,
                                   options ?? new LibraryMirror.Options { SampleInterval = TimeSpan.FromDays(10_000) }, now,
                                   token: TestContext.Current.CancellationToken);

        public void Dispose() => scratch.Dispose();
    }

    private static string? Text(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    [Fact]
    public async Task CopiesTheLibraryThenOnlyWhatChanged()
    {
        using var setup = new Setup();
        var first = await setup.RunAsync();
        Assert.True(first is { Copied: 3, Finished: true, Errors.Count: 0 });
        var copy = setup.MirrorFile("Artist/Album/01 Song.flac");
        Assert.Equal("song 0", Text(copy));
        // The library file's date is kept.
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_700_000_000), File.GetLastWriteTimeUtc(copy));
        // The manifest on this computer and on the NAS, in the Mac's format.
        Assert.True(File.Exists(setup.State));
        var remote = Path.Combine(setup.Music, ".groovelight-mirror.json");
        Assert.True(File.Exists(remote));
        Assert.Contains("\"FLAC/Artist/Album/01 Song.flac\"", File.ReadAllText(remote));
        Assert.True(LibraryMirror.Manifest.Load(setup.State)?.Files.Values.All(entry => entry.Sha256 is not null && entry.Verified is not null));

        var again = await setup.RunAsync();
        Assert.True(again is { Copied: 0, Moved: 0, Removed: 0, TotalFiles: 3 });
    }

    [Fact]
    public async Task ATagEditCopiesOneFileAndARenameMovesOne()
    {
        using var setup = new Setup();
        await setup.RunAsync();
        setup.Write("Artist/Album/01 Song.flac", "song 0 with new tags", DateTime.UnixEpoch.AddSeconds(1_700_100_000));
        Directory.CreateDirectory(setup.LibraryFile("Artist/Album (2001)"));
        File.Move(setup.LibraryFile("Artist/Album/02 Song.flac"), setup.LibraryFile("Artist/Album (2001)/02 Renamed.flac"));
        var report = await setup.RunAsync();
        Assert.Equal((1, 1, 0), (report.Copied, report.Moved, report.Removed));
        Assert.Equal("song 0 with new tags", Text(setup.MirrorFile("Artist/Album/01 Song.flac")));
        Assert.Equal("song 1", Text(setup.MirrorFile("Artist/Album (2001)/02 Renamed.flac")));
        Assert.False(File.Exists(setup.MirrorFile("Artist/Album/02 Song.flac")));
    }

    [Fact]
    public async Task RemovedFilesAreSetAsideThenPurged()
    {
        using var setup = new Setup();
        var start = DateTime.UnixEpoch.AddSeconds(1_790_000_000);
        await setup.RunAsync(now: start);
        File.Delete(setup.LibraryFile("Artist/Album/03 Song.flac"));
        var report = await setup.RunAsync(now: start);
        Assert.Equal(1, report.Removed);
        var removed = LibraryMirror.RemovedFiles(setup.Nas);
        Assert.Equal(["FLAC/Artist/Album/03 Song.flac"], removed.Select(file => file.Key));
        Assert.Equal("song 2", Text(removed[0].Path));

        // Put back.
        var back = await LibraryMirror.CopyBackAsync([(removed[0].Path, setup.LibraryFile("Artist/Album/03 Song.flac"))], token: TestContext.Current.CancellationToken);
        Assert.Equal(1, back.Copied);
        Assert.Equal("song 2", Text(setup.LibraryFile("Artist/Album/03 Song.flac")));

        // 31 days later, gone for good.
        var later = await setup.RunAsync(options: new LibraryMirror.Options { KeepRemovedDays = 30, SampleInterval = TimeSpan.FromDays(10_000) }, now: start.AddDays(31));
        Assert.Equal(1, later.Purged);
        Assert.Empty(LibraryMirror.RemovedFiles(setup.Nas));
    }

    [Fact]
    public async Task AnOfflineFolderIsLeftAlone()
    {
        using var setup = new Setup();
        await setup.RunAsync();
        var report = await setup.RunAsync(new Dictionary<string, string?> { [setup.Library] = null });
        Assert.Equal("offline", report.Skipped[setup.Library]);
        Assert.Equal(0, report.Removed);
        Assert.Equal(3, LibraryMirror.Manifest.Load(setup.State)?.Files.Count);
        Assert.Empty(LibraryMirror.RemovedFiles(setup.Nas));
    }

    [Fact]
    public async Task AFolderThatLostMostFilesAsksFirst()
    {
        using var setup = new Setup(30);
        await setup.RunAsync();
        for (var index = 0; index < 20; index++) File.Delete(setup.LibraryFile($"Artist/Album/{index + 1:00} Song.flac"));
        var report = await setup.RunAsync();
        Assert.Equal([new LibraryMirror.Drop(setup.Library, 30, 10)], report.NeedsConfirmation);
        Assert.Equal(0, report.Removed);
        var confirmed = await setup.RunAsync(options: new LibraryMirror.Options { Confirmed = new HashSet<string> { setup.Library }, SampleInterval = TimeSpan.FromDays(10_000) });
        Assert.Equal(20, confirmed.Removed);
        Assert.Empty(confirmed.NeedsConfirmation);
    }

    [Fact]
    public async Task ARunCutShortResumesWithoutCopyingAgain()
    {
        using var setup = new Setup();
        await setup.RunAsync();
        // A new computer: no manifest here, the NAS's is used.
        File.Delete(setup.State);
        Assert.Equal(0, (await setup.RunAsync()).Copied);
        // Both lost: files already there with the same size and date are kept.
        File.Delete(setup.State);
        File.Delete(Path.Combine(setup.Music, ".groovelight-mirror.json"));
        var report = await setup.RunAsync();
        Assert.Equal((0, 3), (report.Copied, report.TotalFiles));
    }

    [Fact]
    public async Task ADamagedCopyIsFoundAndCopiedAgain()
    {
        using var setup = new Setup();
        var start = DateTime.UtcNow;
        await setup.RunAsync(now: start);
        var copy = setup.MirrorFile("Artist/Album/02 Song.flac");
        File.WriteAllText(copy, "song X");
        var report = await setup.RunAsync(options: new LibraryMirror.Options { SampleInterval = TimeSpan.FromSeconds(60), SampleFraction = 1 }, now: start.AddSeconds(120));
        Assert.Equal((1, 3), (report.Repaired, report.Verified));
        Assert.Equal("song 1", Text(copy));
    }

    [Fact]
    public void FoldersWithTheSameNameGetTheirOwnFolder()
    {
        var manifest = new LibraryMirror.Manifest();
        Assert.Equal("Music", manifest.NameFor(@"D:\Music"));
        Assert.Equal("Music 2", manifest.NameFor(@"E:\Music"));
        Assert.Equal("Music", manifest.NameFor(@"D:\Music"));
        // A whole drive is named Music too.
        Assert.Equal("Music 3", manifest.NameFor(@"F:\"));
    }

    [Fact]
    public async Task ALibraryRestoredElsewhereIsRecognizedInTheBackupFolder()
    {
        using var setup = new Setup();
        Assert.Null(LibraryMirror.Existing(setup.Nas));
        await setup.RunAsync(now: new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc));
        // Another computer (no manifest of its own), the library restored to another drive: the mirror is recognized...
        File.Delete(setup.State);
        var existing = LibraryMirror.Existing(setup.Nas);
        Assert.True(existing is { TotalFiles: 3, FromBackupFolder: true });
        Assert.Equal(new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc), existing!.Date);
        // ...and its folder keeps its copies instead of copying them again beside them.
        var moved = Path.Combine(setup.Base, "External", "FLAC");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(setup.Library, moved);
        var report = await setup.RunAsync(new Dictionary<string, string?> { [moved] = moved });
        Assert.True(report is { Copied: 0, Moved: 0, Removed: 0, TotalFiles: 3 });
        Assert.Equal("FLAC", LibraryMirror.Manifest.Load(setup.State)!.Roots[moved]);
    }

    [Fact]
    public void OnlyAnUnusedMirroredFolderOfTheSameNameIsAdopted()
    {
        var manifest = new LibraryMirror.Manifest { Roots = { [@"D:\Music"] = "Music", [@"D:\Audiobooks"] = "Audiobooks" } };
        manifest.AdoptMovedRoots([@"E:\Music", @"D:\Audiobooks", @"E:\Podcasts"]);
        Assert.Equal("Music", manifest.Roots[@"E:\Music"]);
        Assert.False(manifest.Roots.ContainsKey(@"D:\Music"));
        Assert.False(manifest.Roots.ContainsKey(@"E:\Podcasts"));
        // Still in the library: kept for its own folder.
        var both = new LibraryMirror.Manifest { Roots = { [@"D:\Music"] = "Music" } };
        both.AdoptMovedRoots([@"D:\Music", @"E:\Music"]);
        Assert.Equal("Music", both.Roots[@"D:\Music"]);
        Assert.False(both.Roots.ContainsKey(@"E:\Music"));
    }

    [Fact]
    public void TheNewestDataBackupsDate()
    {
        using var scratch = new ScratchFolder();
        var destination = new BackupDestination(scratch.Path);
        Assert.Null(destination.NewestBackupDate);
        Directory.CreateDirectory(Path.Combine(destination.DataFolder, BackupDestination.FileName(new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Local))));
        Directory.CreateDirectory(Path.Combine(destination.DataFolder, BackupDestination.FileName(new DateTime(2026, 12, 8, 3, 5, 0, DateTimeKind.Local))));
        Assert.Equal(new DateTime(2026, 12, 8, 3, 5, 0, DateTimeKind.Local).ToUniversalTime(), destination.NewestBackupDate);
    }

    [Fact]
    public async Task CopyBackAWholeFolder()
    {
        using var setup = new Setup();
        await setup.RunAsync();
        var manifest = LibraryMirror.Manifest.Load(setup.State)!;
        var target = Path.Combine(setup.Base, "New Drive", "FLAC");
        var files = LibraryMirror.FilesOf("FLAC", setup.Nas, manifest, target);
        Assert.Equal(3, files.Count);
        var result = await LibraryMirror.CopyBackAsync(files, token: TestContext.Current.CancellationToken);
        Assert.True(result is { Copied: 3, Errors.Count: 0 });
        Assert.Equal("song 2", Text(Path.Combine(target, "Artist", "Album", "03 Song.flac")));
    }
}
