// -----------------------------------------------------------------------------
// File: MikroTikCredentialOptions.cs
//
// Description:
// One RouterOS API username/password pair bound from the Mikrotik:Credentials
// array. Sets are tried in configured order until one authenticates.
//
// -----------------------------------------------------------------------------

namespace MikrotikWorker.Configuration;

/// <summary>
/// A single shared RouterOS API credential set from <c>Mikrotik:Credentials</c>.
/// </summary>
public sealed class MikroTikCredentialOptions
{
    /// <summary>RouterOS API username. Never log.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>RouterOS API password. Never log.</summary>
    public string Password { get; set; } = string.Empty;
}
