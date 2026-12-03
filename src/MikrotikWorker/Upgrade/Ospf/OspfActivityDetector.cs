// -----------------------------------------------------------------------------
// File: OspfActivityDetector.cs
//
// Description:
// OSPF-in-use gate for the RouterOS upgrade workflow (RouterOS 6 and 7).
// OSPF is in use when the router has at least one active OSPF neighbour
// (/routing/ospf/neighbor, any state other than Down) or holds at least one
// LSA originated by another router (/routing/ospf/lsa). Configuration alone
// (instances, networks, templates) never makes OSPF "in use". An absent OSPF
// menu means OSPF cannot run. Unusable output is reported as a detection
// failure — never as "not in use".
//
// -----------------------------------------------------------------------------

using System.Net;
using System.Net.Sockets;
using tik4net;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>Result of the OSPF-in-use gate.</summary>
internal enum OspfPresenceStatus
{
    /// <summary>Active OSPF neighbours or foreign LSAs exist; OSPF migration is required.</summary>
    OspfInUse = 0,

    /// <summary>No active neighbours and no foreign LSAs; OSPF migration is not required.</summary>
    OspfNotInUse = 1,

    /// <summary>OSPF state could not be read or interpreted; whether OSPF is in use is unknown.</summary>
    DetectionFailed = 2,
}

/// <summary>
/// Outcome of reading OSPF neighbour and LSA state.
/// </summary>
internal sealed class OspfPresenceResult
{
    /// <summary>Gate classification.</summary>
    public required OspfPresenceStatus Status { get; init; }

    /// <summary>Neighbour rows read.</summary>
    public int NeighbourCount { get; init; }

    /// <summary>Neighbours in any state other than Down.</summary>
    public int ActiveNeighbourCount { get; init; }

    /// <summary>LSA rows read.</summary>
    public int LsaCount { get; init; }

    /// <summary>LSAs originated by another router.</summary>
    public int ForeignLsaCount { get; init; }

    /// <summary>Human-readable explanation of the classification.</summary>
    public required string Detail { get; init; }

    /// <summary>
    /// Enabled OSPF network statements (v6) or interface-templates (v7) seen when OSPF is not in use;
    /// diagnostic only, never part of the gate. Null when not read or the read failed.
    /// </summary>
    public int? ConfiguredOspfEntryCount { get; init; }

    /// <summary>Copy of an <see cref="OspfPresenceStatus.OspfNotInUse"/> result annotated with unused OSPF configuration.</summary>
    public OspfPresenceResult WithUnusedConfiguration(int configuredEntries) => new()
    {
        Status = Status,
        NeighbourCount = NeighbourCount,
        ActiveNeighbourCount = ActiveNeighbourCount,
        LsaCount = LsaCount,
        ForeignLsaCount = ForeignLsaCount,
        ConfiguredOspfEntryCount = configuredEntries,
        Detail = configuredEntries == 0
            ? Detail
            : $"{Detail} {configuredEntries} enabled OSPF configuration entr{(configuredEntries == 1 ? "y is" : "ies are")} present but unused (no active neighbours or foreign LSAs); proceeding without OSPF migration.",
    };

    /// <summary>Active neighbours or foreign LSAs found.</summary>
    public static OspfPresenceResult InUse(int neighbours, int activeNeighbours, int lsas, int foreignLsas) => new()
    {
        Status = OspfPresenceStatus.OspfInUse,
        NeighbourCount = neighbours,
        ActiveNeighbourCount = activeNeighbours,
        LsaCount = lsas,
        ForeignLsaCount = foreignLsas,
        Detail = $"OSPF is in use: {activeNeighbours} active neighbour(s) of {neighbours}, {foreignLsas} LSA(s) from other routers of {lsas}; OSPF migration is required.",
    };

    /// <summary>Active neighbours found; the LSA database was not read because it cannot change the outcome.</summary>
    public static OspfPresenceResult InUseFromNeighbours(int neighbours, int activeNeighbours) => new()
    {
        Status = OspfPresenceStatus.OspfInUse,
        NeighbourCount = neighbours,
        ActiveNeighbourCount = activeNeighbours,
        Detail = $"OSPF is in use: {activeNeighbours} active neighbour(s) of {neighbours}; LSA database not read (an active neighbour is sufficient); OSPF migration is required.",
    };

    /// <summary>OSPF state read; no active neighbours and no foreign LSAs.</summary>
    public static OspfPresenceResult NotInUse(int neighbours, int lsas) => new()
    {
        Status = OspfPresenceStatus.OspfNotInUse,
        NeighbourCount = neighbours,
        LsaCount = lsas,
        Detail = $"OSPF is not in use: no active neighbours ({neighbours} listed) and no LSAs from other routers ({lsas} self-originated); OSPF migration is not required.",
    };

