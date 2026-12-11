using System.Globalization;
using Groovelight.Core;
using Groovelight.Core.Library;
using Groovelight.Metadata;

namespace Groovelight.Model;

/// <summary>Online metadata for the app: lyrics lookups, album and artist info, Fix Metadata and the missing info job (the Mac's MetadataStore).</summary>
public sealed class MetadataStore : Support.Observable
{
    public const string FetchLyricsKey = "metadata.fetchLyrics";
    public const string WriteTagsKey = "metadata.writeTags";
    public const string ContactKey = "metadata.contact";
    public const string FetchAlbumInfoKey = "metadata.fetchAlbumInfo";

    private readonly AppModel model;
    private LibraryDatabase Database => model.Database;
    private Preferences Preferences => model.Preferences;

    /// <summary>One limiter for the whole app: MusicBrainz allows one request per second per client.</summary>
    private static readonly RateLimiter MusicBrainzLimiter = new(TimeSpan.FromMilliseconds(1100));
    /// <summary>LRCLIB answers bursts with "busy": one shared pace for every lyrics lookup.</summary>
    private static readonly RateLimiter LrcLibLimiter = new(TimeSpan.FromMilliseconds(400));
    private static readonly HttpFetcher Fetcher = new();

    public MetadataStore(AppModel model)
    {
        this.model = model;
        Preferences.Register(new Dictionary<string, object?> { [FetchLyricsKey] = true, [WriteTagsKey] = false, [FetchAlbumInfoKey] = true });
        _ = IndexSavedCreditsAsync();
    }

    /// <summary>Built per use so the contact setting applies right away.</summary>
    public MetadataService Service
    {
        get
        {
            var identity = Identity;
            return new MetadataService(identity, Fetcher, new MusicBrainzClient(Fetcher, identity, MusicBrainzLimiter), new LrcLibClient(Fetcher, identity, LrcLibLimiter));
        }
    }

    private ClientIdentity Identity => new(typeof(MetadataStore).Assembly.GetName().Version?.ToString(3) ?? "0",
        Contact: Preferences.String(ContactKey)?.Trim() is { Length: > 0 } contact ? contact : ClientIdentity.ProjectUrl);

    public bool WritesTags => Preferences.Bool(WriteTagsKey);

    /// <summary>Fills the credits index from album info saved before the index existed (a Mac library, say).</summary>
    private async Task IndexSavedCreditsAsync()
    {
        await Task.Run(() =>
        {
            if (Database.Read(db => db.CreditIndexCount()) != 0) return;
            foreach (var (albumKey, data) in Database.Read(db => db.AllAlbumInfo()))
            {
                if (AlbumInfo.Decode(data) is { } info) Database.SetCredits(info.CreditEntries(albumKey), albumKey);
            }
        });
    }

    // MARK: Lyrics

    /// <summary>Tracks whose online lyrics lookup is running, for a "Searching" state.</summary>
    public HashSet<long> LyricsInFlight { get; } = [];

    /// <summary>Looks up lyrics online for a track without any, at most once a week per track. True when lyrics were found.</summary>
    public async Task<bool> EnsureLyricsAsync(Track track)
    {
        if (!Preferences.Bool(FetchLyricsKey) || track.Id is not { } id || track.DisplayLyrics() is not null || LyricsInFlight.Contains(id)) return false;
        if (track.LyricsCheckedAt is { } checkedAt && checkedAt > DateTime.UtcNow.AddDays(-7)) return false;
        LyricsInFlight.Add(id);
        OnPropertyChanged(nameof(LyricsInFlight));
        try
        {
            var lyrics = await Service.LyricsAsync(track);
            await Task.Run(() => Database.SetFetchedLyrics(lyrics?.BestText, id));
            return lyrics?.BestText is not null;
        }
        catch (Exception error) when (IsOffline(error))
        {
            // Offline or service error: try again next time.
            return false;
        }
        finally
        {
            LyricsInFlight.Remove(id);
            OnPropertyChanged(nameof(LyricsInFlight));
        }
    }

    internal static bool IsOffline(Exception error) =>
        error is MetadataException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or IOException;

    // MARK: Album credits and background

    /// <summary>Albums whose credits are being looked up.</summary>
    public HashSet<string> AlbumInfoInFlight { get; } = [];

