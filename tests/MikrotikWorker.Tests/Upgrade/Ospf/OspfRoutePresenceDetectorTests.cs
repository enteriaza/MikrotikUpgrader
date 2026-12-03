// -----------------------------------------------------------------------------
// File: OspfRoutePresenceDetectorTests.cs
//
// Description:
// Tests for the /ip/route/print OSPF-presence gate: OSPF-learned route
// classification from RouterOS v6 route-source flags and OSPF-only properties,
// and fail-closed reporting of unusable route output.
//
// -----------------------------------------------------------------------------

using MikrotikWorker.Upgrade.Ospf;
using tik4net;
using tik4net.Testing;

namespace MikrotikWorker.Tests.Upgrade.Ospf;

/// <summary>
/// Tests for <see cref="OspfRoutePresenceDetector"/>.
/// </summary>
public sealed class OspfRoutePresenceDetectorTests
{
    /// <summary>
    /// Scenario: the route table holds connected, static, and one OSPF-learned (<c>ospf=true</c>) route.
    /// Expected: OspfRoutesPresent with one OSPF route out of three.
    /// </summary>
    [Fact]
    public async Task OspfFlagTrue_IsOspfRoutesPresent()
    {
        OspfPresenceResult result = await DetectAsync(Connected(), StaticDefault(), Ospf());

        Assert.Equal(OspfPresenceStatus.OspfRoutesPresent, result.Status);
        Assert.Equal(3, result.RouteCount);
        Assert.Equal(1, result.OspfRouteCount);
    }

    /// <summary>
    /// Scenario: OSPF routes expressed as an empty-valued <c>ospf</c> flag, or only by OSPF-only properties.
    /// Expected: each is classified as OSPF-learned.
    /// </summary>
    [Theory]
    [InlineData("ospf", "")]
    [InlineData("ospf", "yes")]
    [InlineData("ospf-type", "external-type-1")]
    [InlineData("ospf-metric", "30")]
    public async Task OspfFlagOrOspfOnlyProperty_IsOspfRoutesPresent(string field, string value)
    {
        Dictionary<string, string> route = new()
        {
            ["dst-address"] = "172.31.253.2/32",
            ["gateway"] = "172.31.252.45",
            ["distance"] = "110",
            ["active"] = "true",
            ["dynamic"] = "true",
            [field] = value,
        };

        OspfPresenceResult result = await DetectAsync(Connected(), route);

        Assert.Equal(OspfPresenceStatus.OspfRoutesPresent, result.Status);
        Assert.Equal(1, result.OspfRouteCount);
    }

    /// <summary>
    /// Scenario: the route table holds only connected and static routes, with <c>ospf</c> absent or <c>false</c>.
    /// Expected: NoOspfRoutes.
    /// </summary>
    [Fact]
    public async Task NoOspfRoutes_IsNoOspfRoutes()
    {
        Dictionary<string, string> staticWithFalseFlag = StaticDefault();
        staticWithFalseFlag["ospf"] = "false";

        OspfPresenceResult result = await DetectAsync(Connected(), staticWithFalseFlag);

        Assert.Equal(OspfPresenceStatus.NoOspfRoutes, result.Status);
        Assert.Equal(2, result.RouteCount);
        Assert.Equal(0, result.OspfRouteCount);
    }

    /// <summary>
    /// Scenario: an inactive OSPF route (flags <c>Do</c>, no <c>A</c>).
    /// Expected: still counts as received via OSPF.
    /// </summary>
    [Fact]
    public async Task InactiveOspfRoute_IsStillOspfLearned()
    {
        Dictionary<string, string> inactive = Ospf();
        inactive["active"] = "false";

        OspfPresenceResult result = await DetectAsync(Connected(), inactive);

        Assert.Equal(OspfPresenceStatus.OspfRoutesPresent, result.Status);
    }