    /// <summary>The OSPF menu does not exist, so OSPF cannot be running.</summary>
    public static OspfPresenceResult MenuAbsent() => new()
    {
        Status = OspfPresenceStatus.OspfNotInUse,
        Detail = "OSPF is not in use: the /routing/ospf menu is absent (routing package not installed or disabled); OSPF migration is not required.",
    };

    /// <summary>OSPF state could not be read or interpreted.</summary>
    public static OspfPresenceResult Failed(string detail) => new()
    {
        Status = OspfPresenceStatus.DetectionFailed,
        Detail = $"OSPF usage detection failed: {detail}",
    };
}

/// <summary>
/// Reads OSPF neighbour and LSA state and classifies whether OSPF is in use.
/// </summary>
internal static class OspfActivityDetector
{
    /// <summary>OSPF neighbour table.</summary>
    internal const string NeighbourCommand = "/routing/ospf/neighbor/print";

    /// <summary>OSPF link-state database.</summary>
    internal const string LsaCommand = "/routing/ospf/lsa/print";

    /// <summary>OSPF instances (configured router-id).</summary>
    internal const string InstanceCommand = "/routing/ospf/instance/print";

    /// <summary>Local IPv4 addresses (auto-selected router-id candidates).</summary>
    internal const string AddressCommand = "/ip/address/print";

    /// <summary>RouterOS 7 router-id table.</summary>
    internal const string RouterIdCommand = "/routing/id/print";

    /// <summary>
    /// Reads neighbours and LSAs and classifies them. Read failures become
    /// <see cref="OspfPresenceStatus.DetectionFailed"/>; caller cancellation propagates.
    /// </summary>
    public static async Task<OspfPresenceResult> DetectAsync(
        ITikConnection connection,
        bool routerOsV7,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        ReadResult neighbours = await ReadAsync(connection, NeighbourCommand, cancellationToken).ConfigureAwait(false);
        if (neighbours.MenuAbsent)
        {
            return OspfPresenceResult.MenuAbsent();
        }

        if (neighbours.Error is not null)
        {
            return OspfPresenceResult.Failed($"{NeighbourCommand} could not be read ({neighbours.Error}).");
        }

        // Large backbone LSDBs can exceed the API receive timeout; skip them when neighbours already decide.
        OspfPresenceResult neighbourOnly = Classify(neighbours.Rows!, [], new HashSet<IPAddress>());
        if (neighbourOnly.Status == OspfPresenceStatus.DetectionFailed)
        {
            return neighbourOnly;
        }

        if (neighbourOnly.ActiveNeighbourCount > 0)
        {
            return OspfPresenceResult.InUseFromNeighbours(neighbourOnly.NeighbourCount, neighbourOnly.ActiveNeighbourCount);
        }

        ReadResult lsas = await ReadAsync(connection, LsaCommand, cancellationToken).ConfigureAwait(false);
        if (lsas.Rows is null)
        {
            return OspfPresenceResult.Failed($"{LsaCommand} could not be read ({lsas.Error ?? "menu absent"}).");
        }

        HashSet<IPAddress>? localIds = null;
        if (lsas.Rows.Any(static r => !r.TryGetResponseField("self-originated", out _)))
        {
            localIds = await ReadLocalRouterIdsAsync(connection, routerOsV7, cancellationToken).ConfigureAwait(false);
            if (localIds is null)
            {
                return OspfPresenceResult.Failed(
                    "local router-id/addresses could not be read to tell self-originated LSAs from foreign ones.");
            }
        }

        return Classify(neighbours.Rows!, lsas.Rows, localIds ?? []);
    }

    /// <summary>
    /// Classifies neighbour and LSA rows. A neighbour is active in any state other than Down. An LSA is
    /// foreign when its <c>self-originated</c> flag is cleared or, without that flag, when its
    /// <c>originator</c> is not one of <paramref name="localIds"/>. A neighbour without <c>state</c>, or an
    /// LSA with neither a flag nor a parseable originator, makes the output unusable.
    /// </summary>
    public static OspfPresenceResult Classify(
        IReadOnlyList<ITikReSentence> neighbours,
        IReadOnlyList<ITikReSentence> lsas,
        IReadOnlySet<IPAddress> localIds)
    {
        ArgumentNullException.ThrowIfNull(neighbours);
        ArgumentNullException.ThrowIfNull(lsas);
        ArgumentNullException.ThrowIfNull(localIds);

        int active = 0;
        foreach (ITikReSentence n in neighbours)
        {
            string? state = Field(n, "state");
            if (string.IsNullOrWhiteSpace(state))
            {
                return OspfPresenceResult.Failed(
                    $"{NeighbourCommand} returned a neighbour without state (router-id='{Field(n, "router-id") ?? "<absent>"}').");
            }

            if (!state.Equals("Down", StringComparison.OrdinalIgnoreCase))
            {
                active++;
            }
        }

        int foreign = 0;
        foreach (ITikReSentence lsa in lsas)
        {
            if (lsa.TryGetResponseField("self-originated", out string? self))
            {
                if (!IsTruthy(self))
                {
                    foreign++;
                }

                continue;
            }

            string? originator = Field(lsa, "originator");
            if (!IPAddress.TryParse(originator, out IPAddress? originatorIp))
            {
                return OspfPresenceResult.Failed(
                    $"{LsaCommand} returned an LSA without a usable originator (type='{Field(lsa, "type") ?? "<absent>"}', originator='{originator ?? "<absent>"}').");
            }

            if (!localIds.Contains(originatorIp))
            {
                foreign++;
            }
        }

        return active > 0 || foreign > 0
            ? OspfPresenceResult.InUse(neighbours.Count, active, lsas.Count, foreign)
            : OspfPresenceResult.NotInUse(neighbours.Count, lsas.Count);
    }

