using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Groovelight.Core.Library;

/// <summary>
/// Backups of everything Groovelight keeps outside the music files: the library database (play counts, ratings, loves,
/// playlists and covers, smart rules, metadata fixes, fetched lyrics, credits and backgrounds, library folders), the
/// artwork folder and the app's preferences. The Mac's format: a folder (a package there) with <c>Library.sqlite</c>,
/// <c>Artwork\</c>, <c>Preferences.plist</c> and <c>Manifest.json</c>, so a backup restores on either. Backups on a NAS
/// keep their covers in an <c>Artwork</c> folder beside them instead, shared by all of them (<see cref="Manifest.ArtworkFiles"/>).
/// </summary>
public static class LibraryBackup
{
    public const string FileExtension = "groovelightbackup";
    internal const int FormatVersion = 1;

    public sealed record Manifest
    {
        public int FormatVersion { get; init; }
        public string AppVersion { get; init; } = "";
        public DateTime CreatedAt { get; init; }
        public string? ComputerName { get; init; }
        public int TrackCount { get; init; }
        public int PlaylistCount { get; init; }
        public int LovedCount { get; init; }
        public int PlayCount { get; init; }
        public int ArtworkCount { get; init; }
        /// <summary>Library folders at backup time; they must be located again after restoring on another computer.</summary>
        public List<string> Folders { get; init; } = [];
        /// <summary>
        /// For a backup whose covers are in the folder shared by the backups beside it (on a NAS): the covers it uses. Null
        /// when they are in the backup itself (older readers ignore it).
        /// </summary>
        public List<string>? ArtworkFiles { get; init; }
    }

    public sealed class BackupException(string message) : Exception(message)
    {
        public static BackupException NotABackup() => new("This is not a Groovelight backup.");
        public static BackupException NewerFormat(int version) => new($"This backup was made by a newer version of Groovelight (format {version}).");
    }

