using Augora.Contracts;
using Augora.Core.Events;
using Augora.Core.Media;
using Augora.Core.Players;
using Augora.Core.Providers;
using Augora.Core.Queue;
using Augora.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace Augora.Tests.Core;

/// <summary>
/// Gapless playback: while an item plays, the next one is prepared and handed to a player with a queue of its own, which
/// goes on to it by itself. Augora's queue stays in charge.
/// </summary>
public sealed class PreloadTests
{
    private readonly QueuePlayer _hub = new("fake:hub");
    private readonly CountingProvider _provider = new();
    private readonly StreamSessionManager _sessions = new(TimeProvider.System);
    private readonly QueueManager _queues;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PreloadTests()
    {
        var players = new PlayerManager([new FakePlayerProvider(_hub)], new NoEvents(), _sessions, NullLogger<PlayerManager>.Instance);
        _queues = new QueueManager(
            players,
            new LibraryService([_provider], NullLogger<LibraryService>.Instance),
            new StreamResolver(new HttpClient(), NullLogger<StreamResolver>.Instance),
            _sessions,
            new FakeUrls(),
            new MemoryQueueStore(),
            new NoEvents(),
            new NoUser(),
            new GroupMembership(),
            NullLogger<QueueManager>.Instance);
    }

    private Task<QueueDto> PlayAlbumAsync() =>
        _queues.PlayAsync(_hub.Id, "fake:track:1", QueueOption.Replace, Ct, following: ["fake:track:2", "fake:track:3"]);

    [Fact]
    public async Task The_next_item_is_handed_to_the_player_ahead()
    {
        await PlayAlbumAsync();

        Assert.Equal(["fake:track:1"], _hub.Played);
        Assert.Equal("fake:track:2", _hub.Preloaded?.ItemUri);
        Assert.Contains(("2", true), _provider.Resolved);
    }

    [Fact]
    public async Task Going_on_to_the_preloaded_item_moves_the_queue_without_a_new_load()
    {
        await PlayAlbumAsync();

        _hub.GoOn();

        await Eventually(async () => (await _queues.GetQueueAsync(_hub.Id, Ct)).CurrentIndex == 1);
        await Eventually(() => Task.FromResult(_hub.Preloaded?.ItemUri == "fake:track:3"));
        Assert.Equal(["fake:track:1"], _hub.Played);
        Assert.False(_sessions.GetForPlayer(_hub.Id)!.IsPreload);
    }

    [Fact]
    public async Task Next_uses_the_prepared_stream()
    {
        await PlayAlbumAsync();

        await _queues.NextAsync(_hub.Id, Ct);

        Assert.Equal(["fake:track:1", "fake:track:2"], _hub.Played);
        // Track 2 was resolved once, ahead; track 3 is prepared now.
        Assert.Single(_provider.Resolved, r => r.Id == "2");
        Assert.Equal("fake:track:3", _hub.Preloaded?.ItemUri);
    }

    [Fact]
    public async Task A_changed_queue_changes_what_is_preloaded()
    {
        await PlayAlbumAsync();
        var queue = await _queues.GetQueueAsync(_hub.Id, Ct);

        await _queues.RemoveAsync(_hub.Id, queue.Items[1].Id, Ct);

        Assert.Equal("fake:track:3", _hub.Preloaded?.ItemUri);
    }

    [Fact]
    public async Task Nothing_is_preloaded_at_the_end_of_the_queue()
    {
        await PlayAlbumAsync();
        await _queues.NextAsync(_hub.Id, Ct);
        await _queues.NextAsync(_hub.Id, Ct);

        Assert.Null(_hub.Preloaded);
    }