    /// <summary>
    /// Counts enabled OSPF configuration entries for diagnostics: <c>/routing/ospf/network</c> on
    /// RouterOS 6, <c>/routing/ospf/interface-template</c> on RouterOS 7. Returns null when the menu
    /// cannot be read; caller cancellation propagates.
    /// </summary>
    public static async Task<int?> CountConfiguredOspfEntriesAsync(
        ITikConnection connection,
        bool routerOsV7,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string command = routerOsV7
            ? "/routing/ospf/interface-template/print"
            : "/routing/ospf/network/print";
        ReadResult read = await ReadAsync(connection, command, cancellationToken).ConfigureAwait(false);
        return read.Rows?.Count(static r => !IsTruthy(Field(r, "disabled")));
    }

    /// <summary>
    /// Local identities an own LSA can carry as originator: configured instance router-ids, RouterOS 7
    /// <c>/routing/id</c> ids (best effort), and every local IPv4 address (auto-selected router-id).
    /// Null when the instance or address table cannot be read.
    /// </summary>
    private static async Task<HashSet<IPAddress>?> ReadLocalRouterIdsAsync(
        ITikConnection connection,
        bool routerOsV7,
        CancellationToken cancellationToken)
    {
        ReadResult instances = await ReadAsync(connection, InstanceCommand, cancellationToken).ConfigureAwait(false);
        ReadResult addresses = await ReadAsync(connection, AddressCommand, cancellationToken).ConfigureAwait(false);
        if (instances.Rows is null || addresses.Rows is null)
        {
            return null;
        }

        HashSet<IPAddress> ids = [];
        AddIpv4(ids, instances.Rows.Select(static r => Field(r, "router-id")));
        AddIpv4(ids, addresses.Rows.Select(static r => Field(r, "address")?.Split('/')[0]));

        if (routerOsV7)
        {
            ReadResult routerIds = await ReadAsync(connection, RouterIdCommand, cancellationToken).ConfigureAwait(false);
            if (routerIds.Rows is not null)
            {
                AddIpv4(ids, routerIds.Rows.Select(static r => Field(r, "id")));
                AddIpv4(ids, routerIds.Rows.Select(static r => Field(r, "dynamic-id")));
            }
        }

        return ids;
    }

    /// <summary>Adds each value that parses as an IPv4 address.</summary>
    private static void AddIpv4(HashSet<IPAddress> ids, IEnumerable<string?> values)
    {
        foreach (string? value in values)
        {
            if (IPAddress.TryParse(value, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            {
                ids.Add(ip);
            }
        }
    }

    /// <summary>Rows, or an absent-menu marker, or an error message; caller cancellation propagates.</summary>
    private readonly record struct ReadResult(List<ITikReSentence>? Rows, bool MenuAbsent, string? Error);

    /// <summary>Runs a print command, separating absent-menu traps from other failures.</summary>
    private static async Task<ReadResult> ReadAsync(
        ITikConnection connection,
        string command,
        CancellationToken cancellationToken)
    {
        try
        {
            IEnumerable<ITikReSentence> rows = await connection
                .CreateCommand(command)
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
            return new ReadResult(rows.ToList(), false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ReadResult(null, IsAbsentMenuException(ex), ex.Message);
        }
    }

    /// <summary>
    /// Positive identification of an absent RouterOS menu only; permission, timeout, and connection
    /// failures must not match.
    /// </summary>
    private static bool IsAbsentMenuException(Exception ex)
    {
        string message = ex.Message ?? string.Empty;
        return message.Contains("no such command", StringComparison.OrdinalIgnoreCase)
               || message.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
               || message.Contains("bad command name", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when a RouterOS boolean value is set (true/yes or empty flag form).</summary>
    private static bool IsTruthy(string? value) =>
        value is not null
        && (value.Length == 0
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads a field from a RouterOS sentence, returning null when absent.</summary>
    private static string? Field(ITikReSentence row, string name) =>
        row.GetResponseFieldOrDefault(name, null);
}