    /// <summary>
    /// Fetches an album's credits and Wikipedia summary unless cached. Albums without a match are retried after 30 days;
    /// errors (offline) are not cached.
    /// </summary>
    public async Task LoadAlbumInfoAsync(string albumKey, bool force = false)
    {
        if ((!Preferences.Bool(FetchAlbumInfoKey) && !force) || AlbumInfoInFlight.Contains(albumKey)) return;
        if (!force && await Task.Run(() => Database.Read(db => db.AlbumInfo(albumKey))) is { } cached)
        {
            var isMiss = AlbumInfo.Decode(cached.Data)?.IsEmpty ?? true;
            if (!isMiss || cached.FetchedAt > DateTime.UtcNow.AddDays(-30)) return;
        }
        var tracks = await Task.Run(() => Database.Read(db => db.TracksOfAlbum(albumKey)));
        if (tracks.Count == 0) return;
        AlbumInfoInFlight.Add(albumKey);
        OnPropertyChanged(nameof(AlbumInfoInFlight));
        try
        {
            var info = await Service.AlbumInfoAsync(tracks, WikipediaLanguages);
            await Task.Run(() =>
            {
                Database.SetAlbumInfo(info.Encode(), albumKey);
                Database.SetCredits(info.CreditEntries(albumKey), albumKey);
            });
        }
        catch (Exception error) when (IsOffline(error))
        {
        }
        finally
        {
            AlbumInfoInFlight.Remove(albumKey);
            OnPropertyChanged(nameof(AlbumInfoInFlight));
        }
    }

    /// <summary>Artists whose background is being looked up.</summary>
    public HashSet<string> ArtistInfoInFlight { get; } = [];

    /// <summary>Fetches an artist's Wikipedia summary and photo unless cached (misses retried after 30 days).</summary>
    public async Task LoadArtistInfoAsync(string name, bool force = false)
    {
        if ((!Preferences.Bool(FetchAlbumInfoKey) && !force) || ArtistInfoInFlight.Contains(name)
            || name.Equals("various artists", StringComparison.OrdinalIgnoreCase) || name.Equals("unknown artist", StringComparison.OrdinalIgnoreCase)
            || name == ArtistSummary.Compilations) return;
        if (!force && await Task.Run(() => Database.Read(db => db.ArtistInfo(name))) is { } cached)
        {
            var info = ArtistInfo.Decode(cached.Data);
            var isMiss = info?.IsEmpty ?? true;
            // Info found before photos were fetched gets one more lookup for the photo, and an artist whose Wikipedia
            // lookup never finished (saved before errors were told apart from "no article") one more for the article.
            var needsPhoto = info is { IsEmpty: false, ImageChecked: null };
            if (!needsPhoto && info?.NeedsAbout != true && (!isMiss || cached.FetchedAt > DateTime.UtcNow.AddDays(-30))) return;
        }
        // Their albums in the library identify the artist exactly (names are ambiguous).
        var albums = await Task.Run(() => Database.Read(db => db.Albums(AlbumSort.Year, name)));
        ArtistInfoInFlight.Add(name);
        OnPropertyChanged(nameof(ArtistInfoInFlight));
        try
        {
            var service = Service;
            var info = await service.ArtistInfoAsync(name, albums.Select(album => album.Title).Where(title => title != "Unknown Album").ToList(), WikipediaLanguages);
            // The photo from the Wikipedia article, kept with the other artwork (offline, and in backups).
            if (info.About?.ImageUrl is { } imageUrl && Uri.TryCreate(imageUrl, UriKind.Absolute, out var url))
            {
                try
                {
                    if (await service.Artwork.DownloadAsync(new ArtworkCandidate(ArtworkSource.Wikimedia, url)) is { } data)
                        info = info with { ImageHash = await Task.Run(() => model.Artwork.Store(data)) };
                }
                catch (Exception error) when (IsOffline(error)) { }
            }
            info = info with { ImageChecked = true };
            await Task.Run(() => Database.SetArtistInfo(info.Encode(), name));
        }
        catch (Exception error) when (IsOffline(error))
        {
        }
        finally
        {
            ArtistInfoInFlight.Remove(name);
            OnPropertyChanged(nameof(ArtistInfoInFlight));
        }
    }

