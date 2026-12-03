// -----------------------------------------------------------------------------
// File: OspfPreflightRunner.cs
//
// Description:
// Explicit dual-gated CLI entry for the read-only fleet OSPF pre-flight.
// Requires --audit-ospf-preflight-live and LivePackageCompatibilityAudit:Enabled=true
// (the shared opt-in for live read-only audits). Uses the minimal read-only
// audit host; never enables firmware upgrades or OSPF apply.
//
// -----------------------------------------------------------------------------

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MikrotikWorker.Configuration;
using MikrotikWorker.MikroTik;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Explicit dual-gated CLI entry for the read-only fleet OSPF pre-flight.
/// </summary>
internal static class OspfPreflightRunner
{
    /// <summary>
    /// CLI flag that activates the pre-flight.
    /// </summary>
    public const string Argument = "--audit-ospf-preflight-live";

    /// <summary>
    /// ScheduledJobs CSV to check before it is dropped into the Incoming folder. Its time window is ignored.
    /// </summary>
    public const string CsvArgument = "--csv";

    /// <summary>
    /// Plain router list (<c>routerip</c>, optional <c>routername</c>), as used by the package audit.
    /// </summary>
    public const string InputArgument = "--input";

    /// <summary>
    /// True when <see cref="Argument"/> appears in <paramref name="args"/>.
    /// </summary>
    public static bool IsRequested(string[] args) =>
        args.Any(static a => string.Equals(a, Argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns a rejection reason when the dual gate is not satisfied; otherwise null.
    /// </summary>
    internal static string? DescribeActivationFailure(bool cliRequested, bool configEnabled)
    {
        if (!cliRequested)
        {
            return "OSPF pre-flight requires the explicit CLI option " + Argument + ".";
        }

        if (!configEnabled)
        {
            return "OSPF pre-flight is disabled. Set LivePackageCompatibilityAudit:Enabled=true "
                + "(the shared opt-in for live read-only audits) in addition to the CLI option "
                + Argument
                + ". Router credentials alone are not permission to connect.";
        }

        return null;
    }

    /// <summary>
    /// Runs the dual-gated pre-flight and returns a process exit code.
    /// </summary>
    /// <param name="args">Process arguments including <see cref="Argument"/> and <see cref="CsvArgument"/> or <see cref="InputArgument"/>.</param>
    /// <param name="configureHost">Optional host customization applied after default configuration.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>0 when complete, 1 when cancelled or incomplete, 2 for gate/input errors, 3 if the input was modified.</returns>
    public static async Task<int> RunAsync(
        string[] args,
        Action<HostApplicationBuilder>? configureHost = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsRequested(args))
        {
            Console.Error.WriteLine(DescribeActivationFailure(cliRequested: false, configEnabled: false));
            return 2;
        }

        string? inputPath = ResolveInputPath(args, out string? inputError);
        if (inputPath is null)
        {
            Console.Error.WriteLine(inputError);
            return 2;
        }

        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"OSPF pre-flight input CSV was not found: {inputPath}");
            return 2;
        }

        string outputDir = Path.GetFullPath(ResolveArg(args, "--output")
            ?? Path.Combine(AppContext.BaseDirectory, "Reports", "OspfPreflight"));

        HostApplicationBuilder builder = LivePackageCompatibilityAuditHost.CreateBuilder(args);
        builder.Services.AddSingleton<OspfPreflightAuditor>();
        configureHost?.Invoke(builder);
        using IHost host = builder.Build();
        IServiceProvider services = host.Services;

        LivePackageCompatibilityAuditOptions liveOptions =
            services.GetRequiredService<IOptions<LivePackageCompatibilityAuditOptions>>().Value;
        string? gateFailure = DescribeActivationFailure(cliRequested: true, configEnabled: liveOptions.Enabled);
        if (gateFailure is not null)
        {
            Console.Error.WriteLine(gateFailure);
            return 2;
        }

