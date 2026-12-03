// -----------------------------------------------------------------------------
// File: OspfPreflightAuditor.cs
//
// Description:
// Read-only fleet OSPF pre-flight. For each router it runs the same OSPF usage
// gate the upgrade executor runs (active neighbours / foreign LSAs) and, when
// OSPF is in use, captures the config and builds the migration plan without
// persisting or applying anything. Every RouterOS command goes through
// ReadOnlyTikConnection, which refuses anything that is not a print.
//
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MikrotikWorker.Assessment;
using MikrotikWorker.Configuration;
using MikrotikWorker.MikroTik;
using tik4net;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// What the upgrade workflow would do with a router, based on the pre-flight reads.
/// </summary>
internal enum OspfPreflightDisposition
{
    /// <summary>OSPF is not in use; the upgrade proceeds without OSPF migration.</summary>
    UpgradeWithoutMigration,

    /// <summary>OSPF is in use and the migration plan validates; the upgrade would migrate OSPF.</summary>
    UpgradeWithMigration,

    /// <summary>OSPF is in use but the plan fails validation; RouterOS 7 would not be attempted.</summary>
    BlockedPlanInvalid,

    /// <summary>OSPF is in use but the configuration could not be captured; RouterOS 7 would not be attempted.</summary>
    BlockedCaptureFailed,

    /// <summary>OSPF usage could not be determined; RouterOS 7 would not be attempted.</summary>
    BlockedDetectionFailed,

    /// <summary>The router could not be reached or logged into.</summary>
    Unreachable,

    /// <summary>The CSV row was invalid or a duplicate; no connection was made.</summary>
    SkippedInput,

    /// <summary>The run was cancelled or hit its deadline before this router finished.</summary>
    Cancelled,
}

/// <summary>
/// Pre-flight result for one CSV row.
/// </summary>
internal sealed class OspfPreflightRecord
{
    /// <summary>CSV input row.</summary>
    public required LiveAuditRouterInput Input { get; init; }

    /// <summary>What the upgrade would do.</summary>
    public required OspfPreflightDisposition Disposition { get; init; }

    /// <summary>RouterOS identity, when read.</summary>
    public string? Identity { get; init; }

    /// <summary>Installed RouterOS version, when read.</summary>
    public string? RouterOsVersion { get; init; }

    /// <summary>OSPF usage gate status, when detection ran.</summary>
    public OspfPresenceStatus? OspfUsage { get; init; }

    /// <summary>OSPF neighbour rows seen.</summary>
    public int Neighbours { get; init; }

    /// <summary>Neighbours in any state other than Down.</summary>
    public int ActiveNeighbours { get; init; }

    /// <summary>LSA rows seen.</summary>
    public int Lsas { get; init; }

    /// <summary>LSAs originated by another router.</summary>
    public int ForeignLsas { get; init; }

    /// <summary>Enabled OSPF network/interface-template entries; null when not counted.</summary>
    public int? ConfiguredOspfEntries { get; init; }

    /// <summary>Machine-readable failure codes (planner codes, <c>CaptureFailed</c>, <c>DetectionFailed</c>).</summary>
    public IReadOnlyList<string> FailureCodes { get; init; } = [];

    /// <summary>Advisory warnings that do not block the upgrade.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Human-readable detail.</summary>
    public string? Detail { get; init; }

    /// <summary>Planner inputs and errors for a router blocked on plan validation; null otherwise.</summary>
    public string? PlanDiagnostics { get; init; }

    /// <summary>Print commands sent to the router.</summary>
    public IReadOnlyList<string> CommandsIssued { get; init; } = [];

    /// <summary>Time spent on this router.</summary>
    public TimeSpan Duration { get; init; }
}

/// <summary>
/// Fleet pre-flight report.
/// </summary>
internal sealed class OspfPreflightReport
{
    /// <summary>Per-row results ordered by CSV row.</summary>
    public required IReadOnlyList<OspfPreflightRecord> Routers { get; init; }

    /// <summary>UTC start time.</summary>
    public required DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>UTC finish time.</summary>
    public required DateTimeOffset FinishedAtUtc { get; init; }

    /// <summary>True when every router finished without cancellation.</summary>
    public bool Completed => Routers.All(static r => r.Disposition != OspfPreflightDisposition.Cancelled);

    /// <summary>Router count per disposition.</summary>
    public IReadOnlyDictionary<OspfPreflightDisposition, int> DispositionCounts =>
        Routers.GroupBy(static r => r.Disposition).ToDictionary(static g => g.Key, static g => g.Count());

