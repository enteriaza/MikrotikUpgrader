// -----------------------------------------------------------------------------
// File: MikroTikOptionsValidator.cs
//
// Description:
// IValidateOptions for MikroTikOptions. Always validates port and timeouts;
// at least one complete credential set is required only when Mikrotik:Enabled is true.
//
// -----------------------------------------------------------------------------

using Microsoft.Extensions.Options;

namespace MikrotikWorker.Configuration;

/// <summary>
/// Validates <see cref="MikroTikOptions"/> at options bind / host start.
/// </summary>
internal sealed class MikroTikOptionsValidator : IValidateOptions<MikroTikOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, MikroTikOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.Port is < 1 or > 65535)
        {
            errors.Add($"Mikrotik:Port '{options.Port}' must be between 1 and 65535.");
        }

        if (options.ConnectionTimeout <= TimeSpan.Zero)
        {
            errors.Add("Mikrotik:ConnectionTimeout must be greater than zero.");
        }

        if (options.ReconnectInterval <= TimeSpan.Zero)
        {
            errors.Add("Mikrotik:ReconnectInterval must be greater than zero.");
        }

        if (options.Enabled)
        {
            IReadOnlyList<MikroTikCredentialOptions?> credentials = options.Credentials ?? [];
            if (credentials.Count == 0)
            {
                errors.Add("Mikrotik:Credentials must contain at least one credential set when Mikrotik:Enabled is true.");
            }

            for (int i = 0; i < credentials.Count; i++)
            {
                MikroTikCredentialOptions? credential = credentials[i];
                if (string.IsNullOrWhiteSpace(credential?.Username))
                {
                    errors.Add($"Mikrotik:Credentials:{i}:Username must be configured when Mikrotik:Enabled is true.");
                }

                if (string.IsNullOrEmpty(credential?.Password))
                {
                    errors.Add($"Mikrotik:Credentials:{i}:Password must be configured when Mikrotik:Enabled is true.");
                }
            }
        }

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }
}
