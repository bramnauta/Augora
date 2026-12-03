using Augora.Contracts;
using Augora.Core;
using Augora.Core.Players;
using Microsoft.Extensions.Logging;
using Sharpcaster;
using Sharpcaster.Channels;
using Sharpcaster.Interfaces;
using Sharpcaster.Models.ChromecastStatus;
using Sharpcaster.Models.Media;

namespace Augora.Players.GoogleCast;

/// <summary>
/// A Google Cast device or group, played through Augora's receiver (or another receiver app, see <see cref="GoogleCastOptions.ReceiverAppId"/>).
/// Keeps a connection open so status changes (also from other apps) are visible immediately.
/// </summary>
internal sealed class CastPlayer : IPlayer, IContinuousStreamPlayer, IReceiverPlayer, IPreloadingPlayer, IAsyncDisposable
{
    private const string Backdrop = "E8C28D3C";

    /// <summary>The channel between Augora and its receiver page: now playing and button state out, button presses in.</summary>
    private const string ReceiverNamespace = "urn:x-cast:com.nauralta.augora";
    private const string MediaNamespace = "urn:x-cast:com.google.cast.media";

    // The receiver asks for the next item this long before the current one ends.
    private const int PreloadSeconds = 20;

    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeSpan _reconnectInterval;
    private readonly string _receiverAppId;
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _stateLock = new();

    private Task? _connectionLoop;
    private ChromecastClient? _client;
    private ChromecastStatus? _receiverStatus;
    private MediaStatus? _mediaStatus;
    private PlayMedia? _current;
    private long? _endedMediaSession;

    // The next item, in the receiver's queue after the current one, and the id the receiver gave it.
    private PlayMedia? _preloaded;
    private long? _preloadedItemId;
    private int _requestId = 1_000_000;
    private PlayerStatus _status = PlayerStatus.Unavailable;

    // Flow mode: the items in the stream that plays, and a clock since the last media status to estimate the position.
    private readonly StreamSegments _segments = new();
    private readonly System.Diagnostics.Stopwatch _sinceMediaStatus = new();
    private Timer? _segmentTimer;
    private string? _shownItem;

    // The item the receiver page shows (the media it was loaded with, or what Augora told it since) and the one that plays now.
    private string? _sentItem;
    private PlayingItem? _playingItem;

    /// <summary>What plays now, as the receiver page shows it. <paramref name="Position"/> is where the item was when this was made.</summary>
    private sealed record PlayingItem(string Uri, string Title, string? Artist, string? Image, TimeSpan? Duration, TimeSpan? Position, bool Continuous, bool Live);

    /// <param name="receiverAppId">The Cast receiver app to play in; its name is what the device shows.</param>
    public CastPlayer(CastDevice device, TimeSpan reconnectInterval, string receiverAppId, ILoggerFactory loggerFactory)
    {
        Device = device;
        _reconnectInterval = reconnectInterval;
        _receiverAppId = receiverAppId;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<CastPlayer>();
    }

    public CastDevice Device { get; private set; }

    public string Id => Device.Id;

    public string Name => Device.Name;

    public string ProviderId => CastPlayerProvider.ProviderId;

    public PlayerKind Kind => Device.Kind;

    public string? Model => Device.Model;

    public PlayerFeatures Features => PlayerFeatures.Volume | PlayerFeatures.Mute | PlayerFeatures.Pause | PlayerFeatures.Seek;

    public PlayerStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event EventHandler? StatusChanged;

    public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded;

    public event EventHandler<ReceiverCommand>? ReceiverCommand;

    public event EventHandler<PlayMedia>? PreloadStarted;

    public void Start() => _connectionLoop ??= Task.Run(() => RunConnectionLoopAsync(_stopping.Token));

    /// <summary>The device moved (new IP or port after a DHCP renewal); reconnect to the new address.</summary>
    public void UpdateDevice(CastDevice device)
    {
        if (device.Host == Device.Host && device.Port == Device.Port && device.Name == Device.Name)
        {
            return;
        }

        _logger.LogInformation("Cast device {Name} moved to {Host}:{Port}", device.Name, device.Host, device.Port);
        Device = device;
        _ = DisconnectAsync();
    }

