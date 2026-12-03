using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Augora.Core.Streaming;

/// <param name="Stream">A <see cref="ResolvedStream"/>, <see cref="FileStreamSource"/> or <see cref="ProducedStreamSource"/>.</param>
public sealed record StreamSession(string Token, string PlayerId, StreamSource Stream, DateTimeOffset CreatedAt)
{
    /// <summary>Path of the stream endpoint, relative to the server root.</summary>
    public string RelativePath => $"/api/stream/{Token}";

    /// <summary>What a radio station says it plays now (ICY <c>StreamTitle</c>), usually "Artist - Title".</summary>
    public string? StreamTitle { get; internal set; }

    /// <summary>The stream of the item after the current one, handed to the player ahead (gapless playback).</summary>
    public bool IsPreload { get; internal set; }
}

/// <summary>
/// Hands out short-lived, unguessable stream urls. Players such as Google Cast cannot send
/// authentication headers, so possession of the token is the authorisation.
/// </summary>
public sealed class StreamSessionManager(TimeProvider timeProvider)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<string, StreamSession> _sessions = new();

    /// <summary>Raised with the player id when the stream title of its current session changed.</summary>
    public event EventHandler<string>? StreamTitleChanged;

    public void SetStreamTitle(StreamSession session, string? title)
    {
        title = string.IsNullOrWhiteSpace(title) ? null : title;
        if (session.StreamTitle == title)
        {
            return;
        }

        session.StreamTitle = title;
        if (_sessions.TryGetValue(session.Token, out var current) && ReferenceEquals(current, session))
        {
            StreamTitleChanged?.Invoke(this, session.PlayerId);
        }
    }

    /// <param name="preload">
    /// The stream of the next item, handed to the player ahead: it is added next to the current session (replacing an
    /// earlier preload) until <see cref="Promote"/> makes it current.
    /// </param>
    public StreamSession Create(string playerId, StreamSource stream, bool preload = false)
    {
        RemoveExpired();

        // A player plays one stream at a time (plus the next one it has ahead), so older sessions are no longer needed.
        foreach (var old in _sessions.Values.Where(s => s.PlayerId == playerId && (!preload || s.IsPreload)))
        {
            _sessions.TryRemove(old.Token, out _);
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var session = new StreamSession(token, playerId, stream, timeProvider.GetUtcNow()) { IsPreload = preload };
        _sessions[token] = session;
        return session;
    }

    /// <summary>The player started the preloaded stream by itself: it is the current session now.</summary>
    public void Promote(StreamSession session)
    {
        foreach (var old in _sessions.Values.Where(s => s.PlayerId == session.PlayerId && !ReferenceEquals(s, session)))
        {
            _sessions.TryRemove(old.Token, out _);
        }

        session.IsPreload = false;
    }

    /// <summary>The current session of a player (a sync group reads the source of its own session).</summary>
    public StreamSession? GetForPlayer(string playerId) =>
        _sessions.Values.FirstOrDefault(s => s.PlayerId.Equals(playerId, StringComparison.OrdinalIgnoreCase) && !s.IsPreload && !IsExpired(s));

    public StreamSession? Get(string token) =>
        _sessions.TryGetValue(token, out var session) && !IsExpired(session) ? session : null;

    private void RemoveExpired()
    {
        foreach (var session in _sessions.Values.Where(IsExpired))
        {
            _sessions.TryRemove(session.Token, out _);
        }
    }

    private bool IsExpired(StreamSession session) => timeProvider.GetUtcNow() - session.CreatedAt > MaxAge;
}
