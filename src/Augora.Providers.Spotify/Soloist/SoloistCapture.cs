using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Augora.Providers.Spotify.Soloist;

/// <summary>
/// Captures the Spotify tracks one account plays into <see cref="TrackBuffer"/>s, through Soloist and the account's
/// PulseAudio pipe sink. The pipe is clocked by its reader: it is read at a little above real time, so a track is
/// captured faster than it plays and the next one can be captured while the current one still plays.
/// </summary>
/// <remarks>
/// Soloist plays one track at a time, so the buffers of the player that uses the account are captured in their order:
/// the track that plays, then the one that follows (queued in Soloist shortly before the end, so it follows without a
/// gap and the audio is cut at the exact length of the track). A player asking for a part that is not captured and that
/// the capture will not reach soon moves the capture there (a seek in Soloist).
/// </remarks>
internal sealed class SoloistCapture : IAsyncDisposable
{
    // The reader clocks Soloist: 1.1 times real time after a short unpaced burst (Music Assistant's tested values; more
    // starves Soloist mid-track, and a larger burst unsettles the start of a track).
    private const double PaceRate = 1.1;
    private const int ReadChunk = 32 * 1024;
    private static readonly TimeSpan PaceBurst = TimeSpan.FromSeconds(1);

    // A read that blocked this long is a gap (Soloist paused): the pace starts over instead of catching up in a burst.
    private static readonly TimeSpan PaceGap = TimeSpan.FromMilliseconds(500);

    // After a pause, how long the audio still in the pipe and the sink is read away.
    private static readonly TimeSpan Drain = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    // The next track is queued in Soloist this close to the end of the current one; earlier, Soloist would crossfade
    // into it when the account has crossfade on in its Spotify settings.
    private static readonly long FeedLead = Pcm.BytesOf(TimeSpan.FromSeconds(8));

    // Silence before the first audio of a track: while Soloist loads it (up to the start event), at most this much
    // after it, and between two tracks that follow each other.
    private static readonly long LoadTrim = Pcm.BytesOf(TimeSpan.FromSeconds(15));
    private static readonly long StartTrim = Pcm.BytesOf(TimeSpan.FromSeconds(1));
    private static readonly long SwitchTrim = Pcm.BytesOf(TimeSpan.FromSeconds(1.5));

    // A track that stops this close to its end ended a moment early: the rest is silence.
    private static readonly long EndSlack = Pcm.BytesOf(TimeSpan.FromSeconds(5));

    // A buffer nobody reads any more is still captured this long (a player that reconnects, or has not asked yet).
    private static readonly TimeSpan IdleGrace = TimeSpan.FromSeconds(30);
    private const int MaxBuffers = 3;

    private readonly SoloistDaemon _daemon;
    private readonly string _fifoPath;
    private readonly string _accountId;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _lock = new();
    private readonly Lock _pcmLock = new();
    private readonly List<TrackBuffer> _order = [];
    private readonly Dictionary<TrackBuffer, SoloistLease> _leases = [];
    private readonly Thread _reader;
    private readonly Task _loop;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private (TrackBuffer Buffer, long Offset)? _demand;

    // Where the audio goes (guarded by _pcmLock): the buffer, the one that takes over at its end, silence to drop first.
    private TrackBuffer? _target;
    private TrackBuffer? _switchTo;
    private long _trim;
    private readonly byte[] _partial = new byte[Pcm.BytesPerFrame];
    private int _partialCount;

    // Soloist as its events tell it.
    private volatile string? _engineUri;
    private volatile string? _queuedUri;
    private volatile bool _pausing;
    private DateTimeOffset? _stoppedAt;
    private (string Uri, TaskCompletionSource Started)? _expected;
    private SoloistLease? _lease;

