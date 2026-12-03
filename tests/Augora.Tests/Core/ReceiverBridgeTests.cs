using Augora.Contracts;
using Augora.Core.Events;
using Augora.Core.Media;
using Augora.Core.Players;
using Augora.Core.Providers;
using Augora.Core.Queue;
using Augora.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace Augora.Tests.Core;

/// <summary>The buttons on a Cast receiver page control the queue of its player and show what the queue is set to.</summary>
public sealed class ReceiverBridgeTests : IAsyncLifetime
{
    private readonly ScreenPlayer _hub = new("fake:hub");
    private readonly ScreenPlayer _kitchen = new("fake:kitchen");
    private readonly QueueManager _queues;
    private readonly ReceiverBridge _bridge;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ReceiverBridgeTests()
    {
        var sessions = new StreamSessionManager(TimeProvider.System);
        var players = new PlayerManager([new FakePlayerProvider(_hub, _kitchen)], new NoEvents(), sessions, NullLogger<PlayerManager>.Instance);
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
        _bridge = new ReceiverBridge(players, _queues, NullLogger<ReceiverBridge>.Instance);
    }

    public async ValueTask InitializeAsync()
    {
        await _bridge.StartAsync(Ct);
        await _queues.PlayAsync(_hub.Id, "fake:track:1", QueueOption.Replace, Ct, following: ["fake:track:2", "fake:track:3"]);
    }

    public async ValueTask DisposeAsync() => await _bridge.StopAsync(CancellationToken.None);

    [Fact]
    public async Task Next_and_previous_move_through_the_queue()
    {
        _hub.Press("next");
        await Eventually(async () => (await _queues.GetQueueAsync(_hub.Id, Ct)).CurrentIndex == 1);

        _hub.Press("previous");
        await Eventually(async () => (await _queues.GetQueueAsync(_hub.Id, Ct)).CurrentIndex == 0);
    }

    [Fact]
    public async Task Shuffle_is_toggled_and_shown()
    {
        _hub.Press("shuffle");

        await Eventually(async () => (await _queues.GetQueueAsync(_hub.Id, Ct)).Shuffle);
        await Eventually(() => Task.FromResult(_hub.States.Count > 0 && _hub.States[^1].Shuffle));
    }

    [Fact]
    public async Task Repeat_goes_from_off_to_all_to_one_and_back()
    {
        foreach (var expected in new[] { RepeatMode.All, RepeatMode.One, RepeatMode.Off })
        {
            _hub.Press("repeat");
            await Eventually(async () => (await _queues.GetQueueAsync(_hub.Id, Ct)).Repeat == expected);
        }
    }

    [Fact]
    public async Task Repeat_takes_the_mode_the_device_asks_for()
    {
        _hub.Press("repeat", "One");

        await Eventually(async () => (await _queues.GetQueueAsync(_hub.Id, Ct)).Repeat == RepeatMode.One);
    }

    [Fact]
    public async Task Shuffle_set_in_Augora_is_shown_on_the_device()
    {
        await _queues.SetShuffleAsync(_hub.Id, true, Ct);

        await Eventually(() => Task.FromResult(_hub.States.Count > 0 && _hub.States[^1].Shuffle));
    }

    [Fact]
    public async Task Move_takes_the_stream_to_the_chosen_player()
    {
        _hub.Press("transfer", _kitchen.Id);

        await Eventually(() => Task.FromResult(_kitchen.Played.Count > 0));
        Assert.Equal("fake:track:1", _kitchen.Played[0]);
        Assert.Equal(PlaybackState.Idle, _hub.State);
    }

    [Fact]
    public async Task Seek_continues_the_item_at_the_chosen_position()
    {
        _hub.Press("seek", position: 90);

        await Eventually(() => Task.FromResult(_hub.Played.Count > 1));
        Assert.Equal(TimeSpan.FromSeconds(90), _hub.Starts[^1]);
    }

    [Fact]
    public async Task The_page_is_told_which_players_it_can_move_to()
    {
        _hub.Press("hello");

        await Eventually(() => Task.FromResult(_hub.States.Count > 0));
        var targets = _hub.States[^1].Players;
        Assert.Equal([_kitchen.Id], targets.Select(t => t.Id));
    }

    [Fact]
    public void The_repeat_button_cycles_off_all_one()
    {
        Assert.Equal(RepeatMode.All, ReceiverBridge.NextRepeat(RepeatMode.Off));
        Assert.Equal(RepeatMode.One, ReceiverBridge.NextRepeat(RepeatMode.All));
        Assert.Equal(RepeatMode.Off, ReceiverBridge.NextRepeat(RepeatMode.One));
    }

    /// <summary>The bridge handles commands in the background.</summary>
    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(20, Ct);
        }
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

    /// <summary>A player with a screen: it reports button presses and records what it is told to show.</summary>
    private sealed class ScreenPlayer(string id) : IPlayer, IReceiverPlayer
    {
        private readonly Lock _lock = new();
        private readonly List<ReceiverState> _states = [];
        private readonly List<string> _played = [];
        private readonly List<TimeSpan> _starts = [];
        private PlaybackState _state = PlaybackState.Idle;

        public string Id { get; } = id;

        public string Name => Id;

        public string ProviderId => "fake";

        public PlayerKind Kind => PlayerKind.Tv;

        public string? Model => null;

        public PlayerFeatures Features => PlayerFeatures.Seek;

        public PlaybackState State
        {
            get { lock (_lock) { return _state; } }
        }

        public IReadOnlyList<TimeSpan> Starts
        {
            get { lock (_lock) { return [.. _starts]; } }
        }

        public IReadOnlyList<string> Played
        {
            get { lock (_lock) { return [.. _played]; } }
        }

        public IReadOnlyList<ReceiverState> States
        {
            get { lock (_lock) { return [.. _states]; } }
        }

        public PlayerStatus Status => new(true, State, 0.5, false,
            State != PlaybackState.Idle && Played is [.., var uri] ? new NowPlayingDto(uri, uri, null, null, false, TimeSpan.Zero, TimeSpan.FromMinutes(3)) : null,
            null);

        public event EventHandler? StatusChanged;

        public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded
        {
            add { }
            remove { }
        }

        public event EventHandler<ReceiverCommand>? ReceiverCommand;

        public void Press(string action, string? target = null, double? position = null) => ReceiverCommand?.Invoke(this, new ReceiverCommand(action, target, position));

        public Task SendReceiverStateAsync(ReceiverState state, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _states.Add(state);
            }

            return Task.CompletedTask;
        }

        public Task PlayAsync(PlayMedia media, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _played.Add(media.ItemUri);
                _starts.Add(media.StartPosition);
                _state = PlaybackState.Playing;
            }

            StatusChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _state = PlaybackState.Idle;
            }

            return Task.CompletedTask;
        }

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
