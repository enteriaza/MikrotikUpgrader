// -----------------------------------------------------------------------------
// File: OspfPreflightTests.cs
//
// Description:
// Tests for the read-only OSPF fleet pre-flight: the read-only connection
// guard, per-router dispositions, credential fallback, report formatting and
// the dual activation gate. All RouterOS traffic is served by TikFakeConnection.
//
// -----------------------------------------------------------------------------

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MikrotikWorker.Configuration;
using MikrotikWorker.MikroTik;
using MikrotikWorker.Upgrade;
using MikrotikWorker.Upgrade.Ospf;
using tik4net;
using tik4net.Testing;

namespace MikrotikWorker.Tests.Upgrade.Ospf;

/// <summary>
/// Tests for <see cref="ReadOnlyTikConnection"/>, <see cref="OspfPreflightAuditor"/>,
/// <see cref="OspfPreflightReportWriter"/> and <see cref="OspfPreflightRunner"/>.
/// </summary>
public sealed class OspfPreflightTests
{
    /// <summary>
    /// Scenario: mutating commands (set, add, remove, reboot) through the guard, sync and async.
    /// Expected: <see cref="ReadOnlyCommandRefusedException"/> before anything is sent; nothing recorded.
    /// </summary>
    [Theory]
    [InlineData("/routing/ospf/instance/set")]
    [InlineData("/routing/ospf/interface-template/add")]
    [InlineData("/routing/ospf/area/remove")]
    [InlineData("/system/reboot")]
    [InlineData("/export")]
    public async Task Guard_RefusesNonPrintCommands(string command)
    {
        bool reached = false;
        TikFakeConnection inner = new TikFakeConnection().WithResponse(
            _ =>
            {
                reached = true;
                return true;
            },
            [Done()]);
        ReadOnlyTikConnection guarded = new(inner);

        Assert.Throws<ReadOnlyCommandRefusedException>(() => guarded.CreateCommand(command).ExecuteNonQuery());
        await Assert.ThrowsAsync<ReadOnlyCommandRefusedException>(
            () => guarded.CreateCommand(command).ExecuteListAsync(CancellationToken.None));
        Assert.Empty(guarded.CommandsIssued);
        Assert.False(reached);
    }

    /// <summary>
    /// Scenario: print commands with file-writing or streaming parameters.
    /// Expected: refused.
    /// </summary>
    [Theory]
    [InlineData("file")]
    [InlineData("follow")]
    [InlineData("follow-only")]
    [InlineData("interval")]
    public void Guard_RefusesStreamingOrFilePrintParameters(string parameter)
    {
        ReadOnlyTikConnection guarded = new(new TikFakeConnection());
        ITikCommand command = guarded.CreateCommand("/ip/address/print");
        command.AddParameter(parameter, "x");

        Assert.Throws<ReadOnlyCommandRefusedException>(() => command.ExecuteList());
    }

    /// <summary>
    /// Scenario: a plain print, then an attempt to re-bind the command to another connection.
    /// Expected: the print runs and is recorded; re-binding is refused.
    /// </summary>
    [Fact]
    public async Task Guard_AllowsPrint_RecordsIt_AndRefusesRebinding()
    {
        TikFakeConnection fake = new TikFakeConnection()
            .WithResponse(static w => w.First() == "/ip/address/print", [Row(new() { ["address"] = "10.0.0.1/24" }), Done()]);
        ReadOnlyTikConnection guarded = new(fake);

        ITikCommand command = guarded.CreateCommand("/ip/address/print");
        IList<ITikReSentence> rows = await command.ExecuteListAsync(CancellationToken.None);

        Assert.Single(rows);
        Assert.Equal(["/ip/address/print"], guarded.CommandsIssued);
        Assert.Throws<ReadOnlyCommandRefusedException>(() => command.Connection = fake);
    }