    /// <summary>The user's languages as Wikipedia codes ("pt-BR" to "pt"), then English.</summary>
    public static IReadOnlyList<string> WikipediaLanguages
    {
        get
        {
            var codes = new List<string>();
            foreach (var language in Windows.System.UserProfile.GlobalizationPreferences.Languages)
            {
                try { codes.Add(new CultureInfo(language).TwoLetterISOLanguageName); }
                catch (CultureNotFoundException) { }
            }
            codes.Add(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
            codes.Add("en");
            return codes.Distinct().ToList();
        }
    }

    // MARK: Fixing metadata

    public void Review(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count > 0) model.Request(new DialogRequest.FixMetadata(tracks));
    }

    public sealed class ApplyResult
    {
        public int Updated { get; set; }
        public int Written { get; set; }
        public List<string> FailedWrites { get; } = [];
    }

    /// <summary>Fixes being saved (this one and those waiting behind it), shown in the navigation pane while they run.</summary>
    public sealed record ApplyProgress(int Done, int Total, bool WritesFiles);

    private ApplyProgress? applyProgress;
    public ApplyProgress? CurrentApply { get => applyProgress; private set => Set(ref applyProgress, value); }
    private int pendingApplies;
    public bool IsApplying => pendingApplies > 0;
    /// <summary>Fixes waiting behind the one being saved.</summary>
    public int QueuedApplies => Math.Max(0, pendingApplies - 1);
    private Task lastApply = Task.CompletedTask;
    /// <summary>"Stop After This Song" when quitting: the rest is left as it was.</summary>
    private bool stopApplying;
    /// <summary>Runs once the last fix is saved (closing the window when the user chose to quit when done).</summary>
    public event Action? AppliesFinished;

    /// <summary>
    /// Applies accepted changes. When writing to files is on, tags go into the files and the database follows; files that
    /// cannot be written keep the fix as a database override. A new cover is kept in the library and, when writing to
    /// files, saved once as the album folder's cover.jpg: embedding it would make the file outgrow the room kept for tags,
    /// rewriting all of it (seconds a song on an external drive). It is embedded only in songs that share their folder with
    /// songs not being fixed. Fixes run one after another, in the background: the dialogs close at once and the
    /// navigation pane shows the progress. <paramref name="progress"/> hears how many songs are done out of how many.
    /// </summary>
    public async Task<ApplyResult> ApplyAsync(IReadOnlyDictionary<long, TrackMetadata> changes, byte[]? cover, IReadOnlyList<long> coverTrackIds,
                                              bool writeToFiles, Action<int, int>? progress = null)
    {
        var previous = lastApply;
        pendingApplies++;
        OnPropertyChanged(nameof(IsApplying));
        var task = RunAfter(previous, () => PerformApplyAsync(changes, cover, coverTrackIds, writeToFiles, progress));
        lastApply = task;
        ApplyResult result;
        try
        {
            result = await task;
        }
        finally
        {
            pendingApplies--;
            OnPropertyChanged(nameof(IsApplying));
            if (pendingApplies == 0)
            {
                CurrentApply = null;
                stopApplying = false;
                AppliesFinished?.Invoke();
            }
        }
        return result;
    }

    private static async Task<ApplyResult> RunAfter(Task previous, Func<Task<ApplyResult>> next)
    {
        try { await previous; } catch (Exception) { /* An earlier fix's failure is its own. */ }
        return await next();
    }

    /// <summary>
    /// Fix Metadata and Get Info: saves in the background (the dialogs have closed), tells about files that could not be
    /// written, and reopens the album (maybe renamed) if its page is still the one shown.
    /// </summary>
    public async Task SaveInBackgroundAsync(IReadOnlyDictionary<long, TrackMetadata> changes, byte[]? cover, IReadOnlyList<long> ids,
                                            bool writeToFiles, IReadOnlySet<string> albumKeys)
    {
        var result = await ApplyAsync(changes, cover, cover is null ? [] : ids, writeToFiles);
        if (result.FailedWrites.Count > 0)
            model.ErrorMessage = $"Could not write tags to {result.FailedWrites.Count} file(s): {string.Join(", ", result.FailedWrites.Take(3))}. The changes were saved in the library instead.";
        await model.ReopenAlbumAsync(ids.FirstOrDefault(), albumKeys);
    }

    /// <summary>Stops after the song being written (quitting): the songs not reached are left as they were.</summary>
    public void StopAfterCurrentSong()
    {
        if (IsApplying) stopApplying = true;
    }

