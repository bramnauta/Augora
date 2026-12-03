using Augora.Contracts;
using Augora.Core;
using Augora.Core.Events;
using Augora.Core.Media;
using Augora.Core.Players;
using Augora.Core.Providers;
using Augora.Core.Queue;
using Augora.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace Augora.Tests.Core;

/// <summary>Moving a stream to another player or group: queue, position and settings go along, the old player stops.</summary>
public sealed class TransferTests
{
    private readonly List<string> _log = [];
    private readonly FakePlayer _kitchen;
    private readonly FakePlayer _livingRoom;
    private readonly QueueManager _queues;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TransferTests()
    {
        _kitchen = new FakePlayer("fake:kitchen", _log);
        _livingRoom = new FakePlayer("fake:living", _log);
        var sessions = new StreamSessionManager(TimeProvider.System);
        var players = new PlayerManager([new FakePlayerProvider(_kitchen, _livingRoom)], new NoEvents(), sessions, NullLogger<PlayerManager>.Instance);
        _queues = new QueueManager(
            players,
            new LibraryService([new FakeMusicProvider()], NullLogger<LibraryService>.Instance),
            new StreamResolver(new HttpClient(), NullLogger<StreamResolver>.Instance),
            sessions,
            new FakeUrls(),
            new MemoryQueueStore(),
            new NoEvents(),
            new NoUser(),
            new GroupMembership(),
            NullLogger<QueueManager>.Instance);
    }

