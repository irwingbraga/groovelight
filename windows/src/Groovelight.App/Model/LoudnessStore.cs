using Groovelight.Audio;
using Groovelight.Core.Library;

namespace Groovelight.Model;

/// <summary>
/// Measures the loudness of songs without ReplayGain tags in the background while volume normalization is on, one song
/// at a time, the playing and next songs first (the Mac's LoudnessStore). While music plays only songs already in memory
/// are measured: the rest wait for the music to pause, so the job never competes with playback for the drive.
/// </summary>
public sealed class LoudnessStore : Support.Observable
{
    private int measured, total;
    private bool isRunning;
    public int Measured { get => measured; private set => Set(ref measured, value); }
    public int Total { get => total; private set => Set(ref total, value); }
    public bool IsRunning { get => isRunning; private set => Set(ref isRunning, value); }

    private readonly AppModel model;
    private CancellationTokenSource? job;
    private List<long> priority = [];
    /// <summary>Songs that could not be read this session.</summary>
    private readonly HashSet<long> skipped = [];
    /// <summary>Songs failing in a row after which the job stops for the session.</summary>
    private const int FailureLimit = 8;

    public LoudnessStore(AppModel model)
    {
        this.model = model;
        new Support.Observation<(int, int)>(model.Database, db => db.LoudnessProgress(), value => (Measured, Total) = value);
    }

    private bool IsEnabled => PlaybackPrefs.ParseNormalization(model.Preferences.String(PlaybackPrefs.Normalization)) != VolumeNormalization.Off;

    /// <summary>Starts measuring (normalization on) or stops.</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled) Start();
        else Stop();
    }

    /// <summary>Measures these songs next (the one playing and the one after it).</summary>
    public void Prioritize(IReadOnlyList<long> ids)
    {
        priority = ids.Concat(priority.Where(id => !ids.Contains(id))).ToList();
        if (job is null && IsEnabled) Start();
    }

    /// <summary>Whether music is playing: the backlog is measured only while it is not.</summary>
    private bool IsPlaying => model.Player.State == PlaybackState.Playing;

    /// <summary>How often the backlog checks whether the music has paused.</summary>
    private static readonly TimeSpan PlayingRecheck = TimeSpan.FromSeconds(10);

    private async void Start()
    {
        if (job is not null) return;
        job = new CancellationTokenSource();
        var token = job.Token;
        IsRunning = true;
        var failuresInARow = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wanted = priority;
                priority = [];
                var skip = skipped.ToHashSet();
                var ids = await Task.Run(() => model.Database.Read(db => db.TrackIdsNeedingLoudness(wanted)));
                var fromBacklog = ids.Count == 0;
                if (fromBacklog) ids = await Task.Run(() => model.Database.Read(db => db.TrackIdsNeedingLoudness(10 + skip.Count)));
                ids.RemoveAll(skip.Contains);
                if (ids.Count == 0) break;
                // While music plays the drive is the player's: a song read from it in full competes with the one playing,
                // which then stutters. The backlog waits for the music to pause.
                if (fromBacklog && IsPlaying)
                {
                    await Task.Delay(PlayingRecheck, token);
                    continue;
                }
                foreach (var id in ids)
                {
                    if (token.IsCancellationRequested) break;
                    if (await Task.Run(() => model.Database.Read(db => db.FetchTrack(id))) is not { } track) continue;
                    // The songs playing and next are usually in memory already (the memory buffer).
                    var data = model.Player.ReadAhead.Data(track.FilePath);
                    if (data is null && IsPlaying)
                    {
                        // Measured when it plays again, or with the backlog once the music pauses.
                        if (fromBacklog) break;
                        continue;
                    }
                    using var measuring = CancellationTokenSource.CreateLinkedTokenSource(token);
                    // A song read from the drive is left for later as soon as the music starts.
                    using var watcher = data is null ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
                    if (watcher is not null) _ = WatchPlayback(measuring, watcher.Token);
                    try
                    {
                        // A level, or null for silence: either way it is known now.
                        var loudness = await Task.Run(() => LoudnessMeter.Measure(track.FilePath, track.StartTime, track.EndTime, data,
                                                                                    measuring.Token), measuring.Token);
                        await Task.Run(() => model.Database.SetLoudness(loudness, id));
                        failuresInARow = 0;
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // The music started: the song waits.
                        break;
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        // Unreadable now (an unplugged drive): skipped this session, tried again next time.
                        skipped.Add(id);
                        failuresInARow++;
                    }
                    finally
                    {
                        watcher?.Cancel();
                    }
                    if (priority.Count > 0 || failuresInARow >= FailureLimit) break;
                }
                // Song after song failing: a drive that cannot be read right now; wait for the next session.
                if (failuresInARow >= FailureLimit && priority.Count == 0) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            job = null;
            IsRunning = false;
        }
    }

    /// <summary>Cancels <paramref name="measuring"/> when the music starts, until <paramref name="token"/> ends the watch.</summary>
    private async Task WatchPlayback(CancellationTokenSource measuring, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(250, token);
                if (IsPlaying) { measuring.Cancel(); return; }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
            // The song was measured (or the job stopped) first.
        }
    }

    private void Stop()
    {
        job?.Cancel();
        job = null;
        IsRunning = false;
    }
}