    private async Task<ApplyResult> PerformApplyAsync(IReadOnlyDictionary<long, TrackMetadata> changes, byte[]? cover, IReadOnlyList<long> coverTrackIds,
                                                      bool writeToFiles, Action<int, int>? progress)
    {
        var result = new ApplyResult();
        if (stopApplying) return result;
        var coverIds = coverTrackIds.ToHashSet();
        var keys = changes.Keys.Concat(coverTrackIds).Distinct().ToList();
        var (tracks, folderSongs) = await Task.Run(() => Database.Read(db =>
        {
            var tracks = db.FetchTracks($"SELECT * FROM track WHERE id IN ({string.Join(",", keys.DefaultIfEmpty(-1))})");
            // The songs of each folder the cover goes to, to tell whether all of them get it.
            var folderSongs = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            if (cover is null || !writeToFiles) return (tracks, folderSongs);
            foreach (var folder in tracks.Where(track => track.Id is { } id && coverIds.Contains(id)).Select(FolderOf).OfType<string>()
                                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var inside = db.FetchTracks("SELECT * FROM track WHERE (path >= ? AND path < ?) OR (audioPath >= ? AND audioPath < ?)",
                                            folder + Path.DirectorySeparatorChar, folder + (char)(Path.DirectorySeparatorChar + 1),
                                            folder + Path.DirectorySeparatorChar, folder + (char)(Path.DirectorySeparatorChar + 1));
                folderSongs[folder] = inside.Where(track => string.Equals(FolderOf(track), folder, StringComparison.OrdinalIgnoreCase))
                                            .Select(track => track.Id).OfType<long>().ToHashSet();
            }
            return (tracks, folderSongs);
        }));
        var byId = tracks.Where(track => track.Id is not null).ToDictionary(track => track.Id!.Value);
        string? coverHash = cover is null ? null : await Task.Run(() => model.Artwork.Store(cover));
        // Folders whose every song gets the cover take it as their cover file.
        var coverFolders = folderSongs.Where(pair => pair.Value.IsSubsetOf(coverIds)).Select(pair => pair.Key)
                                      .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var overrides = new Dictionary<long, TrackMetadata>();
        var inFiles = new Dictionary<long, TrackMetadata>();
        var fileInfo = new Dictionary<long, (long, DateTime)>();
        // The library's own scans wait while files are rewritten: they would read them back and compete for the disk.
        // Released once the database knows the files' new size and date, so the scans that follow skip them.
        if (writeToFiles) model.Sync.HoldScans();
        try
        {
            if (cover is not null && coverHash is not null)
            {
                foreach (var folder in coverFolders)
                {
                    try
                    {
                        await Task.Run(() => ArtworkCache.WriteFolderCover(cover, folder));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        result.FailedWrites.Add($"{Path.GetFileName(folder)}/cover");
                    }
                }
            }
            // Songs that get the cover embedded (sharing a folder with others), or text fixes.
            var embedIds = coverHash is null ? [] : coverIds.Where(id => byId.TryGetValue(id, out var track) && FolderOf(track) is { } folder
                                                                         && !coverFolders.Contains(folder)).ToHashSet();
            var ids = changes.Keys.Union(writeToFiles ? embedIds : []).ToList();
            var done = 0;
            var applied = 0;
            CurrentApply = new ApplyProgress(0, ids.Count, writeToFiles);
            progress?.Invoke(0, ids.Count);
            foreach (var id in ids)
            {
                if (stopApplying) break;
                applied++;
                var metadata = changes.GetValueOrDefault(id) ?? new TrackMetadata();
                // A cue track shares its audio file with the rest of the album: its fixes stay in the library.
                if (!writeToFiles || !byId.TryGetValue(id, out var track) || track.IsCueTrack)
                {
                    overrides[id] = metadata;
                }
                else
                {
                    var embedCover = embedIds.Contains(id) ? cover : null;
                    // Earlier fixes kept only in the database go into the file too, since its overrides are cleared after.
                    var toWrite = (track.GetOverrides() ?? new TrackMetadata()).Merging(metadata);
                    try
                    {
                        var written = await Task.Run(() => TagWriter.Write(toWrite, track.Path, frontCover: embedCover));
                        fileInfo[id] = (written.FileSize, written.ModifiedAt);
                        inFiles[id] = toWrite;
                        result.Written++;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException or NotSupportedException)
                    {
                        result.FailedWrites.Add(Path.GetFileName(track.Path));
                        overrides[id] = metadata;
                    }
                }
                done++;
                CurrentApply = new ApplyProgress(done, ids.Count, writeToFiles);
                progress?.Invoke(done, ids.Count);
            }
            // One write for every song at the end, rather than one per song waiting behind other writers each time.
            try
            {
                await Task.Run(() =>
                {
                    Database.UpdateFileInfo(fileInfo);
                    Database.ApplyMetadata(overrides.Where(pair => !pair.Value.IsEmpty).ToDictionary(), asOverrides: true);
                    Database.ApplyMetadata(inFiles, asOverrides: false);
                    if (coverHash is not null) Database.SetFetchedArtwork(coverHash, coverTrackIds);
                });
            }
            catch (Microsoft.Data.Sqlite.SqliteException error)
            {
                result.FailedWrites.Add(error.Message);
            }
            result.Updated = applied;
        }
        finally
        {
            if (writeToFiles) model.Sync.ResumeScans();
        }
        return result;
    }

