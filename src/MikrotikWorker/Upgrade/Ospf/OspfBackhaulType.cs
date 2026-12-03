// -----------------------------------------------------------------------------
// File: OspfBackhaulType.cs
//
// Description:
// Network types accepted for an active backbone backhaul and their RouterOS 6
// and RouterOS 7 spellings.
//
// -----------------------------------------------------------------------------

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Network types accepted for an active backbone backhaul. The fleet standard is <c>ptp</c>; <c>broadcast</c> and
/// <c>ptmp</c> backhauls with a Full neighbour are kept on their source type because changing one end breaks the adjacency.
/// </summary>
internal static class OspfBackhaulType
{
    /// <summary>Fleet-standard point-to-point type.</summary>
    public const string Ptp = "ptp";

    /// <summary>Broadcast type.</summary>
    public const string Broadcast = "broadcast";

    /// <summary>Point-to-multipoint type.</summary>
    public const string Ptmp = "ptmp";

    /// <summary>
    /// Maps a RouterOS 6 <c>network-type</c> or RouterOS 7 <c>type</c> value to <see cref="Ptp"/>, <see cref="Broadcast"/>
    /// or <see cref="Ptmp"/>; null for anything else (including unset/<c>default</c>, whose effective type is not explicit).
    /// </summary>
    public static string? Normalize(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "ptp" or "point-to-point" => Ptp,
        "broadcast" => Broadcast,
        "ptmp" or "point-to-multipoint" => Ptmp,
        _ => null,
    };

    /// <summary>True when <paramref name="type"/> is an accepted backhaul type.</summary>
    public static bool IsAllowed(string? type) => Normalize(type) is not null;

    /// <summary>True when <paramref name="type"/> is point-to-point.</summary>
    public static bool IsPtp(string? type) => Normalize(type) == Ptp;

    /// <summary>True when a live <paramref name="liveType"/> equals the planned <paramref name="plannedType"/>.</summary>
    public static bool Matches(string? liveType, string? plannedType) =>
        Normalize(liveType) is { } live && live == Normalize(plannedType);
}
