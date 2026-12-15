using System.Globalization;
using System.Text.Json;
using Groovelight.Core;
using Groovelight.Core.Library;
using Groovelight.Support;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Groovelight.Model;

/// <summary>
/// Backups of the library data that is not in the music files, restores (relinking the music folders), and automatic
/// backups (the Mac's BackupManager): to a chosen folder (a NAS share, another disk; in its <c>Data</c> folder) or to the
/// app's own Backups folder, by default at night. With a chosen folder, the music library can be mirrored there too (in its
/// <c>Music</c> folder, see <see cref="LibraryMirror"/>), and Groovelight can connect to the NAS with a login of its own.
/// A backup is a folder in the Mac's format, so either computer restores it.
/// </summary>
public sealed class BackupManager : Observable
{
    public const string AutomaticKey = "backup.automatic", FrequencyKey = "backup.frequency", KeepKey = "backup.keep", FolderKey = "backup.folderPath",
        LastBackupKey = "backup.lastDate", WindowKey = "backup.window", OnlyOnPowerKey = "backup.onlyOnPower", LastErrorKey = "backup.lastError",
        LastAttemptKey = "backup.lastAttempt", FailuresKey = "backup.failures", ServerKey = "backup.server", UserKey = "backup.user",
        MirrorKey = "backup.mirror.enabled", MirrorExcludedKey = "backup.mirror.excluded", KeepRemovedDaysKey = "backup.mirror.keepRemovedDays",
        MirrorReportKey = "backup.mirror.lastReport", MirrorConfirmedKey = "backup.mirror.confirmed";

    /// <summary>Preferences that travel with a backup (machine specific ones, like the backup folder, stay behind).</summary>
    public static readonly IReadOnlyList<string> PreferencePrefixes =
        ["eq.", "metadata.", "visualizer.", "albums.", "shelf.", "devices.", "player.", "appearance.", "shortcuts.", "lastfm."];

    public const string Unreachable = "Not reachable. Is the NAS or disk on, and its shared folder available?";
    private const string NotWritable = "Groovelight cannot write to this folder. Check its permissions on the NAS.";

    /// <summary>The chosen folder, as last checked.</summary>
    public abstract record DestinationStatus
    {
        /// <summary>None chosen: backups stay in Groovelight's data.</summary>
        public sealed record NotChosen : DestinationStatus;
        public sealed record Checking : DestinationStatus;
        public sealed record Ready(string Path, long? Available) : DestinationStatus;
        public sealed record Unavailable(string Reason) : DestinationStatus;
    }

    private readonly AppModel model;
    private Preferences Preferences => model.Preferences;
    private bool isWorking;
    private string work = "backing up";
    private DateTime? lastBackup;
    private string? lastError;
    private DateTime? lastAttempt;
    private DestinationStatus status = new DestinationStatus.NotChosen();
    private (int Done, int Total)? dataProgress;
    private string? mirrorActivity;
    private double? mirrorFraction;
    private LibraryMirror.Report? mirrorReport;
    private bool runsWhenClosed;
    private CancellationTokenSource? mirrorCancellation;
    private List<LibraryRoot> foldersToLocate = [];

    /// <summary>Opened by the scheduled task for a backup: quits when done, unless the user came.</summary>
    public bool LaunchedForBackup { get; set; }

    /// <summary>A backup, restore or copy finished (Quit When Done waits for it).</summary>
    public event Action? WorkFinished;

    public BackupManager(AppModel model)
    {
        this.model = model;
        Preferences.Register(new Dictionary<string, object?>
        {
            [AutomaticKey] = true, [FrequencyKey] = "weekly", [KeepKey] = 5L, [WindowKey] = "night", [OnlyOnPowerKey] = false,
            [MirrorKey] = false, [KeepRemovedDaysKey] = 30L,
        });
        lastBackup = Preferences.Date(LastBackupKey);
        lastError = Preferences.String(LastErrorKey);
        lastAttempt = Preferences.Date(LastAttemptKey);
        if (Preferences.String(MirrorReportKey) is { Length: > 0 } json)
        {
            try { mirrorReport = JsonSerializer.Deserialize<LibraryMirror.Report>(json, LibraryMirror.Json); }
            catch (JsonException) { }
        }
        if (HasChosenFolder) status = new DestinationStatus.Checking();
        _ = Task.Run(() => BackupTask.Exists).ContinueWith(task => model.Queue.TryEnqueue(() => RunsWhenClosed = task.Result), TaskScheduler.Default);
        // Every 15 minutes, and a minute after launch (a scheduled launch asks itself, see ScheduledRunAsync): a backup runs
        // when one is due (see BackupSchedule).
        var timer = model.Queue.CreateTimer();
        timer.Interval = TimeSpan.FromMinutes(15);
        timer.Tick += (_, _) => _ = BackUpIfDueAsync();
        timer.Start();
        var first = model.Queue.CreateTimer();
        first.Interval = TimeSpan.FromSeconds(60);
        first.IsRepeating = false;
        first.Tick += (_, _) => { if (!LaunchedForBackup) _ = BackUpIfDueAsync(); };
        first.Start();
        if (HasChosenFolder) _ = CheckDestinationAsync();
        WriteNextBackup();
    }

