using System.Collections.Concurrent;
using System.Text.Json;
using Augora.Contracts;
using Augora.Core.Queue;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Augora.Core.Players;

/// <summary>A player whose device shows Augora's own receiver page, which sends the user's taps on its buttons back.</summary>
public interface IReceiverPlayer
{
    /// <summary>The user pressed a button on the device's screen.</summary>
    event EventHandler<ReceiverCommand>? ReceiverCommand;

    /// <summary>Tells the receiver page what its buttons show: shuffle, repeat and where the stream can be moved to.</summary>
    Task SendReceiverStateAsync(ReceiverState state, CancellationToken cancellationToken);
}

/// <param name="Action">
/// <c>hello</c> (the page is ready), <c>next</c>, <c>previous</c>, <c>shuffle</c>, <c>repeat</c>, <c>seek</c> or <c>transfer</c>; and for a move
/// started in Google Home: <c>handoffOut</c> (this device is about to be moved away) and <c>handoffIn</c> (this device takes over).
/// </param>
/// <param name="Target">
/// For <c>transfer</c>: the player or group to move the stream to. For <c>repeat</c>: the mode the device asks for
/// (<c>Off</c>, <c>All</c> or <c>One</c>); without it the mode goes to the next one.
/// </param>
/// <param name="Position">For <c>seek</c>: where in the item to continue, in seconds.</param>
public sealed record ReceiverCommand(string Action, string? Target = null, double? Position = null);

public sealed record ReceiverTarget(string Id, string Name, PlayerKind Kind);

public sealed record ReceiverState(bool Shuffle, RepeatMode Repeat, IReadOnlyList<ReceiverTarget> Players);

/// <summary>
/// Connects the buttons on a Cast receiver page to the queue of its player, and keeps what they show up to date.
/// </summary>
public sealed class ReceiverBridge(PlayerManager players, QueueManager queues, ILogger<ReceiverBridge> logger) : IHostedService
{
    private readonly ConcurrentDictionary<string, string> _sent = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _watched = new(StringComparer.OrdinalIgnoreCase);

    // One send at a time per player, reading the queue inside: an older send can never overtake a newer one.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sending = new(StringComparer.OrdinalIgnoreCase);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        players.StatusChanged += OnStatusChanged;
        queues.QueueChanged += OnQueueChanged;
        foreach (var player in players.Players)
        {
            Watch(player);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        players.StatusChanged -= OnStatusChanged;
        queues.QueueChanged -= OnQueueChanged;
        return Task.CompletedTask;
    }

    /// <summary>Shuffle or repeat changed in Augora itself: the device's buttons show it too.</summary>
    private void OnQueueChanged(object? sender, QueueDto queue)
    {
        if (players.Players.FirstOrDefault(p => p.Id.Equals(queue.PlayerId, StringComparison.OrdinalIgnoreCase)) is { } player
            && Watch(player)
            && player.Status.Available)
        {
            _ = SendStateAsync(player, force: false);
        }
    }

    private void OnStatusChanged(object? sender, IPlayer player)
    {
        if (Watch(player) && player.Status.Available)
        {
            _ = SendStateAsync(player, force: false);
        }
    }

    /// <summary>Starts listening to the buttons of the player. Returns whether it has a receiver page.</summary>
    private bool Watch(IPlayer player)
    {
        if (player is not IReceiverPlayer receiver)
        {
            return false;
        }

        if (_watched.TryAdd(player.Id, 0))
        {
            receiver.ReceiverCommand += (_, command) => _ = HandleAsync(player, command);
        }

        return true;
    }

    private async Task HandleAsync(IPlayer player, ReceiverCommand command)
    {
        try
        {
            switch (command.Action)
            {
                case "hello":
                    break;
                case "next":
                    await queues.NextAsync(player.Id, CancellationToken.None);
                    break;
                case "previous":
                    await queues.PreviousAsync(player.Id, CancellationToken.None);
                    break;
                case "shuffle":
                    var queue = await queues.GetQueueAsync(player.Id, CancellationToken.None);
                    await queues.SetShuffleAsync(player.Id, !queue.Shuffle, CancellationToken.None);
                    break;
                case "repeat":
                    var current = (await queues.GetQueueAsync(player.Id, CancellationToken.None)).Repeat;
                    var wanted = Enum.TryParse<RepeatMode>(command.Target, ignoreCase: true, out var asked) ? asked : NextRepeat(current);
                    await queues.SetRepeatAsync(player.Id, wanted, CancellationToken.None);
                    break;
                case "handoffOut":
                    await queues.PrepareHandoffAsync(player.Id, CancellationToken.None);
                    return;
                case "handoffIn":
                    if (!await queues.CompleteHandoffAsync(player.Id, CancellationToken.None))
                    {
                        logger.LogInformation("{Player} was moved to by Google Home, but nothing was waiting to be moved", player.Name);
                    }

                    break;
                case "seek" when command.Position is { } seconds and >= 0:
                    await queues.SeekAsync(player.Id, TimeSpan.FromSeconds(seconds), CancellationToken.None);
                    break;
                case "transfer" when !string.IsNullOrEmpty(command.Target):
                    await queues.TransferAsync(player.Id, command.Target, CancellationToken.None);
                    break;
                default:
                    logger.LogDebug("Ignoring receiver command {Action} from {Player}", command.Action, player.Name);
                    return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Receiver command {Action} on {Player} failed", command.Action, player.Name);
        }

        // The buttons show the result; the receiver that said hello needs it even when nothing changed.
        await SendStateAsync(player, force: command.Action == "hello");
    }

    /// <summary>Off, then all, then one: the order of the repeat button.</summary>
    public static RepeatMode NextRepeat(RepeatMode mode) => mode switch
    {
        RepeatMode.Off => RepeatMode.All,
        RepeatMode.All => RepeatMode.One,
        _ => RepeatMode.Off,
    };

    private async Task SendStateAsync(IPlayer player, bool force)
    {
        if (player is not IReceiverPlayer receiver)
        {
            return;
        }

        var gate = _sending.GetOrAdd(player.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var queue = await queues.GetQueueAsync(player.Id, CancellationToken.None);
            var targets = players.Players
                .Where(p => p.Status.Available && !p.Id.Equals(player.Id, StringComparison.OrdinalIgnoreCase))
                .Select(p => new ReceiverTarget(p.Id, p.Name, p.Kind))
                .ToList();
            var state = new ReceiverState(queue.Shuffle, queue.Repeat, targets);

            var key = JsonSerializer.Serialize(state);
            if (!force && _sent.TryGetValue(player.Id, out var last) && last == key)
            {
                return;
            }

            _sent[player.Id] = key;
            await receiver.SendReceiverStateAsync(state, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Sending the receiver state to {Player} failed", player.Name);
            _sent.TryRemove(player.Id, out _);
        }
        finally
        {
            gate.Release();
        }
    }
}
