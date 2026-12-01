// -----------------------------------------------------------------------------
// File: MikroTikOptions.cs
//
// Description:
// Options bound from the "Mikrotik" configuration section for shared RouterOS API
// credential sets (tried in order), default port, and connect timeouts. Device addresses come from
// scheduled CSV rows, not this section. Mikrotik:Enabled gates API connectivity
// independently of FirmwareUpgrade:Enabled (which only controls upgrade stages).
//
// -----------------------------------------------------------------------------

namespace MikrotikWorker.Configuration;

/// <summary>
/// Global MikroTik RouterOS API integration settings.
/// Device addresses come from scheduled CSV rows; credential sets are shared for all routers.
/// </summary>
/// <remarks>
/// <c>Mikrotik:Enabled</c> and <c>FirmwareUpgrade:Enabled</c> are independent kill-switches.
/// Disabling MikroTik prevents connections; disabling firmware upgrade still allows connect/
/// assessment but refuses fetch/install/reboot (jobs report Failed).
/// </remarks>
public sealed class MikroTikOptions
{
    /// <summary>Configuration section name: <c>Mikrotik</c>.</summary>
    public const string SectionName = "Mikrotik";

    /// <summary>
    /// When false, the worker does not attempt device connections.
    /// Independent of <c>FirmwareUpgrade:Enabled</c>. Defaults to <c>false</c> when omitted.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Shared RouterOS API credential sets used for every scheduled router, tried in order
    /// until one authenticates. At least one complete set is required when <see cref="Enabled"/> is true.
    /// </summary>
    public List<MikroTikCredentialOptions> Credentials { get; set; } = [];

    /// <summary>
    /// Default RouterOS API TCP port used when a device connection omits an explicit port.
    /// Default: 8728.
    /// </summary>
    public int Port { get; set; } = 8728;

    /// <summary>
    /// Timeout applied to the TCP connect and login handshake.
    /// Default: 10 seconds.
    /// </summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reserved for future reconnect / retry behaviour between device jobs.
    /// Default: 30 seconds.
    /// </summary>
    public TimeSpan ReconnectInterval { get; set; } = TimeSpan.FromSeconds(30);
}
