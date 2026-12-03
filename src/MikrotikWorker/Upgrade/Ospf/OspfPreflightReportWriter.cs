// -----------------------------------------------------------------------------
// File: OspfPreflightReportWriter.cs
//
// Description:
// Writes the OSPF pre-flight per-router CSV and a summary CSV (counts per
// disposition and per planner failure code).
//
// -----------------------------------------------------------------------------

using System.Globalization;
using System.Text;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Writes OSPF pre-flight reports.
/// </summary>
internal static class OspfPreflightReportWriter
{
    /// <summary>
    /// Writes the per-router and summary CSV files without overwriting earlier reports.
    /// </summary>
    /// <param name="outputDirectory">Directory to write into; created when missing.</param>
    /// <param name="report">Report to write.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The paths written.</returns>
    public static async Task<(string RoutersPath, string SummaryPath)> WriteAsync(
        string outputDirectory,
        OspfPreflightReport report,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(report);

        Directory.CreateDirectory(outputDirectory);
        string stamp = report.FinishedAtUtc.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string routersPath = UniquePath(outputDirectory, $"ospf-preflight-{stamp}.csv");
        string summaryPath = UniquePath(outputDirectory, $"ospf-preflight-{stamp}-summary.csv");

        await File.WriteAllTextAsync(routersPath, FormatRoutersCsv(report), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(summaryPath, FormatSummaryCsv(report), cancellationToken).ConfigureAwait(false);

        List<OspfPreflightRecord> blocked = report.Routers.Where(static r => r.PlanDiagnostics is not null).ToList();
        if (blocked.Count > 0)
        {
            string diagnosticsDir = Path.Combine(outputDirectory, $"ospf-preflight-{stamp}-blocked");
            Directory.CreateDirectory(diagnosticsDir);
            foreach (OspfPreflightRecord r in blocked)
            {
                string name = $"{r.Input.RowNumber:D4}-{SafeFileName(r.Identity ?? r.Input.RouterIpText)}.txt";
                await File.WriteAllTextAsync(Path.Combine(diagnosticsDir, name), r.PlanDiagnostics, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return (routersPath, summaryPath);
    }

    /// <summary>
    /// Formats one row per CSV input row.
    /// </summary>
    public static string FormatRoutersCsv(OspfPreflightReport report)
    {
        StringBuilder sb = new();
        sb.AppendLine(
            "RowNumber,RouterName,RouterIp,Identity,RouterOsVersion,Disposition,OspfUsage," +
            "Neighbours,ActiveNeighbours,Lsas,ForeignLsas,ConfiguredOspfEntries,FailureCodes,Warnings,Detail," +
            "CommandsIssued,DurationMs");

        foreach (OspfPreflightRecord r in report.Routers)
        {
            sb.Append(r.Input.RowNumber.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Escape(r.Input.RouterName)).Append(',')
                .Append(Escape(r.Input.RouterIp?.ToString() ?? r.Input.RouterIpText)).Append(',')
                .Append(Escape(r.Identity)).Append(',')
                .Append(Escape(r.RouterOsVersion)).Append(',')
                .Append(r.Disposition).Append(',')
                .Append(r.OspfUsage?.ToString() ?? string.Empty).Append(',')
                .Append(r.Neighbours.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(r.ActiveNeighbours.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(r.Lsas.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(r.ForeignLsas.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(r.ConfiguredOspfEntries?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(Escape(string.Join(';', r.FailureCodes))).Append(',')
                .Append(Escape(string.Join(';', r.Warnings))).Append(',')
                .Append(Escape(r.Detail)).Append(',')
                .Append(Escape(string.Join(';', r.CommandsIssued.Distinct(StringComparer.OrdinalIgnoreCase)))).Append(',')
                .Append(((long)r.Duration.TotalMilliseconds).ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats counts per disposition, per failure code and per warning.
    /// </summary>
    public static string FormatSummaryCsv(OspfPreflightReport report)
    {
        StringBuilder sb = new();
        sb.AppendLine("Category,Name,Count");
        foreach (OspfPreflightDisposition d in Enum.GetValues<OspfPreflightDisposition>())
        {
            int count = report.DispositionCounts.GetValueOrDefault(d);
            sb.Append("Disposition,").Append(d).Append(',')
                .Append(count.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        foreach (KeyValuePair<string, int> code in report.FailureCodeCounts)
        {
            sb.Append("FailureCode,").Append(Escape(code.Key)).Append(',')
                .Append(code.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        foreach (IGrouping<string, string> warning in report.Routers
                     .SelectMany(static r => r.Warnings)
                     .GroupBy(static w => w, StringComparer.Ordinal)
                     .OrderBy(static g => g.Key, StringComparer.Ordinal))
        {
            sb.Append("Warning,").Append(Escape(warning.Key)).Append(',')
                .Append(warning.Count().ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        sb.Append("Run,Completed,").Append(report.Completed ? "1" : "0").AppendLine();
        return sb.ToString();
    }

    /// <summary>
    /// Returns a path in the directory that does not yet exist, adding a numeric suffix when needed.
    /// </summary>
    private static string UniquePath(string directory, string fileName)
    {
        string path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        string name = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 2; i < 1000; i++)
        {
            string candidate = Path.Combine(directory, $"{name}-{i}{ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{name}-{Guid.NewGuid():N}{ext}");
    }

    /// <summary>
    /// Replaces characters that are invalid in file names.
    /// </summary>
    private static string SafeFileName(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    /// <summary>
    /// Escapes a value for CSV, quoting it when it contains a quote, comma, or line break.
    /// </summary>
    private static string Escape(string? value)
    {
        string text = value ?? string.Empty;
        if (text.Contains('"') || text.Contains(',') || text.Contains('\n') || text.Contains('\r'))
        {
            return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return text;
    }
}
