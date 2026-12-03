// -----------------------------------------------------------------------------
// File: OspfPreflightDiagnostics.cs
//
// Description:
// Formats the planner inputs of a blocked router as plain text so operators
// can see why the migration plan failed. Authentication fields are never
// included.
//
// -----------------------------------------------------------------------------

using System.Text;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Formats planner inputs for routers whose OSPF migration plan failed validation.
/// </summary>
internal static class OspfPreflightDiagnostics
{
    /// <summary>
    /// Renders the snapshot fields the planner classifies, followed by the validation errors.
    /// </summary>
    /// <param name="snapshot">Captured OSPF state.</param>
    /// <param name="errors">Planner validation errors.</param>
    /// <returns>Plain-text diagnostics without authentication material.</returns>
    public static string Format(OspfCaptureSnapshot snapshot, IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(errors);

        StringBuilder sb = new();
        sb.AppendLine($"Identity: {snapshot.Identity}");
        sb.AppendLine($"RouterIp: {snapshot.RouterIp}");
        sb.AppendLine($"RouterOS: {snapshot.RouterOsVersion} ({snapshot.SourceKind})");
        sb.AppendLine();

        sb.AppendLine("[errors]");
        foreach (string error in errors)
        {
            sb.AppendLine("  " + error);
        }

        Section(sb, "instances", snapshot.Instances, static i =>
            $"name={i.Name} router-id={i.RouterId} version={i.Version} disabled={i.Disabled}");
        Section(sb, "areas", snapshot.Areas, static a =>
            $"name={a.Name} area-id={a.AreaId} instance={a.Instance} type={a.Type} disabled={a.Disabled}");
        Section(sb, "area-ranges", snapshot.AreaRanges, static r =>
            $"area={r.Area} range={r.Range} advertise={r.Advertise} disabled={r.Disabled}");
        Section(sb, "networks (v6)", snapshot.Networks, static n =>
            $"area={n.Area} network={n.Network} disabled={n.Disabled} comment={n.Comment}");
        Section(sb, "interfaces (v6)", snapshot.Interfaces, static i =>
            $"interface={i.Interface} network-type={i.NetworkType} passive={i.Passive} cost={i.Cost} disabled={i.Disabled}");
        Section(sb, "interface-templates (v7)", snapshot.InterfaceTemplates, static t =>
            $"area={t.Area} interfaces={t.Interfaces} networks={t.Networks} type={t.Type} passive={t.Passive} cost={t.Cost} disabled={t.Disabled} comment={t.Comment}");
        Section(sb, "ip-addresses", snapshot.IpAddresses, static a =>
            $"address={a.Address} network={a.Network} interface={a.Interface} disabled={a.Disabled}");
        Section(sb, "neighbours", snapshot.Neighbours, static n =>
            $"interface={n.Interface} address={n.Address} router-id={n.RouterId} state={n.State}");
        Section(sb, "routing-ids (v7)", snapshot.RoutingIds, static r => $"name={r.Name} id={r.Id} address={r.Address}");
        return sb.ToString();
    }

    /// <summary>
    /// Appends a titled section with one line per row.
    /// </summary>
    private static void Section<T>(StringBuilder sb, string title, IReadOnlyList<T> rows, Func<T, string> line)
    {
        sb.AppendLine();
        sb.AppendLine($"[{title}] ({rows.Count})");
        foreach (T row in rows)
        {
            sb.AppendLine("  " + line(row));
        }
    }
}