    public Task PlayAsync(PlayMedia media, CancellationToken cancellationToken) =>
        RunCommandAsync(async client =>
        {
            var app = client.ChromecastStatus?.Application;
            if (app?.AppId != _receiverAppId)
            {
                await client.LaunchApplicationAsync(_receiverAppId, false);
            }

            lock (_stateLock)
            {
                _current = media;
                _preloaded = null;
                _preloadedItemId = null;
                _endedMediaSession = null;
                _segments.Reset(media);
                _sentItem = null; // the receiver page gets the first item too, with its position
            }

            // A continuous stream changes item without the device knowing: check once a second which one plays.
            if (media.Continuous)
            {
                _segmentTimer ??= new Timer(_ => RefreshSegment(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }

            await client.MediaChannel.LoadAsync(ToCastMedia(media), true, []);
        }, cancellationToken);

    public void AddSegment(PlayMedia media, TimeSpan streamOffset) => _segments.Add(media, streamOffset);

    /// <summary>
    /// Puts the next item in the receiver's own queue, after the one that plays: the receiver loads it ahead and goes on to it
    /// without a gap. The queue never holds more than these two; Augora's queue decides what comes next.
    /// </summary>
    public Task PreloadAsync(PlayMedia? next, CancellationToken cancellationToken) =>
        RunCommandAsync(async client =>
        {
            long? previousId;
            long? session;
            string? transportId;
            lock (_stateLock)
            {
                previousId = _preloadedItemId;
                session = _mediaStatus?.MediaSessionId ?? client.MediaStatus?.MediaSessionId;
                var app = _receiverStatus?.Application;
                transportId = app?.AppId == _receiverAppId ? app.TransportId : null;
                _preloaded = session is null || transportId is null ? null : next;
                _preloadedItemId = null;
            }

            if (session is null || transportId is null)
            {
                // Nothing plays in the receiver (yet): the queue starts the next item itself when this one ends.
                return;
            }

            if (previousId is { } stale)
            {
                await SendMediaAsync(client, transportId, new Dictionary<string, object?>
                {
                    ["type"] = "QUEUE_REMOVE",
                    ["mediaSessionId"] = session,
                    ["itemIds"] = new[] { stale },
                });
            }

            if (next is not null)
            {
                await SendMediaAsync(client, transportId, new Dictionary<string, object?>
                {
                    ["type"] = "QUEUE_INSERT",
                    ["mediaSessionId"] = session,
                    ["items"] = new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["media"] = MediaMessage(next),
                            ["autoplay"] = true,
                            ["preloadTime"] = PreloadSeconds,
                        },
                    },
                });
                _logger.LogInformation("{Name} has {Item} queued to follow", Name, next.ItemUri);
            }
        }, cancellationToken);

    /// <summary>A message on the media channel that Sharpcaster has no method for (the queue).</summary>
    private Task SendMediaAsync(ChromecastClient client, string transportId, Dictionary<string, object?> message)
    {
        message["requestId"] = Interlocked.Increment(ref _requestId);
        return client.SendAsync(_logger, MediaNamespace, System.Text.Json.JsonSerializer.Serialize(message), transportId);
    }

    /// <summary>The media of a queue item in the Cast protocol, as <see cref="ToCastMedia"/> makes it for a load.</summary>
    private static Dictionary<string, object?> MediaMessage(PlayMedia media) => new()
    {
        ["contentId"] = media.StreamUrl.ToString(),
        ["contentUrl"] = media.StreamUrl.ToString(),
        ["contentType"] = media.ContentType,
        ["streamType"] = media.IsLive ? "LIVE" : "BUFFERED",
        ["duration"] = media.Continuous ? null : media.Duration?.TotalSeconds,
        ["metadata"] = new Dictionary<string, object?>
        {
            ["metadataType"] = 3, // music track
            ["title"] = media.Title,
            ["artist"] = media.Subtitle,
            ["images"] = media.ImageUrl is null ? Array.Empty<object>() : new object[] { new Dictionary<string, object?> { ["url"] = media.ImageUrl } },
        },
    };

    public Task PauseAsync(CancellationToken cancellationToken) =>
        RunCommandAsync(client => client.MediaChannel.PauseAsync(), cancellationToken);