    [Fact]
    public void A_preloaded_session_does_not_replace_the_current_one_until_promoted()
    {
        var sessions = new StreamSessionManager(TimeProvider.System);
        var current = sessions.Create("p", new FileStreamSource("a", "audio/mpeg"));
        var next = sessions.Create("p", new FileStreamSource("b", "audio/mpeg"), preload: true);

        Assert.Same(current, sessions.GetForPlayer("p"));
        Assert.NotNull(sessions.Get(current.Token));
        Assert.NotNull(sessions.Get(next.Token));

        sessions.Promote(next);

        Assert.Same(next, sessions.GetForPlayer("p"));
        Assert.Null(sessions.Get(current.Token));
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(20, Ct);
        }
    }

    private sealed class CountingProvider : IMusicProvider
    {
        private readonly Lock _lock = new();
        private readonly List<(string Id, bool Preload)> _resolved = [];

        public IReadOnlyList<(string Id, bool Preload)> Resolved
        {
            get { lock (_lock) { return [.. _resolved]; } }
        }

        public string Id => "fake";

        public string Name => "Fake";

        public string Type => "fake";

        public Task<BrowseResult> BrowseAsync(MediaItemRef? folder, CancellationToken cancellationToken) => Task.FromResult(new BrowseResult(Name, []));

        public Task<IReadOnlyList<MediaItem>> SearchAsync(string query, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MediaItem>>([]);

        public Task<MediaItem?> GetItemAsync(MediaItemRef item, CancellationToken cancellationToken) =>
            Task.FromResult<MediaItem?>(new MediaItem(item, $"Track {item.Id}", IsPlayable: true, Duration: TimeSpan.FromMinutes(3)));

        public Task<StreamSource> ResolveStreamAsync(MediaItemRef item, PlaybackContext context, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _resolved.Add((item.Id, context.Preload));
            }

            return Task.FromResult<StreamSource>(new ProducedStreamSource("audio/wav", (_, _) => Task.CompletedTask, Length: 1000, WriteFromAsync: (_, _, _) => Task.CompletedTask));
        }
    }

    /// <summary>A player with a queue of its own, like a Cast receiver.</summary>
    private sealed class QueuePlayer(string id) : IPlayer, IPreloadingPlayer
    {
        private readonly Lock _lock = new();
        private readonly List<string> _played = [];
        private PlayMedia? _preloaded;

        public string Id { get; } = id;

        public string Name => Id;

        public string ProviderId => "fake";

        public PlayerKind Kind => PlayerKind.Speaker;

        public string? Model => null;

        public PlayerFeatures Features => PlayerFeatures.Seek;

        public PlayerStatus Status => new(true, PlaybackState.Playing, 0.5, false, null, null);

        public IReadOnlyList<string> Played
        {
            get { lock (_lock) { return [.. _played]; } }
        }

        public PlayMedia? Preloaded
        {
            get { lock (_lock) { return _preloaded; } }
        }

        public event EventHandler? StatusChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded
        {
            add { }
            remove { }
        }

        public event EventHandler<PlayMedia>? PreloadStarted;

        /// <summary>The current item ended and the player started the preloaded one.</summary>
        public void GoOn()
        {
            PlayMedia next;
            lock (_lock)
            {
                next = _preloaded ?? throw new InvalidOperationException("Nothing preloaded.");
                _preloaded = null;
            }

            PreloadStarted?.Invoke(this, next);
        }

        public Task PreloadAsync(PlayMedia? next, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _preloaded = next;
            }

            return Task.CompletedTask;
        }

        public Task PlayAsync(PlayMedia media, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _played.Add(media.ItemUri);
                _preloaded = null;
            }

            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetVolumeAsync(double level, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetMutedAsync(bool muted, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakePlayerProvider(params IPlayer[] players) : IPlayerProvider
    {
        public string Id => "fake";

        public string Name => "Fake";

        public IReadOnlyCollection<IPlayer> Players => players;

        public event EventHandler<IPlayer>? PlayerAdded
        {
            add { }
            remove { }
        }

        public event EventHandler<IPlayer>? PlayerRemoved
        {
            add { }
            remove { }
        }
    }

    private sealed class FakeUrls : IStreamUrlProvider
    {
        public Uri GetStreamUrl(StreamSession session) => GetAbsoluteUrl(session.RelativePath);

        public Uri GetAbsoluteUrl(string relativePath) => new(new Uri("http://server/"), relativePath.TrimStart('/'));
    }

    private sealed class MemoryQueueStore : IQueueStore
    {
        private readonly Dictionary<string, QueueDto> _queues = [];

        public Task<QueueDto?> LoadAsync(string playerId, CancellationToken cancellationToken)
        {
            lock (_queues)
            {
                return Task.FromResult(_queues.GetValueOrDefault(playerId));
            }
        }

        public Task SaveAsync(QueueDto queue, CancellationToken cancellationToken)
        {
            lock (_queues)
            {
                _queues[queue.PlayerId] = queue;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class NoEvents : IEventPublisher
    {
        public Task PlayerUpdatedAsync(PlayerDto player) => Task.CompletedTask;

        public Task PlayerRemovedAsync(string playerId) => Task.CompletedTask;

        public Task QueueUpdatedAsync(QueueDto queue) => Task.CompletedTask;

        public Task PodcastEpisodeAddedAsync(string userId, PodcastEpisodeAddedDto episode) => Task.CompletedTask;
    }

    private sealed class NoUser : ICurrentUser
    {
        public string? UserId => null;
    }
}
