using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Groovelight.Core.Library;

/// <summary>
/// A copy of the music library on a NAS (or another disk; the Mac's LibraryMirror): <c>Music/&lt;library folder&gt;/</c>
/// beside the data backups, same relative paths and formats. What was copied is kept in a manifest (on this computer and a
/// copy on the destination, in the Mac's format), so a run plans its work from the library alone and only touches the
/// destination to copy, move and remove files.
///
/// Files gone from the library are never deleted outright: they move to <c>Music/.Removed/&lt;date&gt;/</c> and are purged
/// after a number of days. A library folder that is offline (an unplugged drive) is skipped, never treated as empty, and
/// one that lost more than a quarter of its files waits for the user to confirm.
/// </summary>
public static class LibraryMirror
{
    public const string FolderName = "Music";
    public const string RemovedFolderName = ".Removed";
    public const string ManifestName = ".groovelight-mirror.json";
    internal const string PartialSuffix = ".partial";
    /// <summary>A folder losing more than this share of its files since the last run asks first.</summary>
    public const double DropThreshold = 0.25;
    /// <summary>Folders this small never ask (a few albums removed is not a lost drive).</summary>
    internal const int DropMinimum = 20;

    // MARK: Manifest

    /// <param name="Modified">The library file's modification date (seconds since 1970, to the millisecond).</param>
    /// <param name="Verified">When the copy was last read back and compared.</param>
    public sealed record Entry(long Size, double Modified, string? Sha256 = null, DateTime? Verified = null);

    public sealed class Manifest
    {
        public int FormatVersion { get; set; } = 1;
        /// <summary>Library folder path to its folder's name in <c>Music</c>.</summary>
        public Dictionary<string, string> Roots { get; set; } = [];
        /// <summary>"&lt;folder name&gt;/&lt;relative path&gt;" (with "/") to what was copied.</summary>
        public Dictionary<string, Entry> Files { get; set; } = [];
        public DateTime? LastRun { get; set; }
        public DateTime? LastSample { get; set; }

        /// <summary>The folder name in <c>Music</c> for a library folder (its own name, numbered when two share it).</summary>
        public string NameFor(string rootPath)
        {
            if (Roots.TryGetValue(rootPath, out var existing)) return existing;
            var trimmed = rootPath.TrimEnd('/', '\\');
            var slash = trimmed.LastIndexOfAny(['/', '\\']);
            var baseName = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
            if (baseName.EndsWith(':')) baseName = "";
            var name = baseName.Length == 0 ? "Music" : baseName;
            var number = 2;
            var taken = Roots.Values.ToHashSet();
            while (taken.Contains(name)) name = $"{(baseName.Length == 0 ? "Music" : baseName)} {number++}";
            Roots[rootPath] = name;
            return name;
        }

        public int FileCount(string name) => Files.Keys.Count(key => key.StartsWith(name + "/", StringComparison.Ordinal));

        /// <summary>
        /// Library folders now at another path (a restored library, a drive with another letter) keep their folder in
        /// <c>Music</c>: a path the manifest does not know takes the one mirrored folder of the same name that no library
        /// folder uses now, so its copies are not made again beside it.
        /// </summary>
        public void AdoptMovedRoots(IReadOnlyCollection<string> paths)
        {
            var current = paths.ToHashSet(StringComparer.Ordinal);
            foreach (var path in paths.Where(path => !Roots.ContainsKey(path)).Order(StringComparer.Ordinal).ToList())
            {
                var name = BaseName(path);
                var unused = Roots.Where(pair => !current.Contains(pair.Key) && string.Equals(BaseName(pair.Key), name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (unused.Count != 1) continue;
                Roots.Remove(unused[0].Key);
                Roots[path] = unused[0].Value;
            }
        }

        private static string BaseName(string path)
        {
            var trimmed = path.TrimEnd('/', '\\');
            var slash = trimmed.LastIndexOfAny(['/', '\\']);
            return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        }

        public static Manifest? Load(string path)
        {
            try { return File.Exists(path) ? JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(path), Json) : null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        public void Save(string path)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this, Json));
            File.Move(temporary, path, overwrite: true);
        }
    }