    public Task ResumeAsync(CancellationToken cancellationToken) =>
        RunCommandAsync(client => client.MediaChannel.PlayAsync(), cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        RunCommandAsync(async client =>
        {
            lock (_stateLock)
            {
                _current = null;
                _preloaded = null;
                _preloadedItemId = null;
            }

            if (client.MediaStatus is not null)
            {
                await client.MediaChannel.StopAsync();
            }
        }, cancellationToken);

    public Task SetVolumeAsync(double level, CancellationToken cancellationToken) =>
        RunCommandAsync(client => client.ReceiverChannel.SetVolume(Math.Clamp(level, 0, 1)), cancellationToken);

    public Task SetMutedAsync(bool muted, CancellationToken cancellationToken) =>
        RunCommandAsync(client => client.ReceiverChannel.SetMute(muted), cancellationToken);

    /// <summary>The receiver seeks itself, with byte ranges on the stream (also what the device's own screen does).</summary>
    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken) =>
        RunCommandAsync(client =>
        {
            TimeSpan start;
            lock (_stateLock)
            {
                start = _current?.StartPosition ?? TimeSpan.Zero;
            }

            return client.MediaChannel.SeekAsync(Math.Max(0, (position - start).TotalSeconds));
        }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        if (_segmentTimer is not null)
        {
            await _segmentTimer.DisposeAsync();
        }

        await DisconnectAsync();
        if (_connectionLoop is not null)
        {
            await _connectionLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stopping.Dispose();
        _commandLock.Dispose();
    }

    private async Task RunCommandAsync(Func<ChromecastClient, Task> command, CancellationToken cancellationToken)
    {
        await _commandLock.WaitAsync(cancellationToken);
        try
        {
            var client = _client ?? throw new AugoraException(ErrorCodes.PlayerUnavailable, $"'{Name}' is not connected.", 409);
            try
            {
                await command(client).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }
            catch (Exception ex) when (IsConnectionLost(ex, cancellationToken))
            {
                // The connection died without us noticing (broken pipe): drop it, wait for the connection loop to
                // reconnect and try the command once more on the fresh connection.
                _logger.LogInformation(ex, "Connection to Cast device {Name} was lost, reconnecting", Name);
                await DisconnectAsync();
                client = await WaitForClientAsync(TimeSpan.FromSeconds(15), cancellationToken)
                    ?? throw new AugoraException(ErrorCodes.PlayerUnavailable, $"'{Name}' is not connected.", 409, ex);
                try
                {
                    await command(client).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                }
                catch (Exception retry) when (IsConnectionLost(retry, cancellationToken))
                {
                    await DisconnectAsync();
                    throw new AugoraException(ErrorCodes.PlaybackFailed, $"'{Name}' lost the connection.", 502, retry);
                }
            }
        }
        catch (TimeoutException ex)
        {
            throw new AugoraException(ErrorCodes.PlaybackFailed, $"'{Name}' did not respond.", 504, ex);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    /// <summary>
    /// The connection died while a command was waiting. Sharpcaster reports that as a canceled task, which is not
    /// the caller giving up (that is <paramref name="cancellationToken"/>).
    /// </summary>
    private static bool IsConnectionLost(Exception ex, CancellationToken cancellationToken) =>
        ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException
        || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    private async Task<ChromecastClient?> WaitForClientAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_client is { } client)
            {
                return client;
            }

            await Task.Delay(250, cancellationToken);
        }

        return _client;
    }

    private async Task RunConnectionLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var client = new ChromecastClient(_loggerFactory.CreateLogger<ChromecastClient>());
                client.Disconnected += (_, _) => disconnected.TrySetResult();
                client.ReceiverChannel.ReceiverStatusChanged += (_, status) => OnReceiverStatus(status);
                client.MediaChannel.StatusChanged += (_, status) => OnMediaStatus(status);
                // Speakers added to or removed from the session on the device itself (a Nest Hub's screen, Google Home).
                client.MultiZoneChannel.StatusChanged += (_, zone) => _logger.LogInformation("Cast device {Name} multizone status: {Status}",
                    Name, System.Text.Json.JsonSerializer.Serialize(zone, Sharpcaster.Extensions.SharpcasteSerializationContext.Default.MultiZoneStatus));
                client.MultiZoneChannel.DeviceUpdated += (_, device) => _logger.LogInformation("Cast device {Name} multizone device updated: {Device} ({Id})",
                    Name, device.Name, device.DeviceId);

                var status = await client.ConnectChromecast(Device.ToReceiver()).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                RegisterReceiverChannel(client);
                _client = client;
                _logger.LogInformation("Connected to Cast device {Name} at {Host}:{Port}", Name, Device.Host, Device.Port);
                OnReceiverStatus(status);