    /// <summary>Swift's ISO 8601 dates: whole seconds, "Z" (its decoder rejects fractions).</summary>
    private sealed class SwiftIso8601Converter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTime.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
    }

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new SwiftIso8601Converter() },
    };

    /// <summary>
    /// Writes a backup at <paramref name="path"/> (replacing it). The database copy is a consistent snapshot, taken with
    /// SQLite's backup API while the library stays open. <paramref name="preferences"/> is property list data.
    ///
    /// With <paramref name="sharedArtwork"/> (a folder beside the backups, on a NAS), the covers go there instead of in the
    /// backup: only the originals (thumbnails are made again on restore), and only those not there yet, since their names
    /// are their contents' hash. Each file on a NAS costs a fraction of a second, so this turns minutes into seconds. The
    /// manifest lists the covers the backup uses. <paramref name="progress"/> gets the files written so far and their total.
    /// </summary>
    public static Manifest Write(LibraryDatabase database, string artworkDirectory, byte[] preferences, string appVersion, string path,
                                 string? sharedArtwork = null, Action<int, int>? progress = null, CancellationToken token = default)
    {
        // The database and preferences are made in the temporary folder, then everything is copied into place.
        var staging = Path.Combine(Path.GetTempPath(), $"backup-{Guid.NewGuid()}");
        Directory.CreateDirectory(staging);
        try
        {
            database.BackUp(Path.Combine(staging, "Library.sqlite"));
            SqliteConnection.ClearAllPools();
            File.WriteAllBytes(Path.Combine(staging, "Preferences.plist"), preferences);

            var covers = Directory.Exists(artworkDirectory)
                ? Directory.EnumerateFiles(artworkDirectory).Select(Path.GetFileName).OfType<string>().Where(name => !name.StartsWith('.')).Order(StringComparer.Ordinal).ToList()
                : [];
            // What goes where: the backup's own files, then the covers (in the backup, or the missing ones in the shared
            // folder, through a temporary name), then the manifest last.
            var copies = new List<(string From, string To, string? Through)>
            {
                (Path.Combine(staging, "Library.sqlite"), Path.Combine(path, "Library.sqlite"), null),
                (Path.Combine(staging, "Preferences.plist"), Path.Combine(path, "Preferences.plist"), null),
            };
            List<string>? artworkFiles = null;
            if (sharedArtwork is not null)
            {
                Directory.CreateDirectory(sharedArtwork);
                var there = Directory.EnumerateFiles(sharedArtwork).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                artworkFiles = covers.Where(name => name.EndsWith(ArtworkCache.OriginalSuffix, StringComparison.Ordinal)).ToList();
                foreach (var name in artworkFiles.Where(name => !there.Contains(name)))
                    copies.Add((Path.Combine(artworkDirectory, name), Path.Combine(sharedArtwork, name), Path.Combine(sharedArtwork, $".{name}.partial")));
            }
            else
            {
                foreach (var name in covers) copies.Add((Path.Combine(artworkDirectory, name), Path.Combine(path, "Artwork", name), null));
            }
            var manifest = database.Read(db => new Manifest
            {
                FormatVersion = FormatVersion, AppVersion = appVersion, CreatedAt = DateTime.UtcNow, ComputerName = Environment.MachineName,
                TrackCount = db.Scalar<int>("SELECT COUNT(*) FROM track"), PlaylistCount = db.Scalar<int>("SELECT COUNT(*) FROM playlist"),
                LovedCount = db.Scalar<int>("SELECT COUNT(*) FROM track WHERE isLoved"),
                PlayCount = db.Scalar<int>("SELECT COALESCE(SUM(playCount), 0) FROM track"),
                ArtworkCount = artworkFiles?.Count ?? covers.Count, Folders = db.Roots().Select(root => root.Path).ToList(), ArtworkFiles = artworkFiles,
            });
            File.WriteAllText(Path.Combine(staging, "Manifest.json"), JsonSerializer.Serialize(manifest, ManifestJson));
            copies.Add((Path.Combine(staging, "Manifest.json"), Path.Combine(path, "Manifest.json"), null));

            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            try
            {
                Directory.CreateDirectory(path);
                if (artworkFiles is null) Directory.CreateDirectory(Path.Combine(path, "Artwork"));
                progress?.Invoke(0, copies.Count);
                for (var index = 0; index < copies.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var (from, to, through) = copies[index];
                    if (through is not null)
                    {
                        // The contents only, as the music is copied, renamed when whole.
                        LibraryMirror.CopyHashing(from, through);
                        if (File.Exists(to)) File.Delete(through);
                        else File.Move(through, to);
                    }
                    else
                    {
                        File.Copy(from, to, overwrite: true);
                    }
                    progress?.Invoke(index + 1, copies.Count);
                }
            }
            catch
            {
                try { Directory.Delete(path, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                throw;
            }
            return manifest;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The folder of covers shared by the backups in <paramref name="folder"/> (on a NAS).</summary>
    public static string SharedArtwork(string folder) => Path.Combine(folder, "Artwork");

    /// <summary>
    /// Removes the shared covers that none of <paramref name="backups"/> uses (and copies left half-written). Does nothing
    /// when one of them cannot be read, so a cover is never removed while a backup might still need it.
    /// </summary>
    public static void PruneSharedArtwork(string folder, IEnumerable<string> backups)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var backup in backups)
        {
            try { used.UnionWith(ReadManifest(backup).ArtworkFiles ?? []); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BackupException) { return; }
        }
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if (used.Contains(Path.GetFileName(file))) continue;
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Where a backup's covers are: its own <c>Artwork</c> folder, or the shared one beside it.</summary>
    public static string ArtworkFolder(string path, Manifest manifest) =>
        manifest.ArtworkFiles is null ? Path.Combine(path, "Artwork") : SharedArtwork(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path))!);

    /// <summary>A rename when both are on one volume, else a copy (the temporary folder may be on another drive).</summary>
    private static void MoveDirectory(string from, string to)
    {
        try
        {
            Directory.Move(from, to);
        }
        catch (IOException)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            Directory.Delete(from, recursive: true);
        }
    }

    public static Manifest ReadManifest(string path)
    {
        var manifestPath = Path.Combine(path, "Manifest.json");
        if (!File.Exists(manifestPath) || !File.Exists(Path.Combine(path, "Library.sqlite"))) throw BackupException.NotABackup();
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), ManifestJson); }
        catch (JsonException) { throw BackupException.NotABackup(); }
        if (manifest is null) throw BackupException.NotABackup();
        if (manifest.FormatVersion > FormatVersion) throw BackupException.NewerFormat(manifest.FormatVersion);
        return manifest;
    }

    /// <summary>
    /// Replaces the library with the backup's (in place, while it stays open), brings the schema up to date, and adds the
    /// backup's artwork. Returns the backup's preferences (property list data) for the app to apply.
    /// <paramref name="artworkFrom"/> is where the covers are when not in the default place. Covers without thumbnails (from
    /// a shared folder, which keeps only originals) get them made again.
    /// </summary>
    public static byte[]? Restore(string path, LibraryDatabase database, string artworkDirectory, string? artworkFrom = null)
    {
        var manifest = ReadManifest(path);
        // Read from a temporary copy: the backup itself is never modified, and SQLite may need to write side files.
        var temporary = Path.Combine(Path.GetTempPath(), $"restore-{Guid.NewGuid()}.sqlite");
        File.Copy(Path.Combine(path, "Library.sqlite"), temporary);
        try
        {
            database.RestoreFrom(temporary);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(temporary);
        }

        Directory.CreateDirectory(artworkDirectory);
        var folder = artworkFrom ?? ArtworkFolder(path, manifest);
        var names = manifest.ArtworkFiles ?? (Directory.Exists(folder) ? Directory.GetFiles(folder).Select(Path.GetFileName).OfType<string>().ToList() : []);
        var cache = new ArtworkCache(artworkDirectory);
        foreach (var name in names.Where(name => !name.StartsWith('.')))
        {
            var destination = Path.Combine(artworkDirectory, name);
            // Content-addressed names: an existing file is the same image.
            if (!File.Exists(destination))
            {
                try { File.Copy(Path.Combine(folder, name), destination); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            }
            if (name.EndsWith(ArtworkCache.OriginalSuffix, StringComparison.Ordinal)) cache.MakeThumbnails(name[..^ArtworkCache.OriginalSuffix.Length]);
        }
        var preferences = Path.Combine(path, "Preferences.plist");
        return File.Exists(preferences) ? File.ReadAllBytes(preferences) : null;
    }
}