    /// <summary>Router count per failure code, most frequent first.</summary>
    public IReadOnlyList<KeyValuePair<string, int>> FailureCodeCounts =>
        Routers.SelectMany(static r => r.FailureCodes)
            .GroupBy(static c => c, StringComparer.Ordinal)
            .Select(static g => new KeyValuePair<string, int>(g.Key, g.Count()))
            .OrderByDescending(static p => p.Value)
            .ThenBy(static p => p.Key, StringComparer.Ordinal)
            .ToList();
}

/// <summary>
/// Runs the read-only OSPF pre-flight across a router list.
/// </summary>
internal sealed class OspfPreflightAuditor(
    IMikrotikConnectionFactory connectionFactory,
    IOptions<LivePackageCompatibilityAuditOptions> liveOptions,
    IOptions<MikroTikOptions> mikroTikOptions,
    ILogger<OspfPreflightAuditor> logger)
{
    /// <summary>
    /// Upper bound for the reads on one router after login.
    /// </summary>
    internal static readonly TimeSpan PerRouterReadTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Warning code for enabled OSPF config with no active neighbours or foreign LSAs.
    /// </summary>
    internal const string UnusedConfigurationWarning = "UnusedOspfConfig";

    /// <summary>Warning code for a backhaul kept on broadcast/ptmp instead of ptp.</summary>
    internal const string NonPtpBackhaulWarning = "NonPtpBackhaul";

    /// <summary>Warning code for the Router ID loopback moved from the site area to the backbone.</summary>
    internal const string LoopbackMovedWarning = "LoopbackMovedToBackbone";

    /// <summary>Warning code for a site matcher carved around backhaul subnets.</summary>
    internal const string SiteMatcherCarvedWarning = "SiteMatcherCarved";

    /// <summary>Warning code for a site area-id renumbered to the Loopback Router ID.</summary>
    internal const string SiteAreaRenumberedWarning = "SiteAreaRenumbered";

    /// <summary>Planner note prefixes that raise a pre-flight warning code.</summary>
    private static readonly (string Prefix, string Code)[] PlanWarningPrefixes =
    [
        (OspfMigrationPlanner.NonPtpBackhaulNotePrefix, NonPtpBackhaulWarning),
        (OspfMigrationPlanner.LoopbackMovedNotePrefix, LoopbackMovedWarning),
        (OspfMigrationPlanner.SiteMatcherCarvedNotePrefix, SiteMatcherCarvedWarning),
        (OspfMigrationPlanner.SiteAreaRenumberedNotePrefix, SiteAreaRenumberedWarning),
    ];

    /// <summary>
    /// Audits every valid unique router concurrently. Invalid and duplicate rows are reported without connecting.
    /// </summary>
    /// <param name="input">Parsed router CSV.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>The fleet report.</returns>
    public async Task<OspfPreflightReport> AuditAsync(
        LiveAuditRouterCsvParser.ParseResult input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        DateTimeOffset started = DateTimeOffset.UtcNow;
        LivePackageCompatibilityAuditOptions live = liveOptions.Value;
        MikroTikOptions mikrotik = mikroTikOptions.Value;
        IReadOnlyList<RouterCredentials> credentialSets =
            AppSettingsRouterCredentialResolver.GetConfiguredCredentials(mikrotik);
        if (credentialSets.Count == 0)
        {
            throw new InvalidOperationException(
                "OSPF pre-flight requires at least one shared Mikrotik:Credentials set. Credentials are never taken from the CSV.");
        }

        TimeSpan connectionTimeout = live.ConnectionTimeout ?? mikrotik.ConnectionTimeout;
        using CancellationTokenSource fleetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (live.TotalAuditTimeout is { } total)
        {
            fleetCts.CancelAfter(total);
        }

        ConcurrentBag<OspfPreflightRecord> records = [];
        foreach (LiveAuditRouterInput row in input.Rows.Where(static r => !r.IsValid || r.IsDuplicate))
        {
            records.Add(new OspfPreflightRecord
            {
                Input = row,
                Disposition = OspfPreflightDisposition.SkippedInput,
                Detail = row.IsDuplicate ? "Duplicate router IP; not contacted." : row.ValidationError,
            });
        }

        int concurrency = Math.Max(1, live.MaxConcurrentConnections);
        using SemaphoreSlim gate = new(concurrency, concurrency);
        await Task.WhenAll(input.ValidUnique.Select(target => AuditOneAsync(
                target,
                credentialSets,
                mikrotik.Port,
                connectionTimeout,
                gate,
                records,
                fleetCts.Token)))
            .ConfigureAwait(false);

        OspfPreflightReport report = new()
        {
            Routers = records.OrderBy(static r => r.Input.RowNumber).ToList(),
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
        };

        logger.LogInformation(
            "OSPF pre-flight finished. Routers={Count}, Completed={Completed}, Dispositions={Dispositions}",
            report.Routers.Count,
            report.Completed,
            string.Join(", ", report.DispositionCounts.Select(static p => $"{p.Key}={p.Value}")));
        return report;
    }

    /// <summary>
    /// Runs the OSPF gate and, when OSPF is in use, the capture and plan, on an already open connection.
    /// All commands are guarded by <see cref="ReadOnlyTikConnection"/>.
    /// </summary>
    /// <param name="target">CSV row being audited.</param>
    /// <param name="connection">Open RouterOS API connection.</param>
    /// <param name="cancellationToken">Token that cancels the reads.</param>
    /// <returns>The router's pre-flight record.</returns>
    internal static async Task<OspfPreflightRecord> AuditConnectedRouterAsync(
        LiveAuditRouterInput target,
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(connection);

        Stopwatch sw = Stopwatch.StartNew();
        ReadOnlyTikConnection guarded = new(connection);

        string identity;
        try
        {
            identity = (await guarded.CreateCommand("/system/identity/print")
                .ExecuteScalarAsync(cancellationToken)
                .ConfigureAwait(false) ?? string.Empty).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ReadOnlyCommandRefusedException)
        {
            identity = string.Empty;
        }

        ITikReSentence resource = await guarded.CreateCommand("/system/resource/print")
            .ExecuteSingleRowAsync(cancellationToken)
            .ConfigureAwait(false);
        string version = (resource.GetResponseFieldOrDefault("version", string.Empty) ?? string.Empty).Trim();
        string? architecture = resource.GetResponseFieldOrDefault("architecture-name", null);
        bool routerOsV7 = Assessment.RouterOsVersion.TryParse(version, out Assessment.RouterOsVersion parsed)
            && parsed.IsV7OrLater;

        OspfPresenceResult presence = await OspfActivityDetector
            .DetectAsync(guarded, routerOsV7, cancellationToken)
            .ConfigureAwait(false);
        int? configured = null;
        List<string> warnings = [];
        if (presence.Status == OspfPresenceStatus.OspfNotInUse)
        {
            configured = await OspfActivityDetector
                .CountConfiguredOspfEntriesAsync(guarded, routerOsV7, cancellationToken)
                .ConfigureAwait(false);
            if (configured is > 0)
            {
                presence = presence.WithUnusedConfiguration(configured.Value);
                warnings.Add(UnusedConfigurationWarning);
            }
        }

        OspfPreflightRecord Record(
            OspfPreflightDisposition disposition,
            IReadOnlyList<string> codes,
            string? detail,
            string? diagnostics = null) => new()
        {
            Input = target,
            Disposition = disposition,
            Identity = identity.Length == 0 ? null : identity,
            RouterOsVersion = version.Length == 0 ? null : version,
            OspfUsage = presence.Status,
            Neighbours = presence.NeighbourCount,
            ActiveNeighbours = presence.ActiveNeighbourCount,
            Lsas = presence.LsaCount,
            ForeignLsas = presence.ForeignLsaCount,
            ConfiguredOspfEntries = configured,
            FailureCodes = codes,
            Warnings = warnings,
            Detail = detail,
            PlanDiagnostics = diagnostics,
            CommandsIssued = guarded.CommandsIssued,
            Duration = sw.Elapsed,
        };

        switch (presence.Status)
        {
            case OspfPresenceStatus.DetectionFailed:
                return Record(OspfPreflightDisposition.BlockedDetectionFailed, ["DetectionFailed"], presence.Detail);
            case OspfPresenceStatus.OspfNotInUse:
                return Record(OspfPreflightDisposition.UpgradeWithoutMigration, [], presence.Detail);
        }

        OspfCaptureSnapshot snapshot;
        try
        {
            snapshot = await new OspfMikrotikOperations(NullLogger<OspfMikrotikOperations>.Instance)
                .CaptureAsync(
                    guarded,
                    new OspfCaptureRequest
                    {
                        ImportId = Guid.Empty,
                        JobId = "ospf-preflight",
                        RouterIp = target.RouterIp!,
                        Identity = identity,
                        RouterOsVersion = version,
                        Architecture = architecture,
                        SourceKind = routerOsV7 ? OspfCaptureSourceKind.RouterOsV7 : OspfCaptureSourceKind.RouterOsV6,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ReadOnlyCommandRefusedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Record(OspfPreflightDisposition.BlockedCaptureFailed, ["CaptureFailed"], ex.Message);
        }

        OspfPlanValidationResult validation = OspfMigrationPlanner.Build(snapshot);
        List<string> flaggedNotes = validation.Plan.NormalisationNotes
            .Where(static n => PlanWarningPrefixes.Any(p => n.StartsWith(p.Prefix, StringComparison.Ordinal)))
            .ToList();
        warnings.AddRange(PlanWarningPrefixes
            .Where(p => flaggedNotes.Any(n => n.StartsWith(p.Prefix, StringComparison.Ordinal)))
            .Select(static p => p.Code));
        if (validation.Succeeded)
        {
            string? detail = flaggedNotes.Count == 0
                ? presence.Detail
                : string.Join("; ", new[] { presence.Detail }.Where(static d => !string.IsNullOrWhiteSpace(d)).Concat(flaggedNotes));
            return Record(OspfPreflightDisposition.UpgradeWithMigration, [], detail);
        }

        IReadOnlyList<string> errors = validation.Plan.ValidationErrors;
        return Record(
            OspfPreflightDisposition.BlockedPlanInvalid,
            OspfValidationFailureCodes.Classify(errors),
            string.Join("; ", errors),
            OspfPreflightDiagnostics.Format(snapshot, errors));
    }

    /// <summary>
    /// Connects to one router (trying credential sets in order while login fails) and records its pre-flight result.
    /// Never throws; failures become records.
    /// </summary>
    private async Task AuditOneAsync(
        LiveAuditRouterInput target,
        IReadOnlyList<RouterCredentials> credentialSets,
        int port,
        TimeSpan connectionTimeout,
        SemaphoreSlim gate,
        ConcurrentBag<OspfPreflightRecord> records,
        CancellationToken fleetToken)
    {
        string ip = target.RouterIp!.ToString();
        try
        {
            await gate.WaitAsync(fleetToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            records.Add(Cancelled(target, "Cancelled before the router was contacted."));
            return;
        }

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            string? lastFailure = null;
            foreach (RouterCredentials credentials in credentialSets)
            {
                ITikConnection connection;
                try
                {
                    using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(fleetToken);
                    connectCts.CancelAfter(connectionTimeout);
                    connection = await connectionFactory
                        .CreateAsync(
                            new MikrotikConnectionOptions
                            {
                                Host = ip,
                                Port = port,
                                Username = credentials.Username,
                                Password = credentials.Password,
                                ConnectTimeout = connectionTimeout,
                            },
                            connectCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (fleetToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    lastFailure = "Connection timed out.";
                    break;
                }
                catch (Exception ex) when (ReadOnlyMikrotikInventoryCollector.IsAuthenticationFailure(ex))
                {
                    lastFailure = "Authentication failed.";
                    continue;
                }
                catch (Exception ex)
                {
                    lastFailure = $"Connection failed ({ex.GetType().Name}).";
                    break;
                }

                using (connection)
                {
                    using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(fleetToken);
                    readCts.CancelAfter(PerRouterReadTimeout);
                    try
                    {
                        records.Add(await AuditConnectedRouterAsync(target, connection, readCts.Token)
                            .ConfigureAwait(false));
                    }
                    catch (OperationCanceledException) when (!fleetToken.IsCancellationRequested)
                    {
                        records.Add(new OspfPreflightRecord
                        {
                            Input = target,
                            Disposition = OspfPreflightDisposition.BlockedDetectionFailed,
                            FailureCodes = ["DetectionFailed"],
                            Detail = $"Reads did not finish within {PerRouterReadTimeout.TotalSeconds:0} s.",
                            Duration = sw.Elapsed,
                        });
                    }

                    return;
                }
            }

            records.Add(new OspfPreflightRecord
            {
                Input = target,
                Disposition = OspfPreflightDisposition.Unreachable,
                Detail = lastFailure ?? "Connection failed.",
                Duration = sw.Elapsed,
            });
        }
        catch (OperationCanceledException)
        {
            records.Add(Cancelled(target, "Cancelled while the router was being audited."));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "OSPF pre-flight failed unexpectedly for {RouterIp} ({ExceptionType}): {Message}",
                ip,
                ex.GetType().Name,
                ex.Message);
            records.Add(new OspfPreflightRecord
            {
                Input = target,
                Disposition = OspfPreflightDisposition.BlockedDetectionFailed,
                FailureCodes = ["DetectionFailed"],
                Detail = $"Unexpected pre-flight failure ({ex.GetType().Name}): {ex.Message}",
                Duration = sw.Elapsed,
            });
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Builds a cancelled record.
    /// </summary>
    private static OspfPreflightRecord Cancelled(LiveAuditRouterInput target, string detail) => new()
    {
        Input = target,
        Disposition = OspfPreflightDisposition.Cancelled,
        Detail = detail,
    };
}