    public SoloistCapture(SoloistDaemon daemon, string fifoPath, string accountId, ILogger logger, TimeProvider? clock = null)
    {
        _daemon = daemon;
        _fifoPath = fifoPath;
        _accountId = accountId;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _daemon.EventReceived += OnEvent;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"Soloist capture {accountId}" };
        _reader.Start();
        _loop = Task.Run(() => RunAsync(_stopping.Token));
    }

    public SoloistDaemon Daemon => _daemon;

    /// <summary>
    /// The buffer of a track for <paramref name="playerId"/>: the one that is there already (a track played again, or
    /// prepared ahead), or a new one, captured in its turn.
    /// </summary>
    /// <param name="preload">The track follows the one that plays; otherwise it plays now and the others go.</param>
    public TrackBuffer Open(string trackId, TimeSpan duration, string playerId, bool preload, SoloistLease lease)
    {
        TrackBuffer buffer;
        List<TrackBuffer> dropped = [];
        lock (_lock)
        {
            // Another player took the account over: what was captured for the previous one is of no use.
            if (_order.Any(b => b.PlayerId != playerId))
            {
                dropped.AddRange(_order);
                _order.Clear();
            }

            var existing = _order.FirstOrDefault(b => b.TrackId == trackId && b.Error is null && b.Duration == duration);
            buffer = existing ?? new TrackBuffer(trackId, playerId, duration, preload, _clock);
            if (!preload)
            {
                dropped.AddRange(_order.Where(b => b != buffer));
                _order.Clear();
                _order.Add(buffer);
            }
            else
            {
                // A preload that never played is not followed any more (the queue changed): this one follows instead.
                dropped.AddRange(_order.Where(b => b != buffer && b.Preload && b.FirstRead is null));
                _order.RemoveAll(dropped.Contains);
                if (existing is null)
                {
                    _order.Add(buffer);
                }

                while (_order.Count > MaxBuffers)
                {
                    dropped.Add(_order[0]);
                    _order.RemoveAt(0);
                }
            }

            foreach (var old in dropped)
            {
                _leases.Remove(old);
                old.Needed -= OnNeeded;
            }

            _leases[buffer] = lease;
            if (existing is null)
            {
                buffer.Needed += OnNeeded;
            }
        }

        foreach (var old in dropped.Where(b => !b.IsComplete))
        {
            // Its readers stop waiting for audio that will not come.
            old.Fail(new InvalidOperationException("Another track replaced it."));
        }

        _logger.LogInformation("Spotify track {Track} for {Player}: {State}", trackId, playerId,
            buffer.IsComplete ? "already captured" : preload ? "captured after the current one" : "capturing");
        Wake();
        return buffer;
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _daemon.EventReceived -= OnEvent;
        await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        List<TrackBuffer> buffers;
        lock (_lock)
        {
            buffers = [.. _order];
            _order.Clear();
        }

        foreach (var buffer in buffers.Where(b => !b.IsComplete))
        {
            buffer.Fail(new InvalidOperationException("Soloist stopped."));
        }

        EndLease();

        // The reader must be gone before a new capture reads the same pipe: two readers would split the audio. The sink
        // keeps writing (silence when nothing plays), so its read returns and it sees the stop.
        await Task.Run(() => _reader.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
    }

    private void OnNeeded(TrackBuffer buffer, long offset)
    {
        lock (_lock)
        {
            _demand = (buffer, offset);
        }

        Wake();
    }

    private void Wake() => _wake.TrySetResult();

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var wake = Interlocked.Exchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            try
            {
                await StepAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Capturing Spotify for account {Account} failed", _accountId);
                var target = Route(null);
                target?.Fail(ex);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await wake.Task.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await PauseAsync(CancellationToken.None);
    }

    /// <summary>Looks at what is wanted and what Soloist does, and does the next thing: start, seek, queue, finish or stop.</summary>
    private async Task StepAsync(CancellationToken cancellationToken)
    {
        var (job, at) = ChooseJob();
        TrackBuffer? target;
        TrackBuffer? switchTo;
        lock (_pcmLock)
        {
            target = _target;
            switchTo = _switchTo;
        }

        if (job is null)
        {
            if (target is not null || _lease is not null)
            {
                _logger.LogInformation("Nothing more to capture for Spotify account {Account}: Soloist paused", _accountId);
                Route(null);
                await PauseAsync(cancellationToken);
                EndLease();
            }

            return;
        }

        if (target != job)
        {
            await StartAsync(job, at ?? job.NextGap, cancellationToken);
            return;
        }

        if (job.IsBlocked)
        {
            // The end of the track (with nothing queued to follow), or audio captured before.
            var gap = job.NextGap;
            if (gap < job.Length)
            {
                await SeekAsync(job, gap, cancellationToken);
                return;
            }

            _logger.LogInformation("Captured Spotify track {Track} completely", job.TrackId);
            Route(null);
            if (switchTo is null)
            {
                // Nothing follows: stop Soloist before it plays an autoplay track.
                await PauseAsync(cancellationToken);
            }

            return;
        }

        var cursor = job.Cursor;
        if (at is { } needed && (needed < cursor || needed > cursor + Pcm.BytesOf(TimeSpan.FromSeconds(20))))
        {
            await SeekAsync(job, needed, cancellationToken);
            return;
        }

        if (await CheckEngineAsync(job, switchTo, cancellationToken))
        {
            return;
        }

        if (switchTo is null && job.Length - cursor <= FeedLead && _queuedUri is null && FollowerOf(job) is { } next)
        {
            await _daemon.SendAsync("add_to_queue", new Dictionary<string, object?> { ["uri"] = next.Uri }, cancellationToken);
            _queuedUri = next.Uri;
            lock (_pcmLock)
            {
                if (_target == job)
                {
                    _switchTo = next;
                }
            }

            _logger.LogInformation("Spotify track {Next} queued to follow {Track} without a gap", next.TrackId, job.TrackId);
        }
    }

    /// <summary>
    /// Soloist stopped, or went on to a track it was not given (the Spotify app, autoplay): a track at its very end is
    /// complete, otherwise the capture stops and starts again when the track is still wanted.
    /// </summary>
    private async Task<bool> CheckEngineAsync(TrackBuffer job, TrackBuffer? switchTo, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        DateTimeOffset? stoppedAt;
        lock (_pcmLock)
        {
            stoppedAt = _stoppedAt;
        }

        var stopped = stoppedAt is { } since && now - since > TimeSpan.FromSeconds(1);
        var elsewhere = _engineUri is { } uri && uri != job.Uri && uri != switchTo?.Uri && uri != _queuedUri;
        if (!stopped && !elsewhere)
        {
            return false;
        }

        if (job.Length - job.Cursor <= EndSlack)
        {
            _logger.LogInformation("Spotify track {Track} ended {Seconds:0.0} s before its length; the rest is silence", job.TrackId,
                Pcm.TimeOf(job.Length - job.Cursor).TotalSeconds);
            var from = job.Cursor;
            Route(null);
            job.PadToEnd(from);
        }
        else
        {
            _logger.LogWarning("Soloist for account {Account} {What} while capturing {Track}", _accountId,
                stopped ? "stopped" : $"went on to {_engineUri}", job.TrackId);
            Route(null);
            await PauseAsync(cancellationToken);
        }

        return true;
    }

    /// <summary>Starts <paramref name="job"/> in Soloist and captures it from <paramref name="offset"/>.</summary>
    private async Task StartAsync(TrackBuffer job, long offset, CancellationToken cancellationToken)
    {
        bool engineRuns;
        lock (_pcmLock)
        {
            engineRuns = _stoppedAt is null;
        }

        if (_engineUri == job.Uri && engineRuns && offset > 0)
        {
            await SeekAsync(job, offset, cancellationToken);
            return;
        }

        Route(null);
        if (!TakeLease(job))
        {
            return;
        }

        _logger.LogInformation("Soloist starts Spotify track {Track} at {Position}", job.TrackId, Pcm.TimeOf(offset));
        var watch = Stopwatch.StartNew();
        await PauseAsync(cancellationToken);
        if (_queuedUri is not null)
        {
            // Soloist still has a track queued that will not follow now: skip onto it to take it out of its queue.
            await _daemon.SendAsync("skip_next", null, cancellationToken);
            _queuedUri = null;
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
            await PauseAsync(cancellationToken);
        }

        await Task.Delay(Drain, cancellationToken);
        // The capture must not depend on a volume someone set in the Spotify app.
        await _daemon.SendAsync("set_volume", new Dictionary<string, object?> { ["volume"] = 100 }, cancellationToken);
        var started = Expect(job.Uri);
        await _daemon.SendAsync("play", new Dictionary<string, object?> { ["uri"] = job.Uri }, cancellationToken);
        if (offset == 0)
        {
            // Everything until the track's first audio is silence: dropped.
            Route(job, 0, LoadTrim);
        }

        if (!await WaitStartedAsync(job, started, cancellationToken))
        {
            return;
        }

        if (offset == 0)
        {
            lock (_pcmLock)
            {
                _trim = Math.Min(_trim, StartTrim);
            }
        }
        else
        {
            // Soloist starts a track at its beginning: pause, seek and continue from there.
            await PauseAsync(cancellationToken);
            await Task.Delay(Drain, cancellationToken);
            await _daemon.SendAsync("seek", new Dictionary<string, object?> { ["position_ms"] = (long)Pcm.TimeOf(offset).TotalMilliseconds }, cancellationToken);
            Route(job, offset, StartTrim * 2);
            await ResumeAsync(cancellationToken);
        }

        ClearDemand(job, offset);
        _logger.LogInformation("Soloist plays Spotify track {Track} after {Milliseconds} ms", job.TrackId, watch.ElapsedMilliseconds);
    }

    /// <summary>Moves the capture of the track Soloist plays to <paramref name="offset"/>.</summary>
    private async Task SeekAsync(TrackBuffer job, long offset, CancellationToken cancellationToken)
    {
        if (_engineUri != job.Uri)
        {
            await StartAsync(job, offset, cancellationToken);
            return;
        }

        _logger.LogInformation("Soloist seeks Spotify track {Track} to {Position}", job.TrackId, Pcm.TimeOf(offset));
        Route(null);
        await PauseAsync(cancellationToken);
        await Task.Delay(Drain, cancellationToken);
        await _daemon.SendAsync("seek", new Dictionary<string, object?> { ["position_ms"] = (long)Pcm.TimeOf(offset).TotalMilliseconds }, cancellationToken);
        Route(job, offset, StartTrim * 2);
        await ResumeAsync(cancellationToken);
        ClearDemand(job, offset);
    }

    private async Task<bool> WaitStartedAsync(TrackBuffer job, Task started, CancellationToken cancellationToken)
    {
        try
        {
            await started.WaitAsync(StartTimeout, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            var error = ex is TimeoutException
                ? new InvalidOperationException($"Soloist did not start {job.Uri}: {_daemon.LastError ?? "no answer"}")
                : ex;
            _logger.LogWarning("Spotify track {Track} could not be captured: {Message}", job.TrackId, error.Message);
            Route(null);
            job.Fail(error);
            await PauseAsync(cancellationToken);
            return false;
        }
        finally
        {
            _expected = null;
        }
    }

    /// <summary>The demand that made the capture move, or the first wanted buffer that still needs audio.</summary>
    private (TrackBuffer? Job, long? At) ChooseJob()
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            _order.RemoveAll(b => b.Error is not null);
            if (_demand is { } demand)
            {
                if (_order.Contains(demand.Buffer) && demand.Buffer.Error is null && demand.Offset < demand.Buffer.Length
                    && demand.Buffer.FirstGapFrom(demand.Offset) == demand.Offset)
                {
                    return (demand.Buffer, demand.Offset);
                }

                _demand = null;
            }

            TrackBuffer? previous = null;
            foreach (var buffer in _order)
            {
                if (buffer.NextGap < buffer.Length && IsWanted(buffer, previous, now))
                {
                    return (buffer, null);
                }

                previous = buffer;
            }

            return (null, null);
        }
    }

    /// <summary>
    /// Whether a buffer is still worth capturing: a player reads it or did so a moment ago, it was just opened, or it
    /// follows a track that still plays.
    /// </summary>
    private static bool IsWanted(TrackBuffer buffer, TrackBuffer? previous, DateTimeOffset now) =>
        buffer.Readers > 0
        || now - buffer.LastActivity < IdleGrace
        || buffer.Preload && previous is not null && (previous.Readers > 0 || previous.FirstRead is { } started && now < started + previous.Duration + IdleGrace);

    /// <summary>The buffer after <paramref name="job"/> when it starts from the beginning: it can follow it in Soloist.</summary>
    private TrackBuffer? FollowerOf(TrackBuffer job)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            var index = _order.IndexOf(job);
            if (index < 0 || index + 1 >= _order.Count)
            {
                return null;
            }

            var next = _order[index + 1];
            return next.FirstGapFrom(0) == 0 && next.Error is null && next.TrackId != job.TrackId && IsWanted(next, job, now) ? next : null;
        }
    }

    private void ClearDemand(TrackBuffer job, long offset)
    {
        lock (_lock)
        {
            if (_demand is { } demand && demand.Buffer == job && demand.Offset >= offset)
            {
                _demand = null;
            }
        }
    }

    private bool TakeLease(TrackBuffer job)
    {
        SoloistLease? lease;
        lock (_lock)
        {
            lease = _leases.GetValueOrDefault(job);
        }

        if (lease is null || ReferenceEquals(lease, _lease))
        {
            return true;
        }

        EndLease();
        if (!lease.Start())
        {
            job.Fail(new InvalidOperationException($"Spotify account {_accountId} was taken over by another player."));
            return false;
        }

        _lease = lease;
        return true;
    }

    private void EndLease()
    {
        var lease = Interlocked.Exchange(ref _lease, null);
        lease?.End();
    }

    /// <summary>Sends the captured audio to <paramref name="buffer"/> from <paramref name="offset"/>, or nowhere; returns the previous target.</summary>
    private TrackBuffer? Route(TrackBuffer? buffer, long offset = 0, long trim = 0)
    {
        TrackBuffer? previous;
        lock (_pcmLock)
        {
            previous = _target;
            previous?.EndCapture();
            if (buffer is null)
            {
                _switchTo = null;
            }

            buffer?.BeginAt(offset);
            _target = buffer;
            _trim = trim;
            _stoppedAt = null;
        }

        return previous;
    }

    private Task Expect(string uri)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _expected = (uri, started);
        return started.Task;
    }

    private async Task PauseAsync(CancellationToken cancellationToken)
    {
        _pausing = true;
        try
        {
            await _daemon.SendAsync("pause", null, cancellationToken);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Pausing Soloist failed");
        }
    }

    private async Task ResumeAsync(CancellationToken cancellationToken)
    {
        // "play" without a uri continues where Soloist is.
        await _daemon.SendAsync("play", null, cancellationToken);
        _pausing = false;
    }

    private void OnEvent(object? sender, SoloistEvent e)
    {
        if (e.Uri is { } uri && uri != _engineUri)
        {
            _engineUri = uri;
            if (uri == _queuedUri)
            {
                _queuedUri = null;
            }
        }

        switch (e.Status)
        {
            case "playing":
                _pausing = false;
                lock (_pcmLock)
                {
                    _stoppedAt = null;
                }

                if (_expected is { } expected && expected.Uri == _engineUri)
                {
                    expected.Started.TrySetResult();
                }

                break;
            case "paused" or "idle" when !_pausing:
                lock (_pcmLock)
                {
                    _stoppedAt ??= _clock.GetUtcNow();
                }

                break;
        }

        if (e.Type == "error" && _expected is { } failed)
        {
            failed.Started.TrySetException(new InvalidOperationException($"Soloist could not play {failed.Uri}: {e.Message}"));
        }

        Wake();
    }

    /// <summary>Reads the pipe sink at <see cref="PaceRate"/> times real time and hands the audio on.</summary>
    private void ReadLoop()
    {
        var buffer = new byte[ReadChunk];
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                using var fifo = new FileStream(_fifoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
                var clock = Stopwatch.StartNew();
                long total = 0;
                while (!_stopping.IsCancellationRequested)
                {
                    var before = clock.Elapsed;
                    var read = fifo.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                    {
                        break;
                    }

                    if (clock.Elapsed - before > PaceGap)
                    {
                        clock.Restart();
                        total = 0;
                    }

                    Deliver(buffer.AsSpan(0, read));
                    total += read;
                    var allowed = (PaceBurst.TotalSeconds + clock.Elapsed.TotalSeconds * PaceRate) * Pcm.BytesPerSecond;
                    if (total > allowed)
                    {
                        Thread.Sleep(TimeSpan.FromSeconds((total - allowed) / (PaceRate * Pcm.BytesPerSecond)));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Reading the Soloist capture of account {Account} failed: {Message}", _accountId, ex.Message);
                Thread.Sleep(TimeSpan.FromSeconds(1));
            }
        }
    }

    /// <summary>Puts captured audio in the target buffer: whole frames, leading silence dropped, cut at the end of the track.</summary>
    internal void Deliver(ReadOnlySpan<byte> data)
    {
        lock (_pcmLock)
        {
            // Reads do not end on whole frames; carry the rest to the next read.
            if (_partialCount > 0)
            {
                var take = Math.Min(Pcm.BytesPerFrame - _partialCount, data.Length);
                data[..take].CopyTo(_partial.AsSpan(_partialCount));
                _partialCount += take;
                data = data[take..];
                if (_partialCount == Pcm.BytesPerFrame)
                {
                    _partialCount = 0;
                    Take(_partial);
                }
            }

            var whole = data.Length - data.Length % Pcm.BytesPerFrame;
            Take(data[..whole]);
            data[whole..].CopyTo(_partial.AsSpan(_partialCount));
            _partialCount += data.Length - whole;
        }

        Wake();
    }

    private void Take(ReadOnlySpan<byte> frames)
    {
        while (!frames.IsEmpty && _target is { } target)
        {
            if (_trim > 0)
            {
                var silent = SilentFrames(frames, _trim);
                frames = frames[silent..];
                _trim = frames.IsEmpty ? _trim - silent : 0;
                if (frames.IsEmpty)
                {
                    return;
                }
            }

            var written = target.Write(frames);
            frames = frames[written..];
            if (frames.IsEmpty || target.Cursor < target.Length || _switchTo is not { } next)
            {
                // Done, or the capture is blocked (end of the track, captured audio): the rest is not this track's.
                return;
            }

            // The end of the track: what follows is the next one, which Soloist plays without a break.
            target.EndCapture();
            next.BeginAt(0);
            _target = next;
            _switchTo = null;
            _trim = SwitchTrim;
        }
    }

    /// <summary>The bytes of whole silent frames at the start of <paramref name="frames"/>, at most <paramref name="limit"/>.</summary>
    internal static int SilentFrames(ReadOnlySpan<byte> frames, long limit)
    {
        var max = (int)Math.Min(frames.Length, limit - limit % Pcm.BytesPerFrame);
        var index = frames[..max].IndexOfAnyExcept((byte)0);
        var silent = index < 0 ? max : index;
        return silent - silent % Pcm.BytesPerFrame;
    }
}

/// <summary>The account lease of the player the captured tracks are for: taken while capturing, given back after.</summary>
internal sealed class SoloistLease(Func<bool> start, Action end)
{
    /// <summary>Returns <c>false</c> when the account was taken over by another player.</summary>
    public bool Start() => start();

    public void End() => end();
}
