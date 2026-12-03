using System.Buffers.Binary;

namespace Augora.Providers.Spotify.Soloist;

/// <summary>The audio Soloist's capture delivers: 16-bit little-endian PCM, 44.1 kHz, stereo.</summary>
internal static class Pcm
{
    public const int SampleRate = 44100;
    public const int Channels = 2;
    public const int BytesPerFrame = 4;
    public const int BytesPerSecond = SampleRate * BytesPerFrame;
    public const int WavHeaderSize = 44;

    /// <summary>The bytes of <paramref name="time"/> of audio, whole frames.</summary>
    public static long BytesOf(TimeSpan time) => (long)Math.Round(Math.Max(0, time.TotalSeconds) * SampleRate) * BytesPerFrame;

    public static TimeSpan TimeOf(long bytes) => TimeSpan.FromSeconds(bytes / (double)BytesPerSecond);

    /// <summary><paramref name="bytes"/> rounded down to whole frames.</summary>
    public static long Frames(long bytes) => bytes - bytes % BytesPerFrame;

    /// <summary>The header of a WAV file with <paramref name="dataBytes"/> of this PCM.</summary>
    public static byte[] WavHeader(long dataBytes)
    {
        var header = new byte[WavHeaderSize];
        var span = header.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)Math.Min(uint.MaxValue, dataBytes + 36));
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..], BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], BytesPerFrame);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..], (uint)Math.Min(uint.MaxValue, dataBytes));
        return header;
    }
}

/// <summary>
/// One Spotify track in memory, as Soloist's capture delivers it. Players read it as a WAV file of known length, so they
/// show the time and seek in it themselves; parts that are not captured yet are waited for. A capture writes at its
/// cursor; a seek moves the capture, so the buffer can have gaps, which a later capture fills.
/// </summary>
internal sealed class TrackBuffer
{
    private const int ChunkSize = 1 << 20;

    // A reader this close ahead of the capture waits for it; further ahead (or behind it, in a gap) the capture is moved.
    private static readonly long WaitAheadBytes = Pcm.BytesOf(TimeSpan.FromSeconds(20));

    private readonly Lock _lock = new();
    private readonly byte[]?[] _chunks;
    private readonly List<(long Start, long End)> _filled = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _error;
    private long _cursor = -1;
    private long _anchor;
    private int _readers;

    public TrackBuffer(string trackId, string playerId, TimeSpan duration, bool preload, TimeProvider? clock = null)
    {
        TrackId = trackId;
        PlayerId = playerId;
        Duration = duration;
        Preload = preload;
        Clock = clock ?? TimeProvider.System;
        Length = Pcm.BytesOf(duration);
        _chunks = new byte[]?[(int)((Length + ChunkSize - 1) / ChunkSize)];
        Opened = Clock.GetUtcNow();
        LastActivity = Opened;
    }

    public string TrackId { get; }

    public string Uri => $"spotify:track:{TrackId}";

    public string PlayerId { get; }

    public TimeSpan Duration { get; }

    /// <summary>Opened ahead, to follow the item that plays (gapless playback).</summary>
    public bool Preload { get; }

    /// <summary>The PCM bytes of the whole track.</summary>
    public long Length { get; }

    /// <summary>Size of the WAV file players get.</summary>
    public long FileLength => Pcm.WavHeaderSize + Length;

    public TimeProvider Clock { get; }

    public DateTimeOffset Opened { get; }

    /// <summary>When a player first read audio of it: from then on it plays for about <see cref="Duration"/>.</summary>
    public DateTimeOffset? FirstRead { get; private set; }

    /// <summary>When it was opened or a reader last went away.</summary>
    public DateTimeOffset LastActivity { get; private set; }

    public int Readers
    {
        get { lock (_lock) { return _readers; } }
    }

    public Exception? Error
    {
        get { lock (_lock) { return _error; } }
    }

    /// <summary>Where the capture writes next; <c>-1</c> while no capture writes into this buffer.</summary>
    public long Cursor
    {
        get { lock (_lock) { return _cursor; } }
    }

    public bool IsComplete
    {
        get { lock (_lock) { return _filled is [(0, var end)] && end >= Length; } }
    }

    /// <summary>A reader waits at this PCM offset, and the capture will not get there by itself: move the capture there.</summary>
    public event Action<TrackBuffer, long>? Needed;

    /// <summary>Where the last capture into this buffer started (a start or a seek).</summary>
    public long Anchor
    {
        get { lock (_lock) { return _anchor; } }
    }

    /// <summary>
    /// Where capturing has to go on: the first gap after <see cref="Anchor"/>. Gaps before it (skipped by a seek forward)
    /// are only filled when a player asks for them.
    /// </summary>
    public long NextGap
    {
        get { lock (_lock) { return GapFrom(_anchor); } }
    }

    /// <summary>The first offset from <paramref name="offset"/> on that is not captured; <see cref="Length"/> when there is none.</summary>
    public long FirstGapFrom(long offset)
    {
        lock (_lock)
        {
            return GapFrom(offset);
        }
    }

    /// <summary>A capture starts writing at <paramref name="offset"/> (whole frames).</summary>
    public void BeginAt(long offset)
    {
        lock (_lock)
        {
            _cursor = Math.Clamp(Pcm.Frames(offset), 0, Length);
            _anchor = _cursor;
        }
    }

    /// <summary>The capture stopped writing into this buffer.</summary>
    public void EndCapture()
    {
        lock (_lock)
        {
            _cursor = -1;
        }

        Signal();
    }

