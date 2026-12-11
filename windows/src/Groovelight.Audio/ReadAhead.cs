namespace Groovelight.Audio;

/// <summary>
/// Songs read whole into memory before they play, so their decoding never waits on the disk (the Mac's ReadAhead). The
/// next song is read in the background while the current one plays; only the songs playing and next stay in memory.
/// Files too big to hold, and songs started before they could be read (the first of a new queue), play from the disk as
/// before. Off until the app turns it on (Settings, Playback).
/// </summary>
public sealed class ReadAhead
{
    /// <summary>Larger files play from the disk (a long hi-res recording can be over a gigabyte).</summary>
    public const long MaximumFileSize = 400L << 20;

    private abstract record State
    {
        public sealed record Loading(Guid Id, List<Action> Waiting) : State;
        public sealed record Loaded(byte[] Data) : State;
        /// <summary>Played from the disk: too big, missing, or it could not be read.</summary>
        public sealed record FromDisk : State;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, State> states = new(StringComparer.Ordinal);
    private bool enabled;

    /// <summary>Whether songs are read ahead; turning it off frees what is in memory.</summary>
    public bool IsEnabled
    {
        get { lock (gate) return enabled; }
        set
        {
            lock (gate)
            {
                enabled = value;
                if (!enabled) states.Clear();
            }
        }
    }

    /// <summary>The file's contents, when read.</summary>
    public byte[]? Data(string path)
    {
        lock (gate) return states.GetValueOrDefault(path) is State.Loaded loaded ? loaded.Data : null;
    }

    /// <summary>Whether the song can be handed to the engine now: read, or known to play from the disk.</summary>
    public bool IsReady(string path)
    {
        lock (gate) return !enabled || states.GetValueOrDefault(path) is State.Loaded or State.FromDisk;
    }

    /// <summary>
    /// Starts reading <paramref name="path"/> (once); <paramref name="ready"/> runs (on a background thread) when it can be
    /// played, at once when it already can.
    /// </summary>
    public void Load(string path, Action? ready = null)
    {
        var id = Guid.NewGuid();
        bool start;
        lock (gate)
        {
            switch (enabled ? states.GetValueOrDefault(path) : new State.FromDisk())
            {
                case State.Loaded or State.FromDisk:
                    start = false;
                    if (ready is not null) ThreadPool.QueueUserWorkItem(_ => ready());
                    break;
                case State.Loading loading:
                    start = false;
                    if (ready is not null) loading.Waiting.Add(ready);
                    break;
                default:
                    start = true;
                    states[path] = new State.Loading(id, ready is null ? [] : [ready]);
                    break;
            }
        }
        if (!start) return;
        Task.Factory.StartNew(() =>
        {
            var data = Read(path);
            List<Action> waiting;
            lock (gate)
            {
                // Dropped while it was read (no longer current or next): forget it.
                if (states.GetValueOrDefault(path) is not State.Loading loading || loading.Id != id) return;
                states[path] = data is null ? new State.FromDisk() : new State.Loaded(data);
                waiting = loading.Waiting;
            }
            foreach (var action in waiting) action();
        }, TaskCreationOptions.LongRunning);
    }

    /// <summary>Keeps only these files in memory (the songs playing and next); the others are dropped.</summary>
    public void Keep(IReadOnlyCollection<string> paths)
    {
        lock (gate)
        {
            foreach (var path in states.Keys.Where(path => !paths.Contains(path)).ToList()) states.Remove(path);
        }
    }

    private static byte[]? Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaximumFileSize) return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