    /// <summary>
    /// Scenario: unusable output — empty table, row without dst-address, unsupported flag value, or an
    /// <c>ospf=false</c> row carrying OSPF properties.
    /// Expected: DetectionFailed, never NoOspfRoutes.
    /// </summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("no-dst")]
    [InlineData("bad-flag")]
    [InlineData("contradictory")]
    public async Task UnusableOutput_IsDetectionFailed(string shape)
    {
        Dictionary<string, string>[] rows = shape switch
        {
            "empty" => [],
            "no-dst" => [new Dictionary<string, string> { [".id"] = "*9", ["gateway"] = "ether1" }],
            "bad-flag" => [Connected(), With(Ospf(), "ospf", "maybe")],
            "contradictory" => [Connected(), With(Ospf(), "ospf", "false")],
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        OspfPresenceResult result = await DetectAsync(rows);

        Assert.Equal(OspfPresenceStatus.DetectionFailed, result.Status);
        Assert.StartsWith("OSPF presence detection failed", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scenario: <c>/ip/route/print</c> returns a trap.
    /// Expected: DetectionFailed naming the command, not an exception and not NoOspfRoutes.
    /// </summary>
    [Fact]
    public async Task RoutePrintTrap_IsDetectionFailed()
    {
        TikFakeConnection fake = new TikFakeConnection()
            .WithTrap(static rows => rows.First() == "/ip/route/print", "timeout");

        OspfPresenceResult result = await OspfRoutePresenceDetector.DetectAsync(fake, CancellationToken.None);

        Assert.Equal(OspfPresenceStatus.DetectionFailed, result.Status);
        Assert.Contains("/ip/route/print", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scenario: the caller token is already cancelled.
    /// Expected: cancellation propagates rather than being reported as a detection failure.
    /// </summary>
    [Fact]
    public async Task Cancellation_Propagates()
    {
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();
        TikFakeConnection fake = RouteTable(Connected());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OspfRoutePresenceDetector.DetectAsync(fake, cts.Token));
    }

    /// <summary>Runs the detector against a fake whose <c>/ip/route/print</c> returns <paramref name="rows"/>.</summary>
    private static Task<OspfPresenceResult> DetectAsync(params Dictionary<string, string>[] rows) =>
        OspfRoutePresenceDetector.DetectAsync(RouteTable(rows), CancellationToken.None);

    /// <summary>Builds a fake connection scripted with the given <c>/ip/route/print</c> rows.</summary>
    private static TikFakeConnection RouteTable(params Dictionary<string, string>[] rows) =>
        new TikFakeConnection().WithResponse(
            static r => r.First() == "/ip/route/print",
            [
                .. rows.Select(static row => (ITikSentence)new TikFakeReSentence(row)),
                new TikFakeDoneSentence(),
            ]);

    /// <summary>Returns <paramref name="row"/> with <paramref name="field"/> set to <paramref name="value"/>.</summary>
    private static Dictionary<string, string> With(Dictionary<string, string> row, string field, string value)
    {
        row[field] = value;
        return row;
    }

    /// <summary>RouterOS v6 API row for a connected (ADC) route.</summary>
    private static Dictionary<string, string> Connected() => new()
    {
        [".id"] = "*1",
        ["dst-address"] = "10.92.136.0/24",
        ["pref-src"] = "10.92.136.44",
        ["gateway"] = "ether1",
        ["distance"] = "0",
        ["active"] = "true",
        ["dynamic"] = "true",
        ["connect"] = "true",
        ["disabled"] = "false",
    };

    /// <summary>RouterOS v6 API row for a static (AS) default route.</summary>
    private static Dictionary<string, string> StaticDefault() => new()
    {
        [".id"] = "*2",
        ["dst-address"] = "0.0.0.0/0",
        ["gateway"] = "10.92.136.1",
        ["distance"] = "1",
        ["active"] = "true",
        ["static"] = "true",
        ["disabled"] = "false",
    };

    /// <summary>RouterOS v6 API row for an OSPF-learned (ADo) route.</summary>
    private static Dictionary<string, string> Ospf() => new()
    {
        [".id"] = "*3",
        ["dst-address"] = "10.16.0.11/32",
        ["gateway"] = "10.92.136.1",
        ["distance"] = "110",
        ["ospf-metric"] = "20",
        ["ospf-type"] = "intra-area",
        ["active"] = "true",
        ["dynamic"] = "true",
        ["ospf"] = "true",
        ["disabled"] = "false",
    };
}