    /// <summary>The folder of a song's file (a cue track's audio file).</summary>
    private static string? FolderOf(Track track) => Path.GetDirectoryName(track.FilePath);

    // MARK: Fetching missing info for the whole library

    /// <summary>One step of the library job, in the order it runs.</summary>
    public enum LibraryStep { Albums, Artists, Artwork, Lyrics }

    public static string StepTitle(LibraryStep step) => step switch
    {
        LibraryStep.Albums => "Album credits and info",
        LibraryStep.Artists => "Artist info",
        LibraryStep.Artwork => "Missing artwork",
        _ => "Lyrics",
    };

    public sealed record LibraryJobProgress(LibraryStep Step, int Done, int Total, IReadOnlyList<LibraryStep> Remaining);

    /// <summary>Progress of the background job, null when idle.</summary>
    private LibraryJobProgress? libraryJob;
    public LibraryJobProgress? LibraryJob { get => libraryJob; private set => Set(ref libraryJob, value); }

    private CancellationTokenSource? libraryCancellation;
    private readonly Queue<(List<LibraryStep> Steps, IReadOnlySet<long>? Ids)> queuedJobs = new();

    public bool IsFetchingLibraryInfo => libraryCancellation is not null;

    /// <summary>
    /// Fetches what is missing in the library (or for some songs: those just imported), one request at a time: album
    /// credits and backgrounds, artist backgrounds, covers, then lyrics. A job asked for while another runs is queued.
    /// </summary>
    public async void FetchMissingInfo(IReadOnlyList<LibraryStep>? steps = null, IReadOnlySet<long>? trackIds = null)
    {
        var enabled = (steps ?? Enum.GetValues<LibraryStep>()).Where(step => step switch
        {
            LibraryStep.Albums or LibraryStep.Artists => Preferences.Bool(FetchAlbumInfoKey),
            LibraryStep.Lyrics => Preferences.Bool(FetchLyricsKey),
            _ => true,
        }).ToList();
        if (enabled.Count == 0) return;
        queuedJobs.Enqueue((enabled, trackIds));
        if (libraryCancellation is not null) return;
        libraryCancellation = new CancellationTokenSource();
        OnPropertyChanged(nameof(IsFetchingLibraryInfo));
        var token = libraryCancellation.Token;
        try
        {
            while (queuedJobs.Count > 0 && !token.IsCancellationRequested)
            {
                var job = queuedJobs.Dequeue();
                await RunJobAsync(job.Steps, job.Ids, token);
            }
        }
        finally
        {
            LibraryJob = null;
            libraryCancellation = null;
            queuedJobs.Clear();
            OnPropertyChanged(nameof(IsFetchingLibraryInfo));
        }
    }

    public void StopFetchingMissingInfo() => libraryCancellation?.Cancel();