    /// <summary>
    /// Scenario: RouterOS 6 board with only a Down neighbour, its own LSA and two enabled OSPF networks.
    /// Expected: upgrade without migration, flagged with the unused-config warning; only prints issued.
    /// </summary>
    [Fact]
    public async Task NotInUse_WithPartialConfig_UpgradesWithoutMigration_AndWarns()
    {
        TikFakeConnection fake = Router("6.48.6");
        WithRows(fake, OspfActivityDetector.NeighbourCommand, Neighbour("Down"));
        WithRows(fake, OspfActivityDetector.LsaCommand, Lsa("10.0.0.50"));
        WithRows(fake, OspfActivityDetector.InstanceCommand, new Dictionary<string, string> { ["name"] = "default", ["router-id"] = "0.0.0.0" });
        WithRows(fake, OspfActivityDetector.AddressCommand, new Dictionary<string, string> { ["address"] = "10.0.0.50/24", ["interface"] = "ether1" });
        WithRows(
            fake,
            "/routing/ospf/network/print",
            new() { ["network"] = "10.0.0.0/24", ["area"] = "backbone", ["disabled"] = "false" },
            new() { ["network"] = "10.1.0.0/24", ["area"] = "backbone", ["disabled"] = "false" });

        OspfPreflightRecord record = await OspfPreflightAuditor.AuditConnectedRouterAsync(
            Target(), fake, CancellationToken.None);

        Assert.Equal(OspfPreflightDisposition.UpgradeWithoutMigration, record.Disposition);
        Assert.Equal(OspfPresenceStatus.OspfNotInUse, record.OspfUsage);
        Assert.Equal(2, record.ConfiguredOspfEntries);
        Assert.Equal([OspfPreflightAuditor.UnusedConfigurationWarning], record.Warnings);
        Assert.Empty(record.FailureCodes);
        Assert.Equal("BH04.POP136.092.Test", record.Identity);
        Assert.All(record.CommandsIssued, static c => Assert.EndsWith("/print", c, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: RouterOS 6 board with a Full neighbour but no capturable OSPF configuration.
    /// Expected: blocked on plan validation with planner failure codes; capture ran read-only.
    /// </summary>
    [Fact]
    public async Task InUse_PlanInvalid_IsBlocked_WithFailureCodes()
    {
        TikFakeConnection fake = Router("6.49.23");
        WithRows(fake, OspfActivityDetector.NeighbourCommand, Neighbour("Full"));
        WithRows(fake, OspfActivityDetector.LsaCommand);
        foreach (string menu in new[]
                 {
                     "/ip/address/print", OspfRoutingFilterMenus.V6FilterPrint, "/routing/ospf/instance/print",
                     "/routing/ospf/area/print", "/routing/ospf/area/range/print", "/routing/ospf/network/print",
                     "/routing/ospf/interface/print",
                 })
        {
            WithRows(fake, menu);
        }

        fake.WithTrap(static w => w.First().StartsWith("/routing/ospf-v3/", StringComparison.Ordinal), "no such command");

        OspfPreflightRecord record = await OspfPreflightAuditor.AuditConnectedRouterAsync(
            Target(), fake, CancellationToken.None);

        Assert.Equal(OspfPreflightDisposition.BlockedPlanInvalid, record.Disposition);
        Assert.Equal(OspfPresenceStatus.OspfInUse, record.OspfUsage);
        Assert.Equal(1, record.ActiveNeighbours);
        Assert.NotEmpty(record.FailureCodes);
        Assert.False(string.IsNullOrWhiteSpace(record.Detail));
        Assert.Contains("/routing/ospf/network/print", record.CommandsIssued);
        Assert.All(record.CommandsIssued, static c => Assert.EndsWith("/print", c, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: the neighbour table read fails with a non-"missing menu" error.
    /// Expected: blocked on detection failure with code <c>DetectionFailed</c>.
    /// </summary>
    [Fact]
    public async Task DetectionFailure_IsBlocked()
    {
        TikFakeConnection fake = Router("6.49.23")
            .WithTrap(static w => w.First() == OspfActivityDetector.NeighbourCommand, "timeout while reading");

        OspfPreflightRecord record = await OspfPreflightAuditor.AuditConnectedRouterAsync(
            Target(), fake, CancellationToken.None);

        Assert.Equal(OspfPreflightDisposition.BlockedDetectionFailed, record.Disposition);
        Assert.Equal(["DetectionFailed"], record.FailureCodes);
    }

    /// <summary>
    /// Scenario: fleet run with one invalid row and one router where the first credential set is rejected.
    /// Expected: the invalid row is skipped without connecting; the second credential set is used.
    /// </summary>
    [Fact]
    public async Task Fleet_SkipsInvalidRows_AndFallsBackToNextCredentialSet()
    {
        LiveAuditRouterCsvParser.ParseResult input = LiveAuditRouterCsvParser.Parse(
            new StringReader("routerip,routername\nnot-an-ip,Bad\n198.18.0.10,Good\n"));
        TikFakeConnection fake = Router("6.49.23");
        WithRows(fake, OspfActivityDetector.NeighbourCommand);
        WithRows(fake, OspfActivityDetector.LsaCommand);
        WithRows(fake, "/routing/ospf/network/print");
        CredentialFactory factory = new(rejectUser: "first", fake);

        OspfPreflightAuditor auditor = new(
            factory,
            Options.Create(new LivePackageCompatibilityAuditOptions { Enabled = true, MaxConcurrentConnections = 2 }),
            Options.Create(new MikroTikOptions
            {
                Credentials =
                [
                    new MikroTikCredentialOptions { Username = "first", Password = "p1" },
                    new MikroTikCredentialOptions { Username = "second", Password = "p2" },
                ],
            }),
            NullLogger<OspfPreflightAuditor>.Instance);

        OspfPreflightReport report = await auditor.AuditAsync(input, CancellationToken.None);

        Assert.True(report.Completed);
        Assert.Equal(OspfPreflightDisposition.SkippedInput, report.Routers[0].Disposition);
        Assert.Equal(OspfPreflightDisposition.UpgradeWithoutMigration, report.Routers[1].Disposition);
        Assert.Equal(["first", "second"], factory.Usernames);
    }

    /// <summary>
    /// Scenario: every credential set is rejected.
    /// Expected: the router is reported unreachable with an authentication detail.
    /// </summary>
    [Fact]
    public async Task Fleet_AllCredentialsRejected_IsUnreachable()
    {
        LiveAuditRouterCsvParser.ParseResult input = LiveAuditRouterCsvParser.Parse(
            new StringReader("routerip\n198.18.0.10\n"));
        OspfPreflightAuditor auditor = new(
            new CredentialFactory(rejectUser: "only", new TikFakeConnection()),
            Options.Create(new LivePackageCompatibilityAuditOptions { Enabled = true }),
            Options.Create(new MikroTikOptions
            {
                Credentials = [new MikroTikCredentialOptions { Username = "only", Password = "p" }],
            }),
            NullLogger<OspfPreflightAuditor>.Instance);

        OspfPreflightReport report = await auditor.AuditAsync(input, CancellationToken.None);

        OspfPreflightRecord record = Assert.Single(report.Routers);
        Assert.Equal(OspfPreflightDisposition.Unreachable, record.Disposition);
        Assert.Equal("Authentication failed.", record.Detail);
    }

    /// <summary>
    /// Scenario: report with one blocked and one clean router.
    /// Expected: router CSV carries codes and warnings; summary counts dispositions and failure codes.
    /// </summary>
    [Fact]
    public void ReportCsv_ContainsDispositionsCodesAndCounts()
    {
        OspfPreflightReport report = new()
        {
            StartedAtUtc = DateTimeOffset.UnixEpoch,
            FinishedAtUtc = DateTimeOffset.UnixEpoch,
            Routers =
            [
                new OspfPreflightRecord
                {
                    Input = Target(),
                    Disposition = OspfPreflightDisposition.BlockedPlanInvalid,
                    OspfUsage = OspfPresenceStatus.OspfInUse,
                    FailureCodes = ["NoLoopback", "NoBackbone"],
                    Detail = "Loopback interface is missing, and more",
                },
                new OspfPreflightRecord
                {
                    Input = Target(row: 3, ip: "198.18.0.11"),
                    Disposition = OspfPreflightDisposition.UpgradeWithoutMigration,
                    OspfUsage = OspfPresenceStatus.OspfNotInUse,
                    ConfiguredOspfEntries = 2,
                    Warnings = [OspfPreflightAuditor.UnusedConfigurationWarning],
                },
            ],
        };

        string routers = OspfPreflightReportWriter.FormatRoutersCsv(report);
        string summary = OspfPreflightReportWriter.FormatSummaryCsv(report);

        Assert.Contains(",BlockedPlanInvalid,OspfInUse,", routers, StringComparison.Ordinal);
        Assert.Contains(",NoLoopback;NoBackbone,,\"Loopback interface is missing, and more\",", routers, StringComparison.Ordinal);
        Assert.Contains(",2,,UnusedOspfConfig,", routers, StringComparison.Ordinal);
        Assert.Contains("Disposition,BlockedPlanInvalid,1", summary, StringComparison.Ordinal);
        Assert.Contains("Disposition,UpgradeWithoutMigration,1", summary, StringComparison.Ordinal);
        Assert.Contains("FailureCode,NoLoopback,1", summary, StringComparison.Ordinal);
        Assert.Contains("Warning,UnusedOspfConfig,1", summary, StringComparison.Ordinal);
        Assert.Contains("Run,Completed,1", summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scenario: the dual gate with the CLI flag or config switch missing.
    /// Expected: a rejection reason unless both are present.
    /// </summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void ActivationGate_RequiresCliAndConfig(bool cli, bool config, bool rejected)
    {
        string? failure = OspfPreflightRunner.DescribeActivationFailure(cli, config);

        Assert.Equal(rejected, failure is not null);
    }

    /// <summary>
    /// Scenario: a ScheduledJobs CSV whose maintenance window has already closed and which carries result columns.
    /// Expected: every router row is a valid target; the time window and result columns are ignored.
    /// </summary>
    [Fact]
    public void ScheduledJobsCsv_IgnoresTimeWindowAndResultColumns()
    {
        LiveAuditRouterCsvParser.ParseResult parsed = LiveAuditRouterCsvParser.Parse(new StringReader(
            "DateStart,DateStop,RouterName,RouterIp,UpgradeStarted,UpgradeCompleted,Result,OspfMigration\n"
            + "2020-01-01 01:00,2020-01-01 02:00,BH04.POP136.092.KlerkskraalDam,198.18.0.10,,,,\n"
            + "2020-01-01 01:00,2020-01-01 02:00,BR01.POP011.016.Tommy,198.18.0.11,2020-01-01 01:05,,Failed,Failed\n"));

        Assert.Equal(2, parsed.ValidUnique.Count);
        Assert.Equal("BH04.POP136.092.KlerkskraalDam", parsed.ValidUnique[0].RouterName);
        Assert.Equal(IPAddress.Parse("198.18.0.11"), parsed.ValidUnique[1].RouterIp);
    }

    /// <summary>
    /// Scenario: input given via <c>--csv</c>, via <c>--input</c>, both, or neither.
    /// Expected: either one alone resolves; both or neither is rejected.
    /// </summary>
    [Theory]
    [InlineData("--csv", "jobs.csv", null, null, true)]
    [InlineData("--input", "routers.csv", null, null, true)]
    [InlineData("--csv", "jobs.csv", "--input", "routers.csv", false)]
    [InlineData("--output", "out", null, null, false)]
    public void InputPath_AcceptsCsvOrInput_NotBoth(string a1, string v1, string? a2, string? v2, bool resolved)
    {
        string[] args = a2 is null
            ? [OspfPreflightRunner.Argument, a1, v1]
            : [OspfPreflightRunner.Argument, a1, v1, a2, v2!];

        string? path = OspfPreflightRunner.ResolveInputPath(args, out string? error);

        Assert.Equal(resolved, path is not null);
        Assert.Equal(resolved, error is null);
    }

    /// <summary>
    /// Scenario: CLI flag present but <c>LivePackageCompatibilityAudit:Enabled=false</c>.
    /// Expected: exit code 2 before any connection.
    /// </summary>
    [Fact]
    public async Task Run_ConfigDisabled_ExitsWithoutConnecting()
    {
        string input = Path.Combine(Path.GetTempPath(), $"ospf-preflight-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(input, "datestart,datestop,routername,routerip\n2020-01-01 01:00,2020-01-01 02:00,R1,198.18.0.10\n");
        try
        {
            int exit = await OspfPreflightRunner.RunAsync(
                [OspfPreflightRunner.Argument, OspfPreflightRunner.CsvArgument, input],
                b => b.Configuration["LivePackageCompatibilityAudit:Enabled"] = "false");

            Assert.Equal(2, exit);
        }
        finally
        {
            File.Delete(input);
        }
    }

    /// <summary>Fake router answering identity and resource prints.</summary>
    private static TikFakeConnection Router(string version) =>
        new TikFakeConnection()
            .WithResponse(static w => w.First() == "/system/identity/print", [Row(new() { ["name"] = "BH04.POP136.092.Test" }), Done()])
            .WithResponse(
                static w => w.First() == "/system/resource/print",
                [Row(new() { ["version"] = version, ["architecture-name"] = "mipsbe" }), Done()]);

    /// <summary>Scripts a print command with the given rows.</summary>
    private static TikFakeConnection WithRows(TikFakeConnection fake, string command, params Dictionary<string, string>[] rows) =>
        fake.WithResponse(
            w => w.First() == command,
            [.. rows.Select(static r => (ITikSentence)Row(r)), Done()]);

    /// <summary>OSPF neighbour row in the given state.</summary>
    private static Dictionary<string, string> Neighbour(string state) => new()
    {
        ["router-id"] = "10.16.0.11", ["address"] = "10.0.0.1", ["interface"] = "ether1", ["state"] = state,
    };

    /// <summary>RouterOS 6 style LSA row with the given originator.</summary>
    private static Dictionary<string, string> Lsa(string originator) => new()
    {
        ["area"] = "backbone", ["type"] = "router", ["id"] = originator, ["originator"] = originator,
    };

    /// <summary>A valid pre-flight input row.</summary>
    private static LiveAuditRouterInput Target(int row = 2, string ip = "198.18.0.10") => new()
    {
        RowNumber = row,
        RouterName = "Test",
        RouterIpText = ip,
        RouterIp = IPAddress.Parse(ip),
        IsValid = true,
    };

    private static TikFakeReSentence Row(Dictionary<string, string> fields) => new(fields);

    private static TikFakeDoneSentence Done() => new();

    /// <summary>
    /// Connection factory that rejects one username with a login error and returns the fake for any other.
    /// </summary>
    private sealed class CredentialFactory(string rejectUser, ITikConnection connection) : IMikrotikConnectionFactory
    {
        private readonly Lock gate = new();

        /// <summary>Usernames tried, in order.</summary>
        public List<string> Usernames { get; } = [];

        /// <inheritdoc />
        public Task<ITikConnection> CreateAsync(MikrotikConnectionOptions options, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Usernames.Add(options.Username);
            }

            return options.Username == rejectUser
                ? Task.FromException<ITikConnection>(new InvalidOperationException("invalid user name or password"))
                : Task.FromResult(connection);
        }
    }
}