    public bool IsWorking
    {
        get => isWorking;
        private set
        {
            if (!Set(ref isWorking, value) || value) return;
            WorkFinished?.Invoke();
        }
    }

    /// <summary>What it is doing while it works ("backing up"), for the question on quitting.</summary>
    public string Work => work;
    public DateTime? LastBackup { get => lastBackup; private set => Set(ref lastBackup, value); }
    /// <summary>Why the last automatic backup failed (null once one succeeds).</summary>
    public string? LastError { get => lastError; private set => Set(ref lastError, value); }
    public DateTime? LastAttempt { get => lastAttempt; private set => Set(ref lastAttempt, value); }
    public DestinationStatus Status { get => status; private set => Set(ref status, value); }
    /// <summary>How far the data backup's copy to the chosen folder is (files written, of all), while it runs.</summary>
    public (int Done, int Total)? DataProgress { get => dataProgress; private set => Set(ref dataProgress, value); }
    /// <summary>What the music mirror is doing now ("Copying 120 of 3,400 files"), and how far along (0 to 1).</summary>
    public string? MirrorActivity { get => mirrorActivity; private set => Set(ref mirrorActivity, value); }
    public double? MirrorFraction { get => mirrorFraction; private set => Set(ref mirrorFraction, value); }
    public LibraryMirror.Report? MirrorReport { get => mirrorReport; private set => Set(ref mirrorReport, value); }
    /// <summary>Whether backups also run while Groovelight is closed (the scheduled task).</summary>
    public bool RunsWhenClosed { get => runsWhenClosed; private set => Set(ref runsWhenClosed, value); }
    /// <summary>Library folders that could not be opened after a restore: the user locates them again.</summary>
    public List<LibraryRoot> FoldersToLocate { get => foldersToLocate; set => Set(ref foldersToLocate, value); }

    public static string FileName(DateTime date) => BackupDestination.FileName(date);

    private static string AppVersion => typeof(BackupManager).Assembly.GetName().Version?.ToString(3) ?? "0";

    private byte[] ExportedPreferences() => PropertyList.Write(Preferences.Export(PreferencePrefixes));

    // MARK: Backing up

    /// <summary>Asks where to put a backup (a folder: the backup is a folder in it) and makes it.</summary>
    public async void ChooseAndBackUp()
    {
        if (await Pickers.FolderAsync("Back Up Here") is not { } folder) return;
        await BackUpAsync(Path.Combine(folder, FileName(DateTime.Now)), isAutomatic: false);
    }