    private async Task RunJobAsync(List<LibraryStep> steps, IReadOnlySet<long>? ids, CancellationToken token)
    {
        HashSet<string>? albumKeys = null, artists = null;
        if (ids is not null)
        {
            var tracks = await Task.Run(() => Database.Read(db => db.FetchTracks($"SELECT * FROM track WHERE id IN ({string.Join(",", ids.DefaultIfEmpty(-1))})")));
            albumKeys = tracks.Select(track => track.AlbumKey).ToHashSet();
            artists = tracks.SelectMany(track => new[] { track.DisplayAlbumArtist, track.DisplayArtist }).Select(name => name.ToLowerInvariant()).ToHashSet();
        }
        for (var index = 0; index < steps.Count && !token.IsCancellationRequested; index++)
        {
            var step = steps[index];
            var remaining = steps.Skip(index + 1).ToList();
            switch (step)
            {
                case LibraryStep.Albums:
                {
                    var keys = await Task.Run(() => Database.Read(db => db.AlbumKeysWithoutInfo()));
                    if (albumKeys is not null) keys = keys.Where(albumKeys.Contains).ToList();
                    await RunAsync(step, keys, remaining, key => LoadAlbumInfoAsync(key, force: true), token);
                    break;
                }
                case LibraryStep.Artists:
                {
                    var names = await Task.Run(() => Database.Read(db =>
                    {
                        // Never looked up, or looked up before photos were fetched.
                        var all = db.Artists();
                        var withoutPhoto = db.AllArtistInfo().Where(row => ArtistInfo.Decode(row.Data) is { IsEmpty: false, ImageChecked: null })
                            .Select(row => all.FirstOrDefault(artist => artist.Name.ToLowerInvariant() == row.ArtistKey)?.Name).OfType<string>();
                        return db.ArtistNamesWithoutInfo().Concat(withoutPhoto).ToList();
                    }));
                    if (artists is not null) names = names.Where(name => artists.Contains(name.ToLowerInvariant())).ToList();
                    await RunAsync(step, names, remaining, name => LoadArtistInfoAsync(name, force: true), token);
                    break;
                }
                case LibraryStep.Artwork:
                {
                    var albums = await Task.Run(() => Database.Read(db => db.Albums().Where(album => album.ArtworkHash is null && album.Title != "Unknown Album").ToList()));
                    if (albumKeys is not null) albums = albums.Where(album => albumKeys.Contains(album.AlbumKey)).ToList();
                    await RunAsync(step, albums, remaining, FetchCoverAsync, token);
                    break;
                }
                case LibraryStep.Lyrics:
                {
                    var trackIds = await Task.Run(() => Database.Read(db => db.TrackIdsNeedingLyrics()));
                    if (ids is not null) trackIds = trackIds.Where(ids.Contains).ToList();
                    await RunAsync(step, trackIds, remaining, async id =>
                    {
                        if (await Task.Run(() => Database.Read(db => db.FetchTrack(id))) is { } track) await EnsureLyricsAsync(track);
                    }, token);
                    break;
                }
            }
        }
    }

    private async Task RunAsync<T>(LibraryStep step, IReadOnlyList<T> items, IReadOnlyList<LibraryStep> remaining, Func<T, Task> work, CancellationToken token)
    {
        LibraryJob = new LibraryJobProgress(step, 0, items.Count, remaining);
        for (var index = 0; index < items.Count; index++)
        {
            if (token.IsCancellationRequested) return;
            await work(items[index]);
            LibraryJob = LibraryJob! with { Done = index + 1 };
        }
    }

    /// <summary>Looks for an album's cover: Cover Art Archive for its MusicBrainz release, otherwise the iTunes Search API.</summary>
    private async Task FetchCoverAsync(AlbumSummary album)
    {
        var tracks = await Task.Run(() => Database.Read(db => db.TracksOfAlbum(album.AlbumKey)));
        var releaseId = tracks.Select(track => track.MusicBrainzReleaseId).OfType<string>().FirstOrDefault();
        if (releaseId is null && await Task.Run(() => Database.Read(db => db.AlbumInfo(album.AlbumKey))) is { } cached)
            releaseId = AlbumInfo.Decode(cached.Data)?.ReleaseId;
        var release = releaseId is null ? null : new MBRelease { Id = releaseId, Title = album.Title };
        var artist = album.Artist == "Various Artists" ? null : album.Artist;
        if (await Service.CoverAsync(release, album.Title, artist) is { } found && await Task.Run(() => model.Artwork.Store(found.Data)) is { } hash)
            await Task.Run(() => Database.SetFetchedArtwork(hash, tracks.Select(track => track.Id).OfType<long>().ToList()));
    }
}