        MikroTikOptions mikroTikOptions = services.GetRequiredService<IOptions<MikroTikOptions>>().Value;
        if (AppSettingsRouterCredentialResolver.GetConfiguredCredentials(mikroTikOptions).Count == 0)
        {
            Console.Error.WriteLine(
                "OSPF pre-flight requires at least one shared Mikrotik:Credentials set "
                + "before any router connection is attempted. Credentials are never taken from the CSV.");
            return 2;
        }

        string firmwareRoot = Path.GetFullPath(
            services.GetRequiredService<IOptions<FirmwareFilesOptions>>().Value.GetAbsolutePath());
        if (LivePackageCompatibilityAuditRunner.IsPathEqualOrUnder(outputDir, firmwareRoot))
        {
            Console.Error.WriteLine(
                $"OSPF pre-flight --output must not point at or inside FirmwareFiles ('{outputDir}' under '{firmwareRoot}').");
            return 2;
        }

        await host.StartAsync(cancellationToken).ConfigureAwait(false);
        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("OspfPreflight");
        try
        {
            LiveAuditRouterCsvParser.ParseResult parsed;
            try
            {
                parsed = LiveAuditRouterCsvParser.ParseFile(inputPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to parse OSPF pre-flight CSV: {ex.Message}");
                return 2;
            }

            DateTime beforeWrite = File.GetLastWriteTimeUtc(inputPath);
            long beforeLength = new FileInfo(inputPath).Length;

            logger.LogInformation(
                "Read-only OSPF pre-flight starting. Input={Input}, Output={Output}, Rows={Rows}, Unique={Unique}",
                inputPath,
                outputDir,
                parsed.Rows.Count,
                parsed.ValidUnique.Count);

            OspfPreflightReport report = await services.GetRequiredService<OspfPreflightAuditor>()
                .AuditAsync(parsed, cancellationToken)
                .ConfigureAwait(false);
            (string routersPath, string summaryPath) = await OspfPreflightReportWriter
                .WriteAsync(outputDir, report, cancellationToken)
                .ConfigureAwait(false);

            if (beforeWrite != File.GetLastWriteTimeUtc(inputPath) || beforeLength != new FileInfo(inputPath).Length)
            {
                logger.LogError("OSPF pre-flight input CSV appears to have been modified. Path={InputPath}", inputPath);
                return 3;
            }

            Console.WriteLine($"Routers: {routersPath}");
            Console.WriteLine($"Summary: {summaryPath}");
            Console.WriteLine(string.Join(
                ", ",
                report.DispositionCounts.OrderBy(static p => p.Key).Select(static p => $"{p.Key}={p.Value}")));
            if (report.FailureCodeCounts.Count > 0)
            {
                Console.WriteLine("Failure codes: " + string.Join(
                    ", ",
                    report.FailureCodeCounts.Select(static p => $"{p.Key}={p.Value}")));
            }

            return report.Completed ? 0 : 1;
        }
        finally
        {
            await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves the router list from <see cref="CsvArgument"/> (a ScheduledJobs CSV) or <see cref="InputArgument"/>
    /// (a plain router list). Exactly one must be given. Only <c>routerip</c> and <c>routername</c> are read, so
    /// <c>datestart</c>/<c>datestop</c> and any result columns are ignored and an expired window does not matter.
    /// </summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="error">Why no path was resolved, when null is returned.</param>
    /// <returns>The full input path, or null.</returns>
    internal static string? ResolveInputPath(string[] args, out string? error)
    {
        string? csv = ResolveArg(args, CsvArgument);
        string? input = ResolveArg(args, InputArgument);
        if (!string.IsNullOrWhiteSpace(csv) && !string.IsNullOrWhiteSpace(input))
        {
            error = $"OSPF pre-flight accepts either {CsvArgument} or {InputArgument}, not both.";
            return null;
        }

        string? path = string.IsNullOrWhiteSpace(csv) ? input : csv;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = $"OSPF pre-flight requires {CsvArgument} <scheduled-jobs.csv> (or {InputArgument} <router-list.csv>).";
            return null;
        }

        error = null;
        return Path.GetFullPath(path);
    }

    /// <summary>
    /// Reads the value following a named CLI argument, or null when absent.
    /// </summary>
    private static string? ResolveArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
