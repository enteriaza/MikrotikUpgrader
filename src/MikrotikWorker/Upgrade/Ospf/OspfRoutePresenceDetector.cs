// -----------------------------------------------------------------------------
// File: OspfRoutePresenceDetector.cs
//
// Description:
// OSPF-presence gate for the RouterOS 6 → 7 workflow. Reads the RouterOS v6
// route table (/ip/route/print) and classifies whether it holds routes received
// via OSPF (route-source flag "o" / API property "ospf", plus the OSPF-only
// read-only properties ospf-metric and ospf-type). Unusable output is reported
// as a detection failure — never as "no OSPF".
//
// -----------------------------------------------------------------------------

using tik4net;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>Result of the OSPF-presence gate.</summary>
internal enum OspfPresenceStatus
{
    /// <summary>The route table holds at least one route received via OSPF; OSPF migration is required.</summary>
    OspfRoutesPresent = 0,

    /// <summary>The route table was read and holds no OSPF-learned routes; OSPF migration is not required.</summary>
    NoOspfRoutes = 1,

    /// <summary>The route table could not be read or interpreted; OSPF presence is unknown.</summary>
    DetectionFailed = 2,
}

/// <summary>
/// Outcome of reading <c>/ip/route/print</c> for OSPF-learned routes.
/// </summary>
internal sealed class OspfPresenceResult
{
    /// <summary>Gate classification.</summary>
    public required OspfPresenceStatus Status { get; init; }

    /// <summary>Number of route rows read (0 when the read failed).</summary>
    public int RouteCount { get; init; }

    /// <summary>Number of rows classified as received via OSPF.</summary>
    public int OspfRouteCount { get; init; }

    /// <summary>Human-readable explanation of the classification.</summary>
    public required string Detail { get; init; }

    /// <summary>Route table read and at least one OSPF-learned route found.</summary>
    public static OspfPresenceResult Present(int routeCount, int ospfRouteCount) => new()
    {
        Status = OspfPresenceStatus.OspfRoutesPresent,
        RouteCount = routeCount,
        OspfRouteCount = ospfRouteCount,
        Detail = $"/ip/route/print returned {ospfRouteCount} OSPF-learned route(s) of {routeCount}; OSPF migration is required.",
    };

    /// <summary>Route table read and no OSPF-learned route found.</summary>
    public static OspfPresenceResult Absent(int routeCount) => new()
    {
        Status = OspfPresenceStatus.NoOspfRoutes,
        RouteCount = routeCount,
        Detail = $"/ip/route/print returned no OSPF-learned routes ({routeCount} route(s) inspected); OSPF migration is not required.",
    };

    /// <summary>Route table could not be read or interpreted.</summary>
    public static OspfPresenceResult Failed(string detail, int routeCount = 0) => new()
    {
        Status = OspfPresenceStatus.DetectionFailed,
        RouteCount = routeCount,
        Detail = $"OSPF presence detection failed: {detail}",
    };
}

/// <summary>
/// Reads and classifies the RouterOS v6 route table for OSPF-learned routes.
/// </summary>
internal static class OspfRoutePresenceDetector
{
    /// <summary>Route print command used as the OSPF-presence gate.</summary>
    internal const string RoutePrintCommand = "/ip/route/print";

    /// <summary>
    /// Reads <c>/ip/route/print</c> and classifies it. Read failures become
    /// <see cref="OspfPresenceStatus.DetectionFailed"/>; caller cancellation propagates.
    /// </summary>
    public static async Task<OspfPresenceResult> DetectAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        List<ITikReSentence> rows;
        try
        {
            IEnumerable<ITikReSentence> result = await connection
                .CreateCommand(RoutePrintCommand)
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
            rows = result.ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return OspfPresenceResult.Failed($"{RoutePrintCommand} could not be read ({ex.Message}).");
        }

        return Classify(rows);
    }

    /// <summary>
    /// Classifies route rows. A row is OSPF-learned when its <c>ospf</c> source flag is set, or when it
    /// carries the OSPF-only read-only properties <c>ospf-type</c>/<c>ospf-metric</c>. An empty table,
    /// a row without <c>dst-address</c>, an unrecognised <c>ospf</c> value, or a row whose flag
    /// contradicts its OSPF properties makes the output unusable.
    /// </summary>
    public static OspfPresenceResult Classify(IReadOnlyList<ITikReSentence> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        // A reachable router always has at least the connected route for its management address.
        if (rows.Count == 0)
        {
            return OspfPresenceResult.Failed(
                $"{RoutePrintCommand} returned no routes; OSPF absence cannot be proven from an empty route table.");
        }

        int ospfRoutes = 0;
        foreach (ITikReSentence row in rows)
        {
            if (string.IsNullOrWhiteSpace(Field(row, "dst-address")))
            {
                return OspfPresenceResult.Failed(
                    $"{RoutePrintCommand} returned a route row without dst-address (.id='{Field(row, ".id") ?? "<absent>"}').",
                    rows.Count);
            }

            bool hasOspfProperties = !string.IsNullOrWhiteSpace(Field(row, "ospf-type"))
                                     || !string.IsNullOrWhiteSpace(Field(row, "ospf-metric"));

            bool? flag = ReadOspfFlag(row, out string? unsupported);
            if (unsupported is not null)
            {
                return OspfPresenceResult.Failed(
                    $"{RoutePrintCommand} returned unsupported ospf flag value '{unsupported}' for dst-address={Field(row, "dst-address")}.",
                    rows.Count);
            }

            if (flag == false && hasOspfProperties)
            {
                return OspfPresenceResult.Failed(
                    $"{RoutePrintCommand} returned ospf=false with OSPF route properties for dst-address={Field(row, "dst-address")}.",
                    rows.Count);
            }

            if (flag == true || hasOspfProperties)
            {
                ospfRoutes++;
            }
        }

        return ospfRoutes > 0
            ? OspfPresenceResult.Present(rows.Count, ospfRoutes)
            : OspfPresenceResult.Absent(rows.Count);
    }

    /// <summary>
    /// Reads the <c>ospf</c> route-source flag: absent → <see langword="null"/>; empty/<c>true</c>/<c>yes</c>
    /// → set; <c>false</c>/<c>no</c> → cleared; anything else is reported via <paramref name="unsupported"/>.
    /// </summary>
    private static bool? ReadOspfFlag(ITikReSentence row, out string? unsupported)
    {
        unsupported = null;
        if (!row.TryGetResponseField("ospf", out string? value))
        {
            return null;
        }

        if (string.IsNullOrEmpty(value)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        unsupported = value;
        return null;
    }

    /// <summary>Reads a field from a RouterOS sentence, returning null when absent.</summary>
    private static string? Field(ITikReSentence row, string name) =>
        row.GetResponseFieldOrDefault(name, null);
}