    /// <summary>The Mac's JSON: camelCase, nil left out, ISO 8601 dates.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Iso8601Converter() },
    };

    internal sealed class Iso8601Converter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTime.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
    }

    // MARK: The library side

    public readonly record struct FileInfo(long Size, double Modified)
    {
        internal bool Matches(Entry entry) => entry.Size == Size && entry.Modified == Modified;
    }

    /// <summary>Every file under <paramref name="folder"/> (hidden ones left out), by relative path with "/". Never reads the NAS.</summary>
    public static Dictionary<string, FileInfo> Scan(string folder)
    {
        if (!Directory.Exists(folder)) throw new MirrorException($"Could not read {folder}.");
        var files = new Dictionary<string, FileInfo>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
        };
        var info = new DirectoryInfo(folder);
        foreach (var file in info.EnumerateFiles("*", options))
        {
            var relative = System.IO.Path.GetRelativePath(info.FullName, file.FullName).Replace('\\', '/');
            // Hidden in the Mac's sense too (names starting with a dot, in any folder on the way).
            if (relative.Split('/').Any(part => part.StartsWith('.'))) continue;
            files[relative] = new FileInfo(file.Length, Seconds(file.LastWriteTimeUtc));
        }
        return files;
    }

    internal static double Seconds(DateTime date) =>
        Math.Round((date.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds * 1000) / 1000;

    private static DateTime FromSeconds(double seconds) => DateTime.UnixEpoch.AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    // MARK: Planning

    /// <param name="Path">The library folder's path (its key in the manifest).</param>
    /// <param name="Files">Its files, or null when it is offline.</param>
    public sealed record Source(string Path, Dictionary<string, FileInfo>? Files);

    public sealed class Plan
    {
        /// <summary>Manifest keys to copy (new or changed), with the library file's info.</summary>
        public Dictionary<string, FileInfo> Copies { get; } = [];
        /// <summary>Files renamed or moved in the library (same size and date): moved when their content is the same, else copied.</summary>
        public List<Move> Moves { get; } = [];
        /// <summary>Manifest keys of files gone from the library.</summary>
        public List<string> Removals { get; set; } = [];
        /// <summary>Library folders left out this time, and why.</summary>
        public Dictionary<string, string> Skipped { get; } = [];
        /// <summary>Library folders that lost too many files: the user confirms first.</summary>
        public List<Drop> NeedsConfirmation { get; } = [];

        public long BytesToCopy => Copies.Values.Sum(info => info.Size);
        public bool IsEmpty => Copies.Count == 0 && Moves.Count == 0 && Removals.Count == 0;
    }

    public sealed record Move(string From, string To, FileInfo Info);

    public sealed record Drop(string Folder, int Before, int Now);

    /// <summary>
    /// What a run does, from the manifest and the library alone. <paramref name="confirmed"/> are library folders the user
    /// said to mirror even though they lost many files.
    /// </summary>
    public static Plan MakePlan(Manifest manifest, IReadOnlyList<Source> sources, IReadOnlySet<string>? confirmed = null)
    {
        var plan = new Plan();
        manifest.AdoptMovedRoots(sources.Select(source => source.Path).ToList());
        // Gone from the library, by size and date, to recognize the same file under a new name.
        var gone = new Dictionary<FileInfo, List<string>>();
        var arrived = new List<(string Key, FileInfo Info)>();
        foreach (var source in sources)
        {
            var name = manifest.NameFor(source.Path);
            if (source.Files is not { } files)
            {
                plan.Skipped[source.Path] = "offline";
                continue;
            }
            var before = manifest.FileCount(name);
            if (before >= DropMinimum && files.Count < before * (1 - DropThreshold) && confirmed?.Contains(source.Path) != true)
            {
                plan.NeedsConfirmation.Add(new Drop(source.Path, before, files.Count));
                plan.Skipped[source.Path] = $"lost {before - files.Count} of {before} files";
                continue;
            }
            var prefix = name + "/";
            foreach (var (relative, info) in files)
            {
                var key = prefix + relative;
                if (manifest.Files.TryGetValue(key, out var entry) && info.Matches(entry)) continue;
                arrived.Add((key, info));
            }
            foreach (var (key, entry) in manifest.Files)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || files.ContainsKey(key[prefix.Length..])) continue;
                var info = new FileInfo(entry.Size, entry.Modified);
                if (!gone.TryGetValue(info, out var keys)) gone[info] = keys = [];
                keys.Add(key);
            }
        }
        foreach (var (key, info) in arrived.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!manifest.Files.ContainsKey(key) && gone.TryGetValue(info, out var keys) && keys.Count > 0)
            {
                keys.Sort(StringComparer.Ordinal);
                var from = keys[0];
                keys.RemoveAt(0);
                plan.Moves.Add(new Move(from, key, info));
            }
            else
            {
                plan.Copies[key] = info;
            }
        }
        plan.Removals = gone.Values.SelectMany(keys => keys).Order(StringComparer.Ordinal).ToList();
        return plan;
    }

    // MARK: Running

    public sealed record Options
    {
        /// <summary>Days files gone from the library stay in <c>.Removed</c> (null: forever).</summary>
        public int? KeepRemovedDays { get; init; } = 30;
        /// <summary>Library folders to mirror even though they lost many files.</summary>
        public IReadOnlySet<string> Confirmed { get; init; } = new HashSet<string>();
        /// <summary>Reads each new copy back and compares it.</summary>
        public bool VerifyNewCopies { get; init; } = true;
        /// <summary>How often a sample of the copies is read back, and the share of them.</summary>
        public TimeSpan SampleInterval { get; init; } = TimeSpan.FromDays(30);
        public double SampleFraction { get; init; } = 0.01;
        /// <summary>Files copied at a time.</summary>
        public int Concurrency { get; init; } = 2;
    }

    public sealed class Report
    {
        public DateTime Date { get; set; }
        public int Copied { get; set; }
        public int Moved { get; set; }
        public int Removed { get; set; }
        public int Purged { get; set; }
        public int Verified { get; set; }
        /// <summary>Copies found damaged or missing by the check, and copied again.</summary>
        public int Repaired { get; set; }
        public long BytesCopied { get; set; }
        public int TotalFiles { get; set; }
        public long TotalBytes { get; set; }
        public Dictionary<string, string> Skipped { get; set; } = [];
        public List<Drop> NeedsConfirmation { get; set; } = [];
        public List<string> Errors { get; set; } = [];
        public bool Finished { get; set; }

        /// <summary>Read from the backup folder's manifest (a mirror made before, by this computer or another), not a run's.</summary>
        public bool FromBackupFolder { get; set; }

        [JsonIgnore] public bool HasChanges => Copied + Moved + Removed + Repaired > 0;
    }

    /// <summary>What is in a backup folder's music mirror already (null when there is none): for a library pointed at it.</summary>
    public static Report? Existing(string destination)
    {
        var manifest = Manifest.Load(Path.Combine(destination, FolderName, ManifestName));
        if (manifest?.LastRun is not { } date || manifest.Files.Count == 0) return null;
        return new Report
        {
            Date = date, TotalFiles = manifest.Files.Count, TotalBytes = manifest.Files.Values.Sum(entry => entry.Size), Finished = true, FromBackupFolder = true,
        };
    }

    public abstract record Phase
    {
        public sealed record Planning : Phase;
        public sealed record Moving(int Done, int Total) : Phase;
        public sealed record Copying(int Done, int Total, long Bytes, long TotalBytes) : Phase;
        public sealed record Checking(int Done, int Total) : Phase;
        public sealed record Cleaning : Phase;
    }

    public class MirrorException(string message) : Exception(message);

    public sealed class NotEnoughSpaceException(long needed, long available)
        : MirrorException($"Not enough space on the backup folder: {Bytes(needed)} to copy, {Bytes(available)} free.");

    /// <summary>"3.2 TB" (decimal units, as Explorer's and the Mac's file sizes).</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return unit == 0 ? $"{bytes} bytes" : $"{value.ToString(value < 10 ? "0.#" : "0", CultureInfo.CurrentCulture)} {units[unit]}";
    }

    public sealed class DestinationGoneException() : MirrorException("The backup folder went away during the copy.");

    /// <summary>
    /// Mirrors <paramref name="sources"/> (library folder path to its folder on this computer, null when offline) into
    /// <paramref name="destination"/>'s <c>Music</c> folder. <paramref name="state"/> is where this computer keeps its
    /// manifest. Returns what was done; throws only when the run could not start, was cancelled, or the destination went
    /// away (what was copied until then is kept, and the next run resumes).
    /// </summary>
    public static async Task<Report> RunAsync(IReadOnlyDictionary<string, string?> sources, string destination, string state, Options? options = null,
                                              DateTime? now = null, Action<Phase>? progress = null, CancellationToken token = default)
    {
        options ??= new Options();
        var date = now ?? DateTime.UtcNow;
        progress ??= _ => { };
        var music = Path.Combine(destination, FolderName);
        Directory.CreateDirectory(music);
        var remoteManifest = Path.Combine(music, ManifestName);
        // This computer's manifest; on a new computer (or after losing it), the one on the destination.
        var manifest = Manifest.Load(state) ?? Manifest.Load(remoteManifest) ?? new Manifest();
        var report = new Report { Date = date };

        progress(new Phase.Planning());
        var destinationRoot = RootOf(destination);
        var scanned = new List<Source>();
        foreach (var (path, folder) in sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (folder is null || !Directory.Exists(folder))
            {
                scanned.Add(new Source(path, null));
                continue;
            }
            // A library folder on the destination itself (music played from the NAS) is not copied onto itself.
            if (destinationRoot is not null && string.Equals(RootOf(folder), destinationRoot, StringComparison.OrdinalIgnoreCase) && !IsSystemRoot(destinationRoot))
            {
                report.Skipped[path] = "on the backup folder's own disk";
                continue;
            }
            Dictionary<string, FileInfo>? files;
            try { files = await Task.Run(() => Scan(folder), token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or MirrorException) { files = null; }
            scanned.Add(new Source(path, files));
        }
        var plan = MakePlan(manifest, scanned, options.Confirmed);
        foreach (var (path, why) in plan.Skipped) report.Skipped[path] = why;
        report.NeedsConfirmation = plan.NeedsConfirmation;
        var local = new Dictionary<string, string>();
        foreach (var (path, folder) in sources)
        {
            if (folder is not null && manifest.Roots.TryGetValue(path, out var name)) local[name] = folder;
        }
        string? LocalPath(string key)
        {
            var slash = key.IndexOf('/');
            return slash > 0 && local.TryGetValue(key[..slash], out var root) ? Path.Combine(root, key[(slash + 1)..].Replace('/', Path.DirectorySeparatorChar)) : null;
        }
        string RemotePath(string key) => Path.Combine(music, key.Replace('/', Path.DirectorySeparatorChar));
        var touchedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Space for what is to be copied (the moved files are already there).
        if (BackupDestination.AvailableSpace(destination) is { } available && available < plan.BytesToCopy + plan.BytesToCopy / 100)
            throw new NotEnoughSpaceException(plan.BytesToCopy, available);

        // Moves: renamed or moved in the library, the same content.
        for (var index = 0; index < plan.Moves.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var move = plan.Moves[index];
            progress(new Phase.Moving(index, plan.Moves.Count));
            if (!manifest.Files.TryGetValue(move.From, out var entry) || LocalPath(move.To) is not { } source) continue;
            var from = RemotePath(move.From);
            var to = RemotePath(move.To);
            string? current = null;
            if (entry.Sha256 is not null)
            {
                try { current = await Task.Run(() => HashFile(source), token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            if (current is null || current != entry.Sha256 || !File.Exists(from))
            {
                plan.Copies[move.To] = move.Info;
                plan.Removals.Add(move.From);
                continue;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to, overwrite: true);
                touchedFolders.Add(Path.GetDirectoryName(from)!);
                manifest.Files.Remove(move.From);
                manifest.Files[move.To] = entry with { Size = move.Info.Size, Modified = move.Info.Modified };
                report.Moved++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                plan.Copies[move.To] = move.Info;
                plan.Removals.Add(move.From);
            }
        }

        // Removals: kept in .Removed/<date>/ for a while.
        var day = date.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var key in plan.Removals.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var file = RemotePath(key);
            if (File.Exists(file))
            {
                var kept = Path.Combine(music, RemovedFolderName, day, key.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
                    File.Move(file, kept, overwrite: true);
                    touchedFolders.Add(Path.GetDirectoryName(file)!);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    report.Errors.Add($"Could not set aside {key}: {error.Message}");
                    continue;
                }
            }
            manifest.Files.Remove(key);
            report.Removed++;
        }
        TrySave(manifest, state);

        // Copies, a few at a time, saving the manifest as they go (a run cut short resumes where it stopped).
        var copies = plan.Copies.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
        var totalBytes = copies.Sum(pair => pair.Value.Size);
        var lastSave = DateTime.UtcNow;
        var done = 0;
        progress(new Phase.Copying(0, copies.Count, 0, totalBytes));
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var running = new List<Task<CopyResult>>();
            var next = 0;
            bool AddNext()
            {
                while (next < copies.Count)
                {
                    var (key, info) = copies[next++];
                    if (LocalPath(key) is not { } source) continue;
                    var isNew = !manifest.Files.ContainsKey(key);
                    var verify = options.VerifyNewCopies && isNew;
                    var target = RemotePath(key);
                    running.Add(Task.Run(() => CopyOne(key, info, source, target, verify, adopt: isNew), stop.Token));
                    return true;
                }
                return false;
            }
            for (var slot = 0; slot < Math.Max(1, options.Concurrency) && AddNext(); slot++) { }
            while (running.Count > 0)
            {
                var finished = await Task.WhenAny(running);
                running.Remove(finished);
                if (finished.IsCanceled)
                {
                    stop.Cancel();
                    TrySave(manifest, state);
                    token.ThrowIfCancellationRequested();
                    continue;
                }
                var result = await finished;
                done++;
                switch (result.Outcome)
                {
                    case CopyOutcome.Copied copied:
                        manifest.Files[result.Key] = new Entry(result.Info.Size, result.Info.Modified, copied.Sha256, copied.Verified ? date : null);
                        if (!copied.Adopted)
                        {
                            report.Copied++;
                            report.BytesCopied += result.Info.Size;
                        }
                        break;
                    case CopyOutcome.Failed failed:
                        if (failed.DestinationGone)
                        {
                            stop.Cancel();
                            try { await Task.WhenAll(running); } catch (Exception) { }
                            TrySave(manifest, state);
                            throw new DestinationGoneException();
                        }
                        if (report.Errors.Count < 50) report.Errors.Add(failed.Message);
                        break;
                }
                progress(new Phase.Copying(done, copies.Count, report.BytesCopied, totalBytes));
                if (DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(30))
                {
                    TrySave(manifest, state);
                    lastSave = DateTime.UtcNow;
                }
                if (token.IsCancellationRequested)
                {
                    try { await Task.WhenAll(running); } catch (Exception) { }
                    TrySave(manifest, state);
                    token.ThrowIfCancellationRequested();
                }
                AddNext();
            }
        }

        // Now and then, a sample of the copies is read back: one damaged on the NAS (or gone) is copied again.
        if (manifest.LastSample is { } lastSample ? date - lastSample >= options.SampleInterval : manifest.Files.Count > 0)
        {
            var candidates = manifest.Files.Where(pair => pair.Value.Sha256 is not null && (pair.Value.Verified is not { } verified || date - verified >= options.SampleInterval))
                                           .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();
            var count = Math.Min(candidates.Count, Math.Max(1, Math.Min(500, (int)Math.Ceiling(manifest.Files.Count * options.SampleFraction))));
            var sample = candidates.OrderBy(_ => Random.Shared.Next()).Take(count).ToList();
            for (var index = 0; index < sample.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                progress(new Phase.Checking(index, sample.Count));
                var key = sample[index];
                if (!manifest.Files.TryGetValue(key, out var entry) || LocalPath(key) is not { } source) continue;
                // Only a library file that did not change since it was copied tells anything about the copy.
                var file = new System.IO.FileInfo(source);
                if (!file.Exists || file.Length != entry.Size || Seconds(file.LastWriteTimeUtc) != entry.Modified) continue;
                var target = RemotePath(key);
                string? copyHash = null;
                try { copyHash = await Task.Run(() => HashFile(target), token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                if (copyHash is not null && copyHash == entry.Sha256)
                {
                    manifest.Files[key] = entry with { Verified = date };
                    report.Verified++;
                    continue;
                }
                var info = new FileInfo(entry.Size, entry.Modified);
                switch ((await Task.Run(() => CopyOne(key, info, source, target, verify: true, adopt: false), token)).Outcome)
                {
                    case CopyOutcome.Copied copied:
                        manifest.Files[key] = new Entry(info.Size, info.Modified, copied.Sha256, date);
                        report.Repaired++;
                        report.Verified++;
                        break;
                    case CopyOutcome.Failed failed:
                        if (failed.DestinationGone) throw new DestinationGoneException();
                        report.Errors.Add(failed.Message);
                        break;
                }
            }
            manifest.LastSample = date;
        }

        // Cleaning up: folders left empty by moves and removals, and what stayed in .Removed long enough.
        progress(new Phase.Cleaning());
        foreach (var folder in touchedFolders) RemoveEmptyFolders(folder, music);
        if (options.KeepRemovedDays is { } days) report.Purged = PurgeRemoved(music, days, date);

        manifest.LastRun = date;
        manifest.Save(state);
        TrySave(manifest, remoteManifest);
        report.TotalFiles = manifest.Files.Count;
        report.TotalBytes = manifest.Files.Values.Sum(entry => entry.Size);
        report.Finished = true;
        return report;
    }

    private static void TrySave(Manifest manifest, string path)
    {
        try { manifest.Save(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The drive or share a path is on ("D:\", "\\nas\share").</summary>
    private static string? RootOf(string path)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(path))?.TrimEnd('\\', '/'); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool IsSystemRoot(string root) =>
        string.Equals(RootOf(Environment.SystemDirectory is { Length: > 0 } system ? system : "/"), root, StringComparison.OrdinalIgnoreCase) || root.Length == 0;

    // MARK: Copying

    internal abstract record CopyOutcome
    {
        public sealed record Copied(string Sha256, bool Verified, bool Adopted) : CopyOutcome;
        public sealed record Failed(string Message, bool DestinationGone) : CopyOutcome;
    }

    internal sealed record CopyResult(string Key, FileInfo Info, CopyOutcome Outcome);

    /// <summary>
    /// Copies one file through <c>.&lt;name&gt;.partial</c> (renamed when whole), keeping its date, and its hash on the way.
    /// <paramref name="adopt"/>: a file already there with the same size and date (a run cut short before saving) is kept.
    /// </summary>
    internal static CopyResult CopyOne(string key, FileInfo info, string source, string target, bool verify, bool adopt)
    {
        var folder = Path.GetDirectoryName(target)!;
        if (adopt)
        {
            try
            {
                var existing = new System.IO.FileInfo(target);
                if (existing.Exists && existing.Length == info.Size && Math.Abs(Seconds(existing.LastWriteTimeUtc) - info.Modified) < 2)
                    return new CopyResult(key, info, new CopyOutcome.Copied(HashFile(source), false, true));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var partial = Path.Combine(folder, $".{Path.GetFileName(target)}{PartialSuffix}");
            try
            {
                Directory.CreateDirectory(folder);
                var sha = CopyHashing(source, partial);
                File.SetLastWriteTimeUtc(partial, FromSeconds(info.Modified));
                if (verify && HashFile(partial) != sha)
                {
                    TryDelete(partial);
                    lastError = new MirrorException($"The copy of {key} did not match the original after two tries.");
                    continue;
                }
                File.Move(partial, target, overwrite: true);
                // The temporary name started with a dot; the copy is a normal file.
                return new CopyResult(key, info, new CopyOutcome.Copied(sha, verify, false));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                TryDelete(partial);
                lastError = error;
                if (IsGone(error)) break;
            }
        }
        return new CopyResult(key, info, new CopyOutcome.Failed($"{key}: {lastError?.Message ?? "not copied"}", lastError is not null && IsGone(lastError)));
    }

    /// <summary>Whether an error means the destination went away (the share disconnected, the network down).</summary>
    internal static bool IsGone(Exception error)
    {
        if (error is not IOException) return false;
        // ERROR_NOT_READY, BAD_NETPATH, DEV_NOT_EXIST, UNEXP_NET_ERR, NETNAME_DELETED, BAD_NET_NAME, SEM_TIMEOUT,
        // NETWORK_UNREACHABLE, HOST_UNREACHABLE, CONNECTION_ABORTED.
        return (error.HResult & 0xFFFF) is 21 or 53 or 55 or 59 or 64 or 67 or 121 or 1231 or 1232 or 1236;
    }

    private const int ChunkSize = 4 << 20;

    internal static string CopyHashing(string source, string target)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSize];
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
        using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1))
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
            }
            output.Flush(flushToDisk: true);
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    public static string HashFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ChunkSize, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // MARK: Cleaning up

    internal static void RemoveEmptyFolders(string folder, string top)
    {
        var current = Path.GetFullPath(folder).TrimEnd('\\', '/');
        var stop = Path.GetFullPath(top).TrimEnd('\\', '/');
        while (current.StartsWith(stop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var entries = Directory.EnumerateFileSystemEntries(current).Select(Path.GetFileName).ToList();
                // The Mac's, Windows' and the NAS's own litter does not keep a folder.
                if (!entries.All(name => name is ".DS_Store" or "Thumbs.db" or "desktop.ini" || name!.StartsWith("._", StringComparison.Ordinal))) return;
                Directory.Delete(current, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return;
            }
            current = Path.GetDirectoryName(current)!;
        }
    }

    /// <summary>Removes days in <c>.Removed</c> older than <paramref name="days"/>. Returns how many files went.</summary>
    internal static int PurgeRemoved(string music, int days, DateTime now)
    {
        var removed = Path.Combine(music, RemovedFolderName);
        if (!Directory.Exists(removed)) return 0;
        var purged = 0;
        foreach (var folder in Directory.EnumerateDirectories(removed))
        {
            if (!DateTime.TryParseExact(Path.GetFileName(folder), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var day)) continue;
            if (now.ToUniversalTime() - day.ToUniversalTime() <= TimeSpan.FromDays(days)) continue;
            try
            {
                purged += Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return purged;
    }

    // MARK: Restoring

    /// <param name="Day">The day it was set aside.</param>
    /// <param name="Key">"&lt;folder name&gt;/&lt;relative path&gt;" (with "/").</param>
    public sealed record RemovedFile(string Day, string Key, string Path, long Size);

    /// <summary>Files in <c>.Removed</c>, newest day first.</summary>
    public static List<RemovedFile> RemovedFiles(string destination)
    {
        var removed = Path.Combine(destination, FolderName, RemovedFolderName);
        var files = new List<RemovedFile>();
        if (!Directory.Exists(removed)) return files;
        foreach (var day in Directory.EnumerateDirectories(removed).OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(day);
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
            foreach (var file in new DirectoryInfo(day).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
            {
                var key = Path.GetRelativePath(day, file.FullName).Replace('\\', '/');
                if (key.Split('/').Any(part => part.StartsWith('.'))) continue;
                files.Add(new RemovedFile(name, key, file.FullName, file.Length));
            }
        }
        return files;
    }

    /// <summary>
    /// Copies files from the mirror (or <c>.Removed</c>) back to the library: each pair is a mirror file and where it goes.
    /// Existing files are left alone. Returns how many were copied, and the errors.
    /// </summary>
    public static Task<(int Copied, List<string> Errors)> CopyBackAsync(IReadOnlyList<(string From, string To)> files, Action<int, int>? progress = null,
                                                                       CancellationToken token = default) => Task.Run(() =>
    {
        var copied = 0;
        var errors = new List<string>();
        for (var index = 0; index < files.Count; index++)
        {
            if (token.IsCancellationRequested) break;
            progress?.Invoke(index, files.Count);
            var (from, to) = files[index];
            if (File.Exists(to)) continue;
            var partial = Path.Combine(Path.GetDirectoryName(to)!, $".{Path.GetFileName(to)}{PartialSuffix}");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                CopyHashing(from, partial);
                File.SetLastWriteTimeUtc(partial, File.GetLastWriteTimeUtc(from));
                File.Move(partial, to);
                copied++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                TryDelete(partial);
                errors.Add($"{Path.GetFileName(from)}: {error.Message}");
            }
        }
        progress?.Invoke(files.Count, files.Count);
        return (copied, errors);
    }, token);

    /// <summary>Every file of a mirrored library folder (from the manifest), mapped onto <paramref name="folder"/>: what Copy Back copies.</summary>
    public static List<(string From, string To)> FilesOf(string name, string destination, Manifest manifest, string folder)
    {
        var music = Path.Combine(destination, FolderName);
        var prefix = name + "/";
        return manifest.Files.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)
            .Select(key => (Path.Combine(music, key.Replace('/', Path.DirectorySeparatorChar)),
                            Path.Combine(folder, key[prefix.Length..].Replace('/', Path.DirectorySeparatorChar)))).ToList();
    }
}
