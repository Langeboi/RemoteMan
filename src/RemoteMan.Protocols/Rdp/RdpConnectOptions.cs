namespace RemoteMan.Protocols.Rdp;

/// <summary>How a session connects beyond the entry's own settings.</summary>
public sealed record RdpConnectOptions(bool FullScreen = false, bool AutoReconnect = true, ResolvedCredential? GatewayCredential = null,
    string? Title = null, bool OwnFullScreenWindow = false);
