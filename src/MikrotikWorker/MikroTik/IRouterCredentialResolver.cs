// -----------------------------------------------------------------------------
// File: IRouterCredentialResolver.cs
//
// Description:
// Credential resolution for scheduled router jobs. CSV rows never supply
// passwords; the production resolver returns the shared Mikrotik:Credentials
// sets in configured order so callers can fall back on authentication failure.
//
// -----------------------------------------------------------------------------

using Microsoft.Extensions.Options;
using MikrotikWorker.Configuration;
using MikrotikWorker.Scheduling;

namespace MikrotikWorker.MikroTik;

/// <summary>
/// Resolves RouterOS API credentials for a scheduled job.
/// Credentials must not come from CSV files.
/// </summary>
internal interface IRouterCredentialResolver
{
    /// <summary>
    /// Returns the credential sets for <paramref name="job"/> in the order they should be tried,
    /// or an empty list when none are available.
    /// </summary>
    ValueTask<IReadOnlyList<RouterCredentials>> ResolveAsync(
        MikrotikScheduledJob job,
        CancellationToken cancellationToken);
}

/// <summary>
/// Username/password for a single RouterOS API connection. Never log these values.
/// </summary>
/// <param name="Username">RouterOS API username.</param>
/// <param name="Password">RouterOS API password.</param>
internal sealed record RouterCredentials(string Username, string Password);

/// <summary>
/// Returns the shared credential sets from <see cref="MikroTikOptions"/> for every router.
/// </summary>
internal sealed class AppSettingsRouterCredentialResolver(IOptions<MikroTikOptions> options)
    : IRouterCredentialResolver
{
    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RouterCredentials>> ResolveAsync(
        MikrotikScheduledJob job,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(GetConfiguredCredentials(options.Value));
    }

    /// <summary>
    /// Returns the complete credential sets from <paramref name="settings"/> in configured order.
    /// Sets with a whitespace username or null/empty password are skipped.
    /// </summary>
    internal static IReadOnlyList<RouterCredentials> GetConfiguredCredentials(MikroTikOptions settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        List<RouterCredentials> credentials = [];
        foreach (MikroTikCredentialOptions? credential in settings.Credentials ?? [])
        {
            if (credential is null
                || string.IsNullOrWhiteSpace(credential.Username)
                || string.IsNullOrEmpty(credential.Password))
            {
                continue;
            }

            credentials.Add(new RouterCredentials(credential.Username, credential.Password));
        }

        return credentials;
    }
}
