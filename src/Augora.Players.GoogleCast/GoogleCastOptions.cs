using Augora.Contracts;

namespace Augora.Players.GoogleCast;

public sealed class GoogleCastOptions
{
    public const string SectionName = "Players:GoogleCast";

    public bool Enabled { get; set; } = true;

    /// <summary>mDNS discovery; turn off when the speakers are only reachable as manual devices.</summary>
    public bool Discovery { get; set; } = true;

    public TimeSpan DiscoveryInterval { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan ReconnectInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The Cast receiver app; devices show its name. The default is Augora's own receiver, a Custom Receiver that
    /// loads <c>https://music.huizenauta.nl/receiver/</c>. Set it to <c>CC1AD845</c> for Google's Default Media Receiver,
    /// or to your own application id to serve the page (<c>/receiver/</c> on this server) from another address.
    /// </summary>
    public string ReceiverAppId { get; set; } = "1A2902C3";

    /// <summary>
    /// Devices known from elsewhere, e.g. discovered by the Aspire AppHost for a container that mDNS cannot reach.
    /// They get the same player ids as when discovered, unlike devices added in the UI.
    /// </summary>
    public List<CastDeviceOptions> Devices { get; set; } = [];
}

/// <param name="Id">The Cast device id from mDNS (the <c>id</c> TXT record).</param>
public sealed record CastDeviceOptions(string Id, string Name, string Host, int Port, PlayerKind Kind, string? Model)
{
    public CastDeviceOptions()
        : this("", "", "", 8009, PlayerKind.Speaker, null)
    {
    }
}