                await disconnected.Task.WaitAsync(cancellationToken);
                _logger.LogInformation("Cast device {Name} disconnected", Name);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Connecting to Cast device {Name} at {Host}:{Port} failed", Name, Device.Host, Device.Port);
            }

            await DisconnectAsync();
            await Task.Delay(_reconnectInterval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task DisconnectAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        lock (_stateLock)
        {
            _receiverStatus = null;
            _mediaStatus = null;
        }

        UpdateStatus();
        if (client is null)
        {
            return;
        }

        try
        {
            await client.DisconnectAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disconnecting from {Name} failed", Name);
        }
    }

    private void OnReceiverStatus(ChromecastStatus? status)
    {
        string? changed = null;
        lock (_stateLock)
        {
            // No status (an idle device after a stop from Google Home) keeps what is known; the status is still published,
            // because being connected is what makes the player available.
            var before = _receiverStatus?.Application;
            _receiverStatus = status ?? _receiverStatus;
            var after = _receiverStatus?.Application;

            // Another app, or our app stopped or started again: the last media status belonged to the old session.
            if (before?.SessionId != after?.SessionId)
            {
                _mediaStatus = null;
                changed = after is null ? "no app" : $"{after.DisplayName} ({after.AppId}, session {after.SessionId}, transport {after.TransportId})";
            }
        }

        if (changed is not null)
        {
            _logger.LogInformation("Cast device {Name} now runs {App}", Name, changed);
        }

        UpdateStatus();
    }

    private void OnMediaStatus(MediaStatus? status)
    {
        PlaybackEndReason? ended = null;
        PlayMedia? wentOn = null;
        var waitForNext = false;
        lock (_stateLock)
        {
            _mediaStatus = status;
            _sinceMediaStatus.Restart();

            if (_preloaded is { } next && status is not null)
            {
                var url = next.StreamUrl.ToString();
                // The id the receiver gave the queued item, to remove it again when the queue changes.
                if (_preloadedItemId is null && status.Items?.FirstOrDefault(i => i.Media?.ContentId == url || i.Media?.ContentUrl == url)?.ItemId is { } itemId)
                {
                    _preloadedItemId = itemId;
                }

                // The receiver went on to the queued item by itself.
                if (status.Media?.ContentId == url || status.Media?.ContentUrl == url
                    || _preloadedItemId is { } queued && status.CurrentItemId == queued)
                {
                    wentOn = next;
                    _current = next;
                    _preloaded = null;
                    _preloadedItemId = null;
                    _endedMediaSession = null;
                    _segments.Reset(next);
                }
            }

            // Idle with a reason means the media stopped by itself; report it once per media session.
            if (wentOn is null
                && status is { PlayerState: PlayerStateType.Idle, IdleReason: { } reason }
                && _current is not null
                && _endedMediaSession != status.MediaSessionId
                && reason is "FINISHED" or "ERROR")
            {
                _endedMediaSession = status.MediaSessionId;
                ended = reason == "FINISHED" ? PlaybackEndReason.Finished : PlaybackEndReason.Error;

                // With an item queued, the receiver may still go on to it: give it a moment before the end counts.
                waitForNext = ended == PlaybackEndReason.Finished && _preloaded is not null;
            }
        }

        UpdateStatus();
        if (wentOn is not null)
        {
            _logger.LogInformation("{Name} went on to the queued {Item}", Name, wentOn.ItemUri);
            PreloadStarted?.Invoke(this, wentOn);
        }

        if (ended is { } endReason)
        {
            if (waitForNext)
            {
                _ = ReportEndUnlessQueuedStartsAsync();
                return;
            }

            _logger.LogInformation("Playback on {Name} ended: {Reason}", Name, endReason);
            PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(endReason));
        }
    }

    private async Task ReportEndUnlessQueuedStartsAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool stillWaiting;
        lock (_stateLock)
        {
            // Started meanwhile (the status cleared _preloaded), or Augora played something else.
            stillWaiting = _preloaded is not null && _mediaStatus?.PlayerState is null or PlayerStateType.Idle;
            if (stillWaiting)
            {
                _preloaded = null;
                _preloadedItemId = null;
            }
        }

        if (stillWaiting)
        {
            _logger.LogInformation("Playback on {Name} ended and the queued item did not start", Name);
            PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(PlaybackEndReason.Finished));
        }
    }

    private void UpdateStatus()
    {
        PlayingItem? toShow = null;
        lock (_stateLock)
        {
            _status = BuildStatus();

            // A continuous stream changes item without the device knowing: tell the receiver page what plays now. Other
            // items (also the queued one the receiver went on to) carry their own metadata.
            if (_playingItem is { Continuous: true } playing && playing.Uri != _sentItem)
            {
                _sentItem = playing.Uri;
                toShow = playing;
            }
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
        if (toShow is { } item)
        {
            _ = SendToReceiverAsync(new Dictionary<string, object?>
            {
                ["type"] = "nowPlaying",
                ["uri"] = item.Uri,
                ["title"] = item.Title,
                ["artist"] = item.Artist,
                ["image"] = item.Image,
            });
        }
    }

    public Task SendReceiverStateAsync(ReceiverState state, CancellationToken cancellationToken) =>
        SendToReceiverAsync(new Dictionary<string, object?>
        {
            ["type"] = "state",
            ["shuffle"] = state.Shuffle,
            ["repeat"] = state.Repeat.ToString(),
            ["players"] = state.Players.Select(p => new Dictionary<string, object?> { ["id"] = p.Id, ["name"] = p.Name, ["kind"] = p.Kind.ToString() }).ToList(),
        });

    private async Task SendToReceiverAsync(Dictionary<string, object?> message)
    {
        ChromecastClient? client;
        string? transportId;
        lock (_stateLock)
        {
            client = _client;
            var app = _receiverStatus?.Application;
            transportId = app?.AppId == _receiverAppId ? app.TransportId : null;
        }

        if (client is null || transportId is null)
        {
            return;
        }

        try
        {
            await client.SendAsync(_logger, ReceiverNamespace, System.Text.Json.JsonSerializer.Serialize(message), transportId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Sending {Type} to the receiver of {Name} failed", message["type"], Name);
        }
    }

    private void OnReceiverMessage(string payload)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("kind", out var kind) && kind.GetString() == "command" && root.TryGetProperty("action", out var action) && action.GetString() is { } name)
            {
                var target = root.TryGetProperty("target", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null;
                double? position = root.TryGetProperty("position", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Number ? p.GetDouble() : null;
                ReceiverCommand?.Invoke(this, new ReceiverCommand(name, target, position));
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            _logger.LogDebug(ex, "Ignoring a malformed message from the receiver of {Name}", Name);
        }
    }

    /// <summary>
    /// Makes the client listen to the receiver page's channel. Sharpcaster has no public way to add a channel, so it is put
    /// in its list; when that fails the buttons on the receiver do not work, and everything else does.
    /// </summary>
    private void RegisterReceiverChannel(ChromecastClient client)
    {
        try
        {
            var channel = new ReceiverChannel(_loggerFactory.CreateLogger("Augora.CastReceiver"), OnReceiverMessage) { Client = client };
            var field = typeof(ChromecastClient).GetField("<Channels>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Sharpcaster has no channel list.");
            var channels = ((IEnumerable<IChromecastChannel>)field.GetValue(client)!).ToList();

            // Sharpcaster drops the whole connection on any CLOSE, also the one of a receiver app that stops or is
            // replaced; that is a virtual connection, and the device itself is still there.
            var close = new ConnectionCloseChannel(_loggerFactory.CreateLogger("Augora.CastConnection"), Name) { Client = client };
            var index = channels.FindIndex(c => c is ConnectionChannel);
            if (index >= 0)
            {
                channels[index] = close;
            }

            channels.Add(channel);
            field.SetValue(client, channels);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Reflection.TargetException or InvalidCastException or NullReferenceException)
        {
            _logger.LogWarning(ex, "The buttons on the receiver of {Name} will not work", Name);
        }
    }

    /// <summary>
    /// A CLOSE on the connection channel ends one virtual connection (to a receiver app), not the device connection.
    /// Whether the device is still there is checked with a status request; only when it does not answer the client goes.
    /// </summary>
    private sealed class ConnectionCloseChannel(ILogger closeLogger, string deviceName) : ConnectionChannel(closeLogger)
    {
        private readonly ILogger _log = closeLogger;

        public override async void OnMessageReceived(string messagePayload, string type)
        {
            if (type != "CLOSE")
            {
                return;
            }

            var client = Client as ChromecastClient;
            _log.LogInformation("{Device}: a connection was closed by the device: {Payload}", deviceName, messagePayload);
            try
            {
                if (client is not null)
                {
                    await client.ReceiverChannel.GetChromecastStatusAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    _log.LogInformation("{Device} still answers; the connection stays", deviceName);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ex is TaskCanceledException)
            {
                _log.LogInformation(ex, "{Device} does not answer after the close; disconnecting", deviceName);
                if (client is not null)
                {
                    await client.DisconnectAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private sealed class ReceiverChannel(ILogger logger, Action<string> onMessage) : ChromecastChannel(ReceiverNamespace, logger, false)
    {
        public override void OnMessageReceived(string messagePayload, string type) => onMessage(messagePayload);
    }

    private PlayerStatus BuildStatus()
    {
        // Connected is available, also when the device reports no receiver status: a device that was stopped from
        // Google Home has no app and may say nothing at all, and that is an idle device, not an unavailable one.
        if (_client is null)
        {
            return PlayerStatus.Unavailable;
        }

        var volume = _receiverStatus?.Volume;
        var app = _receiverStatus?.Application;
        var isOurs = app?.AppId == _receiverAppId
            && _current is not null
            && (_mediaStatus?.Media is null || _mediaStatus.Media.ContentUrl == _current.StreamUrl.ToString() || _mediaStatus.Media.ContentId == _current.StreamUrl.ToString());

        string? external = app is null || app.AppId == Backdrop || isOurs ? null : app.DisplayName;

        // No app (stopped from Google Home) or the backdrop: nothing plays, whatever the last media status said.
        var state = app is null || app.AppId == Backdrop ? PlaybackState.Idle : _mediaStatus?.PlayerState switch
        {
            PlayerStateType.Playing => PlaybackState.Playing,
            PlayerStateType.Paused => PlaybackState.Paused,
            PlayerStateType.Buffering or PlayerStateType.Loading => PlaybackState.Buffering,
            _ => PlaybackState.Idle,
        };

        NowPlayingDto? nowPlaying = null;
        if (isOurs && _current is { } current && state != PlaybackState.Idle)
        {
            // The device reports its time only on changes: count on from there, so every status has a current position.
            var streamPosition = StreamPosition(state);
            TimeSpan? position = streamPosition is { } played ? current.ItemPosition(played) : null;
            if (current.Continuous && streamPosition is { } inStream && _segments.At(inStream) is { } segment)
            {
                current = segment.Media;
                position = segment.Position;
            }

            _shownItem = current.ItemUri;
            _playingItem = new PlayingItem(current.ItemUri, current.Title, current.Subtitle, current.ImageUrl, current.Duration, position, _current?.Continuous == true, current.IsLive);
            nowPlaying = new NowPlayingDto(
                current.ItemUri,
                current.Title,
                current.Subtitle,
                // The UI shows this: relative server artwork works through the UI's url, unlike the LAN url.
                current.ImagePath ?? current.ImageUrl,
                current.IsLive,
                position,
                current.Duration);
        }
        else if (external is not null && _mediaStatus?.Media?.Metadata is { } metadata)
        {
            nowPlaying = new NowPlayingDto(null, metadata.Title ?? external, metadata.SubTitle, metadata.Images?.FirstOrDefault()?.Url, false, null, null);
        }

        return new PlayerStatus(true, state, volume?.Level ?? 0, volume?.Muted ?? false, nowPlaying, external);
    }

    /// <summary>The device's position in the stream: the last reported time plus the time played since.</summary>
    private TimeSpan? StreamPosition(PlaybackState state) =>
        _mediaStatus is { } media
            ? TimeSpan.FromSeconds(media.CurrentTime) + (state == PlaybackState.Playing ? _sinceMediaStatus.Elapsed : TimeSpan.Zero)
            : null;

    /// <summary>Publishes the status when the item at the stream position changed (flow mode).</summary>
    private void RefreshSegment()
    {
        string? playing;
        lock (_stateLock)
        {
            if (_current is not { Continuous: true } || StreamPosition(_status.State) is not { } position)
            {
                return;
            }

            playing = _segments.At(position)?.Media.ItemUri;
        }

        if (playing != _shownItem)
        {
            UpdateStatus();
        }
    }

    private static Media ToCastMedia(PlayMedia media) => new()
    {
        ContentUrl = media.StreamUrl.ToString(),
        ContentId = media.StreamUrl.ToString(),
        ContentType = media.ContentType,
        StreamType = media.IsLive ? StreamType.Live : StreamType.Buffered,
        // A continuous stream is as long as the queue; the device must not stop after the first item's length.
        Duration = media.Continuous ? null : media.Duration?.TotalSeconds,
        Metadata = new MusicTrackMetadata
        {
            MetadataType = MetadataType.Music,
            Title = media.Title,
            Artist = media.Subtitle,
            Images = media.ImageUrl is null ? [] : [new Image { Url = media.ImageUrl }],
        },
    };
}