public sealed partial class LibraryDatabase
{
    /// <summary>Replaces this database's contents with the database file at <paramref name="path"/>, then migrates it.</summary>
    internal void RestoreFrom(string path)
    {
        lock (writeLock)
        {
            using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            using (var destination = Open())
            {
                source.Open();
                source.BackupDatabase(destination);
            }
            // Backups from older versions get the newer tables and columns.
            using var connection = Open();
            Migrations.Migrate(connection);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Points a library folder (and all its songs) at a new location, e.g. after restoring on another computer, keeping
    /// every song's history. Returns the number of songs moved.
    /// </summary>
    public int RelocateRoot(long rootId, string newPath, byte[]? bookmark = null) => Write(db =>
    {
        var root = db.QueryOne("SELECT * FROM libraryRoot WHERE id = ?", Records.ReadRoot, rootId);
        if (root is null) return 0;
        static string Trim(string path) => path.Length > 1 ? path.TrimEnd('/', '\\') : path;
        var old = Trim(root.Path);
        var @new = Trim(newPath);
        db.Execute("UPDATE libraryRoot SET path = ?, bookmark = ?, eventId = NULL, eventsVolumeId = NULL WHERE id = ?", @new, bookmark ?? root.Bookmark, rootId);
        if (old == @new) return 0;
        // The old folder's separator: a Mac backup has "/" paths, a Windows one "\".
        var oldSeparator = old.Contains('\\') && !old.Contains('/') ? '\\' : '/';
        var newSeparator = Path.DirectorySeparatorChar;
        // SQLite's substr counts code points (Mac file names are often decomposed: "é" is two), not UTF-16 units.
        var start = old.EnumerateRunes().Count() + 1;
        var prefix = LikePrefix(old + oldSeparator) + "%";
        var moved = db.Execute("""
            UPDATE track SET path = ? || REPLACE(substr(path, ?), ?, ?) WHERE rootId = ? AND (path = ? OR path LIKE ? ESCAPE '\')
            """, @new, start, oldSeparator.ToString(), newSeparator.ToString(), rootId, old, prefix);
        // CUE tracks also point at their audio file.
        db.Execute("""
            UPDATE track SET audioPath = ? || REPLACE(substr(audioPath, ?), ?, ?) WHERE rootId = ? AND audioPath LIKE ? ESCAPE '\'
            """, @new, start, oldSeparator.ToString(), newSeparator.ToString(), rootId, prefix);
        return moved;
    });

    internal static string LikePrefix(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
