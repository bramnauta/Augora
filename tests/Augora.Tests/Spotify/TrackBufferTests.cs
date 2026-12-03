using System.Buffers.Binary;
using Augora.Providers.Spotify.Soloist;

namespace Augora.Tests.Spotify;

/// <summary>A captured Spotify track is served as a WAV file of the track's length, while it is still being captured.</summary>
public sealed class TrackBufferTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TrackBuffer NewBuffer(double seconds = 2) => new("track", "player", TimeSpan.FromSeconds(seconds), preload: false);

    private static byte[] Audio(int bytes, byte value = 7) => Enumerable.Repeat(value, bytes).ToArray();

    [Fact]
    public void The_file_has_a_wav_header_with_the_track_length()
    {
        var buffer = NewBuffer(2);

        Assert.Equal(2 * Pcm.BytesPerSecond, buffer.Length);
        Assert.Equal(44 + 2 * Pcm.BytesPerSecond, buffer.FileLength);
        var header = Pcm.WavHeader(buffer.Length);
        Assert.Equal("RIFF"u8.ToArray(), header[..4]);
        Assert.Equal((uint)(buffer.Length + 36), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)));
        Assert.Equal((uint)Pcm.BytesPerSecond, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28)));
        Assert.Equal((uint)buffer.Length, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40)));
    }

    [Fact]
    public async Task A_reader_gets_audio_as_it_is_captured()
    {
        var buffer = NewBuffer(1);
        buffer.BeginAt(0);
        using var output = new MemoryStream();
        var reading = buffer.WriteWavAsync(output, 0, Ct);

        buffer.Write(Audio(100_000));
        Assert.False(reading.IsCompleted);
        buffer.Write(Audio((int)buffer.Length));

        await reading.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(buffer.FileLength, output.Length);
        Assert.True(buffer.IsComplete);
    }

    [Fact]
    public async Task A_range_starts_at_its_own_offset()
    {
        var buffer = NewBuffer(1);
        buffer.BeginAt(0);
        buffer.Write(Audio(1000, 1));
        buffer.Write(Audio((int)buffer.Length - 1000, 2));
        using var output = new MemoryStream();

        await buffer.WriteWavAsync(output, 44 + 1000, Ct);

        Assert.Equal(buffer.Length - 1000, output.Length);
        Assert.All(output.ToArray(), b => Assert.Equal(2, b));
    }

    [Fact]
    public async Task A_reader_far_ahead_of_the_capture_asks_for_it()
    {
        var buffer = NewBuffer(60);
        buffer.BeginAt(0);
        buffer.Write(Audio(Pcm.BytesPerSecond));
        long? asked = null;
        buffer.Needed += (_, offset) => asked = offset;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var output = new MemoryStream();

        var reading = buffer.CopyToAsync(output, Pcm.BytesOf(TimeSpan.FromSeconds(45)), cancel.Token);
        await Eventually(() => asked is not null);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        Assert.Equal(Pcm.BytesOf(TimeSpan.FromSeconds(45)), asked);
    }

    [Fact]
    public async Task A_reader_just_ahead_of_the_capture_waits_for_it()
    {
        var buffer = NewBuffer(60);
        buffer.BeginAt(0);
        buffer.Write(Audio(Pcm.BytesPerSecond));
        var asked = false;
        buffer.Needed += (_, _) => asked = true;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var reading = buffer.CopyToAsync(Stream.Null, Pcm.BytesOf(TimeSpan.FromSeconds(5)), cancel.Token);
        await Task.Delay(200, Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        Assert.False(asked);
    }

    [Fact]
    public void A_seek_leaves_a_gap_that_is_filled_later()
    {
        var buffer = NewBuffer(10);
        buffer.BeginAt(0);
        buffer.Write(Audio(Pcm.BytesPerSecond));
        buffer.BeginAt(Pcm.BytesOf(TimeSpan.FromSeconds(5)));
        buffer.Write(Audio(Pcm.BytesPerSecond * 5));

        Assert.True(buffer.IsBlocked);
        Assert.Equal(buffer.Length, buffer.NextGap);
        Assert.Equal(Pcm.BytesPerSecond, buffer.FirstGapFrom(0));
        Assert.False(buffer.IsComplete);

        // Captured again from the gap, the capture stops where audio is already there.
        buffer.BeginAt(Pcm.BytesPerSecond);
        Assert.Equal(Pcm.BytesPerSecond * 4, buffer.Write(Audio(Pcm.BytesPerSecond * 6)));
        Assert.True(buffer.IsBlocked);
        Assert.True(buffer.IsComplete);
    }

    [Fact]
    public void A_track_that_ends_early_is_padded_with_silence()
    {
        var buffer = NewBuffer(2);
        buffer.BeginAt(0);
        buffer.Write(Audio(Pcm.BytesPerSecond));

        buffer.PadToEnd(buffer.Cursor);

        Assert.True(buffer.IsComplete);
        Assert.Equal(-1, buffer.Cursor);
    }

    [Fact]
    public async Task A_failed_capture_ends_its_readers()
    {
        var buffer = NewBuffer(2);
        var reading = buffer.CopyToAsync(Stream.Null, 0, Ct);

        buffer.Fail(new InvalidOperationException("refused"));

        await Assert.ThrowsAsync<IOException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public void Leading_silence_is_dropped_in_whole_frames()
    {
        byte[] frames = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 0];

        Assert.Equal(8, SoloistCapture.SilentFrames(frames, 1000));
        Assert.Equal(4, SoloistCapture.SilentFrames(frames, 6));
        Assert.Equal(16, SoloistCapture.SilentFrames(new byte[16], 1000));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(20, Ct);
        }
    }
}