    /// <summary>
    /// Writes captured audio at the cursor. Stops at the end of the track and where audio was captured before (a capture
    /// that reaches an earlier one is done); returns how many bytes were taken.
    /// </summary>
    public int Write(ReadOnlySpan<byte> data)
    {
        int taken;
        lock (_lock)
        {
            if (_cursor < 0 || _error is not null)
            {
                return 0;
            }

            var limit = Length;
            foreach (var (start, _) in _filled)
            {
                if (start >= _cursor)
                {
                    limit = Math.Min(limit, start);
                    break;
                }
            }

            taken = (int)Math.Min(data.Length, limit - _cursor);
            if (taken <= 0)
            {
                return 0;
            }

            var position = _cursor;
            var remaining = data[..taken];
            while (!remaining.IsEmpty)
            {
                var index = (int)(position / ChunkSize);
                var within = (int)(position % ChunkSize);
                var chunk = _chunks[index] ??= new byte[(int)Math.Min(ChunkSize, Length - (long)index * ChunkSize)];
                var part = Math.Min(remaining.Length, chunk.Length - within);
                remaining[..part].CopyTo(chunk.AsSpan(within));
                remaining = remaining[part..];
                position += part;
            }

            AddFilled(_cursor, position);
            _cursor = position;
        }

        Signal();
        return taken;
    }

    /// <summary>
    /// Whether the capture cannot write further: the end of the track, or audio captured before. <see cref="FirstGapFrom"/>
    /// tells where the next gap is.
    /// </summary>
    public bool IsBlocked
    {
        get
        {
            lock (_lock)
            {
                return _cursor >= 0 && (_cursor >= Length || _filled.Any(f => f.Start <= _cursor && _cursor < f.End));
            }
        }
    }

    /// <summary>Fills what is not captured from <paramref name="from"/> to the end with silence (the track ended a moment early).</summary>
    public void PadToEnd(long from)
    {
        while (true)
        {
            long gap;
            lock (_lock)
            {
                gap = GapFrom(Math.Max(0, from));
                if (gap >= Length)
                {
                    break;
                }

                _cursor = gap;
            }

            Write(new byte[(int)Math.Min(64 * 1024, Length - gap)]);
        }

        EndCapture();
    }

    public void Fail(Exception error)
    {
        lock (_lock)
        {
            _error ??= error;
            _cursor = -1;
        }

        Signal();
    }

    /// <summary>Writes the WAV file from byte <paramref name="offset"/> to the end, waiting for audio still to come.</summary>
    public async Task WriteWavAsync(Stream output, long offset, CancellationToken cancellationToken)
    {
        if (offset < Pcm.WavHeaderSize)
        {
            await output.WriteAsync(Pcm.WavHeader(Length).AsMemory((int)offset), cancellationToken);
            offset = Pcm.WavHeaderSize;
        }

        await CopyToAsync(output, offset - Pcm.WavHeaderSize, cancellationToken);
    }

    /// <summary>Writes the PCM from <paramref name="offset"/> to the end, waiting for audio still to come.</summary>
    public async Task CopyToAsync(Stream output, long offset, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _readers++;
            FirstRead ??= Clock.GetUtcNow();
        }

        long? asked = null;
        try
        {
            while (offset < Length)
            {
                byte[]? chunk = null;
                int within = 0, count = 0;
                Task wait;
                bool ask = false;
                lock (_lock)
                {
                    if (_error is not null)
                    {
                        throw new IOException($"Spotify track {TrackId} could not be captured: {_error.Message}", _error);
                    }

                    var end = FilledEnd(offset);
                    if (end > offset)
                    {
                        var index = (int)(offset / ChunkSize);
                        within = (int)(offset % ChunkSize);
                        chunk = _chunks[index];
                        count = (int)Math.Min(end - offset, chunk!.Length - within);
                    }
                    else if (asked != offset && (_cursor < 0 || offset < _cursor || offset > _cursor + WaitAheadBytes))
                    {
                        asked = offset;
                        ask = true;
                    }

                    wait = _changed.Task;
                }

                if (chunk is not null)
                {
                    // Captured audio never changes, so it is copied out of the lock.
                    await output.WriteAsync(chunk.AsMemory(within, count), cancellationToken);
                    offset += count;
                    continue;
                }

                if (ask)
                {
                    Needed?.Invoke(this, Pcm.Frames(offset));
                }

                await wait.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            lock (_lock)
            {
                _readers--;
                LastActivity = Clock.GetUtcNow();
            }
        }
    }

    private void Signal()
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        changed.TrySetResult();
    }

    private long GapFrom(long offset)
    {
        foreach (var (start, end) in _filled)
        {
            if (start > offset)
            {
                break;
            }

            if (end > offset)
            {
                offset = end;
            }
        }

        return Math.Min(offset, Length);
    }

    /// <summary>The end of the captured range that holds <paramref name="offset"/>, or <paramref name="offset"/> itself.</summary>
    private long FilledEnd(long offset)
    {
        foreach (var (start, end) in _filled)
        {
            if (start <= offset && offset < end)
            {
                return end;
            }
        }

        return offset;
    }

    private void AddFilled(long start, long end)
    {
        _filled.Add((start, end));
        _filled.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = _filled.Count - 1; i > 0; i--)
        {
            if (_filled[i].Start <= _filled[i - 1].End)
            {
                _filled[i - 1] = (_filled[i - 1].Start, Math.Max(_filled[i - 1].End, _filled[i].End));
                _filled.RemoveAt(i);
            }
        }
    }
}