    [Fact]
    public async Task The_queue_the_position_and_the_settings_move_to_the_target()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct, following: ["fake:track:2", "fake:track:3"]);
        await _queues.NextAsync(_kitchen.Id, Ct);
        await _queues.SetRepeatAsync(_kitchen.Id, RepeatMode.All, Ct);
        _kitchen.Position = TimeSpan.FromSeconds(75);

        var moved = await _queues.TransferAsync(_kitchen.Id, _livingRoom.Id, Ct);

        Assert.Equal(_livingRoom.Id, moved.PlayerId);
        Assert.Equal(["fake:track:1", "fake:track:2", "fake:track:3"], moved.Items.Select(i => i.Item.Uri));
        Assert.Equal(1, moved.CurrentIndex);
        Assert.Equal(RepeatMode.All, moved.Repeat);
        Assert.Equal("fake:track:2", _livingRoom.Played.Last().ItemUri);
        // A produced stream that cannot seek starts at the position itself.
        Assert.Equal(TimeSpan.FromSeconds(75), _livingRoom.Played.Last().StartPosition);
    }

    [Fact]
    public async Task The_old_player_stops_and_its_queue_is_emptied()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct);

        await _queues.TransferAsync(_kitchen.Id, _livingRoom.Id, Ct);

        Assert.Equal(PlaybackState.Idle, _kitchen.State);
        Assert.Empty((await _queues.GetQueueAsync(_kitchen.Id, Ct)).Items);
    }

    [Fact]
    public async Task The_old_player_stops_before_the_target_starts()
    {
        // A group that contains the old player would be stopped together with it when it stopped afterwards.
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct);
        _log.Clear();

        await _queues.TransferAsync(_kitchen.Id, _livingRoom.Id, Ct);

        Assert.Equal(["stop:fake:kitchen", "play:fake:living:fake:track:1"], _log);
    }

    [Fact]
    public async Task A_paused_stream_stays_paused_on_the_target()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct);
        _kitchen.State = PlaybackState.Paused;

        await _queues.TransferAsync(_kitchen.Id, _livingRoom.Id, Ct);

        Assert.Equal(PlaybackState.Paused, _livingRoom.State);
    }

    [Fact]
    public async Task The_old_player_continues_when_the_target_cannot_play()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct, following: ["fake:track:2"]);
        _kitchen.Position = TimeSpan.FromSeconds(30);
        _livingRoom.FailToPlay = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _queues.TransferAsync(_kitchen.Id, _livingRoom.Id, Ct));

        Assert.Equal("fake:track:1", _kitchen.Played.Last().ItemUri);
        Assert.Equal(2, _kitchen.Played.Count);
        Assert.Equal(2, (await _queues.GetQueueAsync(_kitchen.Id, Ct)).Items.Count);
    }

    [Fact]
    public async Task Moving_to_the_same_player_is_refused()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct);

        var ex = await Assert.ThrowsAsync<AugoraException>(() => _queues.TransferAsync(_kitchen.Id, _kitchen.Id, Ct));

        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public async Task Nothing_is_moved_when_nothing_plays()
    {
        var ex = await Assert.ThrowsAsync<AugoraException>(() => _queues.TransferAsync(_kitchen.Id, _livingRoom.Id, Ct));

        Assert.Equal(409, ex.StatusCode);
        Assert.Empty(_livingRoom.Played);
    }

    [Fact]
    public async Task A_move_started_in_Google_Home_continues_on_the_device_that_takes_over()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct, following: ["fake:track:2"]);
        _kitchen.Position = TimeSpan.FromSeconds(40);

        await _queues.PrepareHandoffAsync(_kitchen.Id, Ct);
        _kitchen.State = PlaybackState.Idle; // the receiver shuts down before the target is up
        var moved = await _queues.CompleteHandoffAsync(_livingRoom.Id, Ct);

        Assert.True(moved);
        Assert.Equal("fake:track:1", _livingRoom.Played.Last().ItemUri);
        Assert.Equal(TimeSpan.FromSeconds(40), _livingRoom.Played.Last().StartPosition);
        Assert.Empty((await _queues.GetQueueAsync(_kitchen.Id, Ct)).Items);
        Assert.Equal(2, (await _queues.GetQueueAsync(_livingRoom.Id, Ct)).Items.Count);
    }

    [Fact]
    public async Task A_device_that_starts_without_a_move_waiting_moves_nothing()
    {
        Assert.False(await _queues.CompleteHandoffAsync(_livingRoom.Id, Ct));
        Assert.Empty(_livingRoom.Played);
    }

    [Fact]
    public async Task The_device_that_is_moved_away_from_cannot_take_over_its_own_move()
    {
        await _queues.PlayAsync(_kitchen.Id, "fake:track:1", QueueOption.Replace, Ct);
        await _queues.PrepareHandoffAsync(_kitchen.Id, Ct);

        Assert.False(await _queues.CompleteHandoffAsync(_kitchen.Id, Ct));
    }

    private sealed class FakeMusicProvider : IMusicProvider
    {
        public string Id => "fake";

        public string Name => "Fake";

        public string Type => "fake";

        public Task<BrowseResult> BrowseAsync(MediaItemRef? folder, CancellationToken cancellationToken) => Task.FromResult(new BrowseResult(Name, []));

        public Task<IReadOnlyList<MediaItem>> SearchAsync(string query, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MediaItem>>([]);

        public Task<MediaItem?> GetItemAsync(MediaItemRef item, CancellationToken cancellationToken) =>
            Task.FromResult<MediaItem?>(new MediaItem(item, $"Track {item.Id}", IsPlayable: true, Duration: TimeSpan.FromMinutes(3)));

        public Task<StreamSource> ResolveStreamAsync(MediaItemRef item, PlaybackContext context, CancellationToken cancellationToken) =>
            Task.FromResult<StreamSource>(new ProducedStreamSource("audio/mpeg", (_, _) => Task.CompletedTask));
    }

    private sealed class FakePlayer(string id, List<string> log) : IPlayer
    {
        public string Id { get; } = id;

        public string Name => Id;

        public string ProviderId => "fake";

        public PlayerKind Kind => PlayerKind.Speaker;

        public string? Model => null;

        public PlayerFeatures Features => PlayerFeatures.Seek;

        public PlaybackState State { get; set; } = PlaybackState.Idle;

        public TimeSpan Position { get; set; }

        public TimeSpan? Sought { get; private set; }

        public bool FailToPlay { get; set; }

        public List<PlayMedia> Played { get; } = [];

        public PlayerStatus Status => new(true, State, 0.5, false,
            State != PlaybackState.Idle && Played.LastOrDefault() is { } media
                ? new NowPlayingDto(media.ItemUri, media.Title, null, null, false, Position, media.Duration)
                : null,
            null);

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

        public Task PlayAsync(PlayMedia media, CancellationToken cancellationToken)
        {
            if (FailToPlay)
            {
                throw new InvalidOperationException("The device refused the stream.");
            }

            log.Add($"play:{Id}:{media.ItemUri}");
            Played.Add(media);
            State = PlaybackState.Playing;
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken cancellationToken)
        {
            State = PlaybackState.Paused;
            return Task.CompletedTask;
        }

        public Task ResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Add($"stop:{Id}");
            State = PlaybackState.Idle;
            return Task.CompletedTask;
        }

        public Task SetVolumeAsync(double level, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetMutedAsync(bool muted, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken)
        {
            Sought = position;
            return Task.CompletedTask;
        }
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

        public Task<QueueDto?> LoadAsync(string playerId, CancellationToken cancellationToken) => Task.FromResult(_queues.GetValueOrDefault(playerId));

        public Task SaveAsync(QueueDto queue, CancellationToken cancellationToken)
        {
            _queues[queue.PlayerId] = queue;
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