    public async Task<bool> BackUpAsync(string path, bool isAutomatic)
    {
        if (IsWorking) return false;
        work = "backing up";
        IsWorking = true;
        try
        {
            var preferences = ExportedPreferences();
            await Task.Run(() => LibraryBackup.Write(model.Database, model.Artwork.Directory, preferences, AppVersion, path));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!isAutomatic) model.ErrorMessage = $"The backup failed: {error.Message}";
            return false;
        }
        finally
        {
            IsWorking = false;
        }
    }

    private void Succeeded()
    {
        LastBackup = DateTime.UtcNow;
        LastError = null;
        Preferences.Set(LastBackupKey, LastBackup);
        Preferences.Remove(LastErrorKey);
        Preferences.Remove(FailuresKey);
        WriteNextBackup();
    }

    private void Failed(string message)
    {
        LastError = message;
        Preferences.Set(LastErrorKey, message);
        Preferences.Set(FailuresKey, Preferences.Integer(FailuresKey) + 1);
    }

    // MARK: The backup folder

    public bool HasChosenFolder => Preferences.String(FolderKey) is { Length: > 0 };

    public string? ChosenFolder => Preferences.String(FolderKey) is { Length: > 0 } folder ? folder : null;

    public string DefaultFolder => Path.Combine(model.DataDirectory, "Backups");

    /// <summary>Where automatic backups go: the chosen folder, or the app's own Backups folder.</summary>
    public string AutomaticFolder => ChosenFolder ?? DefaultFolder;

    public async void ChooseAutomaticFolder()
    {
        if (await Pickers.FolderAsync("Choose") is { } folder) UseFolder(folder);
    }

    /// <summary>
    /// Makes <paramref name="folder"/> the backup folder. On a NAS share (a \\host\share path or a mapped drive), the share is
    /// kept for connecting with a login of Groovelight's own.
    /// </summary>
    public void UseFolder(string folder)
    {
        if (!string.Equals(Path.TrimEndingDirectorySeparator(ChosenFolder ?? ""), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
            ForgetLastBackups();
        Preferences.Set(FolderKey, folder);
        if (NasConnection.ShareOf(folder) is { } share) Preferences.Set(ServerKey, share);
        else Preferences.Remove(ServerKey);
        // Another destination: what this computer knew was copied is about the old one (the new one's own manifest is used).
        TryDelete(MirrorState);
        OnPropertyChanged(nameof(AutomaticFolder));
        _ = CheckDestinationAsync();
    }

    /// <summary>Back to backing up inside Groovelight's data.</summary>
    public void ForgetAutomaticFolder()
    {
        Preferences.Remove(FolderKey);
        Preferences.Remove(ServerKey);
        TryDelete(MirrorState);
        ForgetLastBackups();
        Status = new DestinationStatus.NotChosen();
        OnPropertyChanged(nameof(AutomaticFolder));
    }

    /// <summary>Another destination: the last backups were made elsewhere (the new folder's own are recognized, see <see cref="RecognizeBackupsAsync"/>).</summary>
    private void ForgetLastBackups()
    {
        LastBackup = null;
        Preferences.Remove(LastBackupKey);
        MirrorReport = null;
        Preferences.Remove(MirrorReportKey);
        WriteNextBackup();
    }

    /// <summary>
    /// The backups already in the chosen folder (a library restored, or pointed at a folder used before): the newest data
    /// backup counts as the last one when this computer knows of none, and the music mirror's manifest tells what is in it.
    /// </summary>
    private async Task RecognizeBackupsAsync(BackupDestination destination)
    {
        var needsDate = LastBackup is null;
        var needsMusic = MirrorReport is null;
        if (!needsDate && !needsMusic) return;
        var (date, report) = await Task.Run(() => (needsDate ? destination.NewestBackupDate : null, needsMusic ? LibraryMirror.Existing(destination.Path) : null));
        if (date is { } found && LastBackup is null)
        {
            LastBackup = found;
            Preferences.Set(LastBackupKey, found);
            WriteNextBackup();
        }
        if (report is not null && MirrorReport is null)
        {
            MirrorReport = report;
            Preferences.Set(MirrorReportKey, JsonSerializer.Serialize(report, LibraryMirror.Json));
        }
    }

    // MARK: The NAS login

    /// <summary>The share Groovelight connects to (\\host\share), when the backup folder is on one.</summary>
    public string? Server => Preferences.String(ServerKey) is { Length: > 0 } server ? server : null;
    public string LoginUser => Preferences.String(UserKey) ?? "";
    public bool HasLogin => Server is { } server && LoginUser.Length > 0 && NasConnection.Password(LoginUser, server) is not null;

    /// <summary>Saves the login (the password in Credential Manager; an empty one keeps the saved one), then connects to check it.</summary>
    public async Task SaveLoginAsync(string text, string user, string password)
    {
        if (NasConnection.ShareFromText(text) is not { } share)
        {
            Status = new DestinationStatus.Unavailable(@"Type the NAS's shared folder as \\nas.local\Backups.");
            return;
        }
        // Another share or user: the old password goes (the same one, typed another way, keeps it).
        if (Server is { } old && LoginUser.Length > 0 && (!string.Equals(old, share, StringComparison.OrdinalIgnoreCase) || LoginUser != user))
            NasConnection.SavePassword(null, LoginUser, old);
        Preferences.Set(ServerKey, share);
        Preferences.Set(UserKey, user.Trim());
        try
        {
            if (password.Length > 0) NasConnection.SavePassword(password, user.Trim(), share);
        }
        catch (IOException error)
        {
            Status = new DestinationStatus.Unavailable(error.Message);
            return;
        }
        await CheckDestinationAsync();
    }

    public void ForgetLogin()
    {
        if (Server is { } server && LoginUser.Length > 0) NasConnection.SavePassword(null, LoginUser, server);
        Preferences.Remove(UserKey);
        OnPropertyChanged(nameof(HasLogin));
    }

    /// <summary>
    /// The chosen folder, reachable: connects to the NAS first (with Groovelight's login, when there is one). Throws why it
    /// could not be reached.
    /// </summary>
    private async Task<string> ResolveFolderAsync()
    {
        if (ChosenFolder is not { } folder) throw new IOException(Unreachable);
        var server = Server;
        var user = LoginUser;
        await Task.Run(() =>
        {
            if (server is not null && user.Length > 0 && NasConnection.Password(user, server) is { } password)
                NasConnection.Connect(new NasConnection.Login(server, user, password));
            if (!Directory.Exists(folder)) throw new IOException(Unreachable);
        });
        return folder;
    }

    /// <summary>Checks the chosen folder (for Settings): there, writable, and the space left.</summary>
    public async Task CheckDestinationAsync()
    {
        if (!HasChosenFolder)
        {
            Status = new DestinationStatus.NotChosen();
            return;
        }
        Status = new DestinationStatus.Checking();
        try
        {
            var folder = await ResolveFolderAsync();
            var destination = new BackupDestination(folder);
            Status = await Task.Run(() => destination.IsWritable
                ? (DestinationStatus)new DestinationStatus.Ready(DisplayName(folder), destination.AvailableCapacity)
                : new DestinationStatus.Unavailable(NotWritable));
            if (Status is DestinationStatus.Ready && !IsWorking) await RecognizeBackupsAsync(destination);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure)
        {
            Status = new DestinationStatus.Unavailable(error.Message);
        }
    }

    /// <summary>"Groovelight on Backups" (a folder on a NAS share), or the folder's path.</summary>
    public static string DisplayName(string folder)
    {
        if (NasConnection.ShareOf(folder) is not { } share) return folder;
        var shareName = share.Split('\\', StringSplitOptions.RemoveEmptyEntries).Last();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return string.Equals(Path.TrimEndingDirectorySeparator(folder), share, StringComparison.OrdinalIgnoreCase) || name.Length == 0 ? shareName : $"{name} on {shareName}";
    }

    /// <summary>Shows the chosen folder in File Explorer.</summary>
    public void ShowDestination()
    {
        if (ChosenFolder is { } folder && Directory.Exists(folder))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
    }

    // MARK: Automatic backups

    public BackupSchedule Schedule => new(Preferences.String(FrequencyKey) == "daily" ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7),
                                          BackupSchedule.ParseWindow(Preferences.String(WindowKey)));

    /// <summary>When the next automatic backup is due (null: now, or automatic backups are off). Local time.</summary>
    public DateTime? NextBackup => Preferences.Bool(AutomaticKey) && LastBackup is { } last ? Schedule.NextRun(last.ToLocalTime()) : null;

    public bool IsDue => Preferences.Bool(AutomaticKey) && Schedule.IsDue(LastBackup?.ToLocalTime(), DateTime.Now)
                         && (!Preferences.Bool(OnlyOnPowerKey) || IsOnPower);

    /// <summary>Settings changed what is due: the scheduled task's note of the next backup follows.</summary>
    public void WriteNextBackup() => BackupTask.WriteNextBackup(model.DataDirectory, NextBackup);

    public async Task BackUpIfDueAsync()
    {
        if (IsWorking || !IsDue) return;
        await BackUpAutomaticallyAsync();
    }

    public bool MirrorsMusic => HasChosenFolder && Preferences.Bool(MirrorKey);

    /// <summary>
    /// An automatic backup now (also Back Up Now): the data to the chosen folder (or inside Groovelight's data), then the
    /// music mirror when it is on. Returns whether the data backup was made.
    /// </summary>
    public async Task<bool> BackUpAutomaticallyAsync(bool includeMusic = true)
    {
        if (IsWorking) return false;
        work = "backing up";
        IsWorking = true;
        LastAttempt = DateTime.UtcNow;
        Preferences.Set(LastAttemptKey, LastAttempt);
        var keep = Math.Max(1, (int)Preferences.Integer(KeepKey, 5));
        try
        {
            var preferences = ExportedPreferences();
            if (HasChosenFolder)
            {
                string folder;
                try
                {
                    folder = await ResolveFolderAsync();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure)
                {
                    Status = new DestinationStatus.Unavailable(error.Message);
                    Failed(error is NasConnection.Failure ? error.Message : "The backup folder was not reachable");
                    return false;
                }
                var destination = new BackupDestination(folder);
                if (!await Task.Run(() => destination.IsWritable))
                {
                    Status = new DestinationStatus.Unavailable(NotWritable);
                    Failed("The backup folder could not be written to");
                    return false;
                }
                DataProgress = (0, 0);
                try
                {
                    await Task.Run(() => destination.BackUp(DateTime.Now, keep, partial =>
                        LibraryBackup.Write(model.Database, model.Artwork.Directory, preferences, AppVersion, partial, destination.SharedArtwork,
                            (done, total) => model.Queue.TryEnqueue(() => { if (DataProgress is not null) DataProgress = (done, total); }))));
                }
                finally
                {
                    DataProgress = null;
                }
                Status = new DestinationStatus.Ready(DisplayName(folder), destination.AvailableCapacity);
                if (includeMusic && MirrorsMusic)
                {
                    try
                    {
                        await MirrorAsync(folder);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stopped by the user: what was copied is kept, the next run goes on.
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or LibraryMirror.MirrorException)
                    {
                        Succeeded();
                        Failed($"Music: {error.Message}");
                        return true;
                    }
                    Status = new DestinationStatus.Ready(DisplayName(folder), destination.AvailableCapacity);
                }
            }
            else
            {
                var folder = DefaultFolder;
                Directory.CreateDirectory(folder);
                await Task.Run(() => LibraryBackup.Write(model.Database, model.Artwork.Directory, preferences, AppVersion, Path.Combine(folder, FileName(DateTime.Now))));
                BackupDestination.Prune(folder, keep);
            }
            Succeeded();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException)
        {
            Failed(error.Message);
            return false;
        }
        finally
        {
            IsWorking = false;
        }
    }

    /// <summary>Whether the PC runs on its power adapter (or has no battery).</summary>
    public static bool IsOnPower
    {
        get
        {
            try
            {
                return Windows.System.Power.PowerManager.BatteryStatus == Windows.System.Power.BatteryStatus.NotPresent
                       || Windows.System.Power.PowerManager.PowerSupplyStatus != Windows.System.Power.PowerSupplyStatus.NotPresent;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    // MARK: The music mirror

    /// <summary>This computer's record of what is on the mirror (a copy is on the NAS).</summary>
    public string MirrorState => Path.Combine(model.DataDirectory, "Mirror.json");

    public List<LibraryRoot> LibraryFolders() => model.Database.Read(db => db.Roots());

    public bool IsMirrored(string path) => !Preferences.Strings(MirrorExcludedKey).Contains(path);

    public void SetMirrored(string path, bool on)
    {
        var excluded = Preferences.Strings(MirrorExcludedKey).ToHashSet();
        if (on) excluded.Remove(path);
        else excluded.Add(path);
        Preferences.Set(MirrorExcludedKey, excluded.Order(StringComparer.Ordinal).Cast<object?>().ToList());
    }

    /// <summary>Mirrors the library folders into <paramref name="folder"/>'s Music folder.</summary>
    private async Task MirrorAsync(string folder)
    {
        var sources = new Dictionary<string, string?>();
        foreach (var root in LibraryFolders().Where(root => IsMirrored(root.Path)))
            sources[root.Path] = !model.UnavailableFolders.Contains(root.Path) && Directory.Exists(root.Path) ? root.Path : null;
        var days = (int)Preferences.Integer(KeepRemovedDaysKey, 30);
        var options = new LibraryMirror.Options
        {
            KeepRemovedDays = days > 0 ? days : null, Confirmed = Preferences.Strings(MirrorConfirmedKey).ToHashSet(),
            Concurrency = IsOnPower ? 2 : 1,
        };
        var state = MirrorState;
        MirrorActivity = "Looking for changes";
        MirrorFraction = null;
        mirrorCancellation = new CancellationTokenSource();
        try
        {
            var token = mirrorCancellation.Token;
            var report = await Task.Run(() => LibraryMirror.RunAsync(sources, folder, state, options, progress: phase => model.Queue.TryEnqueue(() => Show(phase)), token: token), token);
            Preferences.Remove(MirrorConfirmedKey);
            MirrorReport = report;
            Preferences.Set(MirrorReportKey, JsonSerializer.Serialize(report, LibraryMirror.Json));
        }
        finally
        {
            mirrorCancellation = null;
            MirrorActivity = null;
            MirrorFraction = null;
        }
    }

    private void Show(LibraryMirror.Phase phase)
    {
        if (mirrorCancellation is null) return;
        (MirrorActivity, MirrorFraction) = phase switch
        {
            LibraryMirror.Phase.Moving moving => ($"Moving renamed files, {moving.Done} of {moving.Total}", moving.Total > 0 ? (double)moving.Done / moving.Total : (double?)null),
            LibraryMirror.Phase.Copying copying => ($"Copying {copying.Done:N0} of {copying.Total:N0} files ({LibraryMirror.Bytes(copying.TotalBytes)})",
                                                    copying.TotalBytes > 0 ? (double)copying.Bytes / copying.TotalBytes : null),
            LibraryMirror.Phase.Checking checking => ($"Checking copies, {checking.Done} of {checking.Total}", checking.Total > 0 ? (double)checking.Done / checking.Total : null),
            LibraryMirror.Phase.Cleaning => ("Cleaning up", null),
            _ => ("Looking for changes", null),
        };
    }

    public void StopMirror() => mirrorCancellation?.Cancel();

    /// <summary>Mirrors the folders that lost many files anyway, now.</summary>
    public void ConfirmMirror()
    {
        if (MirrorReport?.NeedsConfirmation is not { Count: > 0 } drops) return;
        Preferences.Set(MirrorConfirmedKey, drops.Select(drop => (object?)drop.Folder).ToList());
        _ = BackUpAutomaticallyAsync();
    }

    // MARK: While Groovelight is closed

    /// <summary>Adds (or removes) the scheduled task that opens Groovelight at night for a backup that is due.</summary>
    public async Task SetRunsWhenClosedAsync(bool on)
    {
        try
        {
            var app = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Groovelight.exe");
            await Task.Run(() => { if (on) BackupTask.Register(app); else BackupTask.Remove(); });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            model.ErrorMessage = $"Could not {(on ? "turn on" : "turn off")} backups while Groovelight is closed: {error.Message}";
        }
        RunsWhenClosed = await Task.Run(() => BackupTask.Exists);
        WriteNextBackup();
    }

    /// <summary>
    /// The scheduled task's request (a launch with --scheduled-backup, or one handed to the running app): a backup if one is
    /// due, then quitting when the app was opened only for it and the user did not come.
    /// </summary>
    public async Task ScheduledRunAsync()
    {
        await BackUpIfDueAsync();
        if (!LaunchedForBackup) return;
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (MainWindow.Current is { WasShown: false } window) window.Close();
    }

    // MARK: Restoring

    public async void ChooseAndRestore()
    {
        if (await Pickers.FolderAsync("Restore") is not { } path) return;
        try
        {
            var manifest = LibraryBackup.ReadManifest(path);
            if (!await ConfirmRestoreAsync(manifest)) return;
            await RestoreAsync(path);
        }
        catch (LibraryBackup.BackupException error)
        {
            model.ErrorMessage = error.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            model.ErrorMessage = error.Message;
        }
    }

    private static async Task<bool> ConfirmRestoreAsync(LibraryBackup.Manifest manifest)
    {
        var made = manifest.CreatedAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
        var message = $"Backup from {made}{(manifest.ComputerName is { } computer ? $" on {computer}" : "")}: {manifest.TrackCount} songs, " +
                      $"{manifest.PlaylistCount} playlists, {manifest.LovedCount} loved songs, {manifest.PlayCount} plays.\n\n" +
                      "Your current playlists, play counts, metadata fixes and settings are replaced. Your music files are not touched.";
        return await Ui.Confirm(MainWindow.Current.RootXamlRoot, "Restore the library from this backup?", message, "Restore");
    }

    /// <summary>Restores a backup. Its covers come from beside it when it keeps them there (on a NAS), connecting first.</summary>
    public async Task RestoreAsync(string path)
    {
        if (IsWorking) return;
        if (HasChosenFolder && path.StartsWith(ChosenFolder!, StringComparison.OrdinalIgnoreCase))
        {
            try { await ResolveFolderAsync(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure) { }
        }
        work = "restoring the library";
        IsWorking = true;
        try
        {
            model.Player.Stop();
            model.ReplacePath([]);
            model.Selection = SidebarItem.Albums;
            var plist = await Task.Run(() => LibraryBackup.Restore(path, model.Database, model.Artwork.Directory));
            if (plist is not null && PropertyList.Parse(plist) is Dictionary<string, object?> preferences)
                Preferences.Import(preferences, PreferencePrefixes);
            model.Equalizer.Reload();
            MainWindow.Current.UpdateTheme();
            model.Shortcuts.Load();
            PlaybackPrefs.Apply(Preferences, model.Player);
            FoldersToLocate = await model.ReopenLibraryAfterRestoreAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or LibraryBackup.BackupException)
        {
            model.ErrorMessage = $"The restore failed: {error.Message}";
        }
        finally
        {
            IsWorking = false;
        }
    }

    /// <summary>Asks for a library folder again (after restoring on another computer) and points its songs there.</summary>
    public async Task LocateAsync(LibraryRoot root)
    {
        if (await Pickers.FolderAsync("Use This Folder") is not { } folder) return;
        await RelocateAsync(root, Path.GetFullPath(folder));
    }

    private async Task<bool> RelocateAsync(LibraryRoot root, string folder)
    {
        if (root.Id is not { } id) return false;
        try
        {
            model.Database.RelocateRoot(id, folder);
            RootMoved(root.Path, folder);
            FoldersToLocate = FoldersToLocate.Where(item => item.Id != id).ToList();
            model.UnavailableFolders.Remove(root.Path);
            await model.Sync.FoldersChangedAsync();
            model.RescanAll();
            return true;
        }
        catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            model.ErrorMessage = $"Could not use that folder: {error.Message}";
            return false;
        }
    }

    /// <summary>After restoring on another computer: the music folders to locate again (or to play from their NAS copy).</summary>
    public async Task ShowLocateFoldersAsync(XamlRoot root)
    {
        if (FoldersToLocate.Count == 0) return;
        var mirrored = await MirroredFoldersAsync();
        var list = Ui.Column(0);
        var dialog = new ContentDialog { XamlRoot = root, Title = "Locate Your Music Folders", CloseButtonText = "Later" };
        void Build()
        {
            list.Children.Clear();
            foreach (var folder in FoldersToLocate)
            {
                var row = Ui.Grid("auto,*,auto");
                row.ColumnSpacing = 10;
                row.Padding = new Thickness(0, 8, 0, 8);
                row.Children.Add(Ui.Icon(Glyphs.Folder, 16, "SecondaryIcon"));
                row.Children.Add(Ui.Column(1, Ui.Text(Path.GetFileName(folder.Path.TrimEnd('/', '\\')), "StrongText", 13), Ui.Text(folder.Path, "CaptionText")).At(1));
                var target = folder;
                var buttons = Ui.Row(8);
                if (mirrored.FirstOrDefault(copy => copy.Path == folder.Path) is { } copy)
                    buttons.Children.Add(Ui.Button("Use NAS Copy", async () => { await UseMirrorAsync(copy); Build(); if (FoldersToLocate.Count == 0) dialog.Hide(); }));
                buttons.Children.Add(Ui.Button("Locate…", async () => { await LocateAsync(target); Build(); if (FoldersToLocate.Count == 0) dialog.Hide(); }));
                row.Children.Add(buttons.At(2));
                list.Children.Add(row);
                list.Children.Add(Ui.Separator());
            }
        }
        Build();
        var content = Ui.Column(14,
            Ui.Text("The backup was restored. Point Groovelight at each of these folders on this computer (it can have a different name or location). Play counts, playlists and fixes reconnect to the songs.", "WrappingSecondaryText"),
            list,
            Ui.Text("Folders left out keep their songs' history until they are located (Settings, Library).", "SmallText").With(t => t.TextWrapping = TextWrapping.Wrap));
        content.Width = 560;
        dialog.Content = content;
        await ContentDialogs.ShowAsync(dialog);
    }

    // MARK: Restoring music from the mirror

    /// <summary>A library folder copied to the mirror: its path on this computer (as when mirrored) and its folder in Music.</summary>
    public sealed record MirroredFolder(string Path, string Name, int Files, long Bytes, string Folder);

    /// <summary>The mirror's manifest: this computer's, else the one on the NAS (a new computer). Connects to the backup folder.</summary>
    private async Task<(string Destination, LibraryMirror.Manifest Manifest)> MirrorManifestAsync()
    {
        var destination = await ResolveFolderAsync();
        var remote = Path.Combine(destination, LibraryMirror.FolderName, LibraryMirror.ManifestName);
        var state = MirrorState;
        var manifest = await Task.Run(() => LibraryMirror.Manifest.Load(state) ?? LibraryMirror.Manifest.Load(remote))
                       ?? throw new IOException("There is no music backup in the backup folder yet.");
        return (destination, manifest);
    }

    public async Task<List<MirroredFolder>> MirroredFoldersAsync()
    {
        try
        {
            var (destination, manifest) = await MirrorManifestAsync();
            var music = Path.Combine(destination, LibraryMirror.FolderName);
            return manifest.Roots.Select(pair =>
            {
                var files = manifest.Files.Where(file => file.Key.StartsWith(pair.Value + "/", StringComparison.Ordinal)).ToList();
                return new MirroredFolder(pair.Key, pair.Value, files.Count, files.Sum(file => file.Value.Size), Path.Combine(music, pair.Value));
            }).Where(folder => folder.Files > 0).OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure)
        {
            return [];
        }
    }

    /// <summary>Files set aside in the mirror's <c>.Removed</c> (gone from the library), newest first.</summary>
    public async Task<List<LibraryMirror.RemovedFile>> RemovedFilesAsync()
    {
        try
        {
            var destination = await ResolveFolderAsync();
            return await Task.Run(() => LibraryMirror.RemovedFiles(destination));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure)
        {
            return [];
        }
    }

    /// <summary>Puts files from <c>.Removed</c> back where they were in their library folder. Returns a summary.</summary>
    public async Task<string> PutBackAsync(IReadOnlyList<LibraryMirror.RemovedFile> files)
    {
        if (IsWorking) return "Groovelight is busy with a backup. Try again when it is done.";
        LibraryMirror.Manifest manifest;
        try { (_, manifest) = await MirrorManifestAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure) { return "The backup folder is not reachable."; }
        var byName = manifest.Roots.GroupBy(pair => pair.Value).ToDictionary(group => group.Key, group => group.First().Key);
        var pairs = new List<(string From, string To)>();
        foreach (var file in files)
        {
            var slash = file.Key.IndexOf('/');
            if (slash <= 0 || !byName.TryGetValue(file.Key[..slash], out var root) || model.UnavailableFolders.Contains(root)) continue;
            pairs.Add((file.Path, Path.Combine(root, file.Key[(slash + 1)..].Replace('/', Path.DirectorySeparatorChar))));
        }
        var result = await CopyingBackAsync(pairs);
        model.RescanAll();
        return Summary(result, files.Count);
    }

    /// <summary>Plays a library folder from its copy on the NAS (its own drive lost or away): the folder's songs point at the mirror.</summary>
    public async Task UseMirrorAsync(MirroredFolder folder)
    {
        if (LibraryFolders().FirstOrDefault(root => root.Path == folder.Path) is not { } root)
        {
            model.ErrorMessage = $"{folder.Path} is not a library folder anymore.";
            return;
        }
        await RelocateAsync(root, folder.Folder);
    }

    /// <summary>Copies a mirrored library folder back to a folder the user chooses (a new drive), then points the library folder there.</summary>
    public async Task CopyBackAsync(MirroredFolder folder)
    {
        if (await Pickers.FolderAsync("Copy Here") is not { } parent) return;
        (string Destination, LibraryMirror.Manifest Manifest) mirror;
        try { mirror = await MirrorManifestAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NasConnection.Failure)
        {
            model.ErrorMessage = error.Message;
            return;
        }
        var target = Path.Combine(parent, folder.Name);
        var result = await CopyingBackAsync(LibraryMirror.FilesOf(folder.Name, mirror.Destination, mirror.Manifest, target));
        if (result.Errors.Count > 0 && result.Copied == 0)
        {
            model.ErrorMessage = $"Nothing was copied: {result.Errors[0]}";
            return;
        }
        if (LibraryFolders().FirstOrDefault(root => root.Path == folder.Path) is { } root) await RelocateAsync(root, target);
        else model.AddLibraryFolder(target);
        model.RescanAll();
        if (result.Errors.Count > 0) model.ErrorMessage = Summary(result, result.Copied + result.Errors.Count);
    }

    private async Task<(int Copied, List<string> Errors)> CopyingBackAsync(IReadOnlyList<(string From, string To)> files)
    {
        work = "copying music back";
        IsWorking = true;
        MirrorActivity = "Copying back";
        try
        {
            return await LibraryMirror.CopyBackAsync(files, (done, total) => model.Queue.TryEnqueue(() =>
            {
                MirrorActivity = $"Copying back {done:N0} of {total:N0} files";
                MirrorFraction = total > 0 ? (double)done / total : null;
            }));
        }
        finally
        {
            IsWorking = false;
            MirrorActivity = null;
            MirrorFraction = null;
        }
    }

    private static string Summary((int Copied, List<string> Errors) result, int total)
    {
        var copied = $"Put back {result.Copied} of {total} file{(total == 1 ? "" : "s")}.";
        return result.Errors.Count == 0 ? copied : $"{copied} {result.Errors.Count} could not be copied ({result.Errors[0]}).";
    }

    /// <summary>
    /// A library folder moved (located again, played from the NAS, copied back): its copy on the NAS stays its copy, instead
    /// of a new one being made under another name.
    /// </summary>
    public void RootMoved(string old, string now)
    {
        if (old == now || LibraryMirror.Manifest.Load(MirrorState) is not { } manifest || !manifest.Roots.Remove(old, out var name)) return;
        manifest.Roots[now] = name;
        try { manifest.Save(MirrorState); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
