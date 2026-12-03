// -----------------------------------------------------------------------------
// File: OspfActivityDetectorTests.cs
//
// Description:
// Tests for the OSPF-in-use gate: active neighbours and foreign LSAs make OSPF
// in use; Down neighbours, self-originated LSAs, configuration and an absent
// OSPF menu do not; unusable output is a detection failure.
//
// -----------------------------------------------------------------------------

using MikrotikWorker.Upgrade.Ospf;
using tik4net;
using tik4net.Testing;

namespace MikrotikWorker.Tests.Upgrade.Ospf;

/// <summary>
/// Tests for <see cref="OspfActivityDetector"/>.
/// </summary>
public sealed class OspfActivityDetectorTests
{
    /// <summary>
    /// Scenario: a neighbour in any non-Down state (adjacency formed or forming) with an empty LSDB.
    /// Expected: OspfInUse with one active neighbour.
    /// </summary>
    [Theory]
    [InlineData("Full")]
    [InlineData("2-Way")]
    [InlineData("Init")]
    [InlineData("ExStart")]
    [InlineData("Loading")]
    public async Task ActiveNeighbour_IsInUse(string state)
    {
        OspfPresenceResult result = await DetectAsync(Fake(neighbours: [Neighbour(state)], lsas: []));

        Assert.Equal(OspfPresenceStatus.OspfInUse, result.Status);
        Assert.Equal(1, result.ActiveNeighbourCount);
    }

    /// <summary>
    /// Scenario: no neighbours, LSDB holds the router's own LSA plus one from another router (v6 rows, no flag).
    /// Expected: OspfInUse with one foreign LSA of two; own LSA recognised from the local address.
    /// </summary>
    [Fact]
    public async Task ForeignLsa_ByOriginator_IsInUse()
    {
        OspfPresenceResult result = await DetectAsync(
            Fake(neighbours: [], lsas: [Lsa("10.92.136.44"), Lsa("10.16.0.11")]));

        Assert.Equal(OspfPresenceStatus.OspfInUse, result.Status);
        Assert.Equal(2, result.LsaCount);
        Assert.Equal(1, result.ForeignLsaCount);
    }

    /// <summary>
    /// Scenario: v7 LSAs carrying the <c>self-originated</c> flag; one cleared.
    /// Expected: OspfInUse from the flag alone, without needing local addresses.
    /// </summary>
    [Fact]
    public async Task ForeignLsa_BySelfOriginatedFlag_IsInUse()
    {
        TikFakeConnection fake = new TikFakeConnection()
            .WithResponse(static r => r.First() == OspfActivityDetector.NeighbourCommand, [new TikFakeDoneSentence()])
            .WithResponse(
                static r => r.First() == OspfActivityDetector.LsaCommand,
                [
                    Sentence(new() { ["originator"] = "10.255.0.1", ["self-originated"] = "true" }),
                    Sentence(new() { ["originator"] = "10.16.0.11", ["self-originated"] = "false" }),
                    new TikFakeDoneSentence(),
                ]);

        OspfPresenceResult result = await OspfActivityDetector.DetectAsync(fake, routerOsV7: true, CancellationToken.None);

        Assert.Equal(OspfPresenceStatus.OspfInUse, result.Status);
        Assert.Equal(1, result.ForeignLsaCount);
    }

    /// <summary>
    /// Scenario: only Down neighbours and only self-originated LSAs — own LSA identified by the configured instance
    /// router-id (not a local address) or by a local interface address.
    /// Expected: OspfNotInUse.
    /// </summary>
    [Theory]
    [InlineData("10.255.0.1")]
    [InlineData("10.92.136.44")]
    public async Task DownNeighboursAndOwnLsasOnly_IsNotInUse(string ownOriginator)
    {
        OspfPresenceResult result = await DetectAsync(
            Fake(neighbours: [Neighbour("Down")], lsas: [Lsa(ownOriginator)], instanceRouterId: "10.255.0.1"));

        Assert.Equal(OspfPresenceStatus.OspfNotInUse, result.Status);
        Assert.Equal(0, result.ActiveNeighbourCount);
        Assert.Equal(0, result.ForeignLsaCount);
        Assert.Contains("OSPF migration is not required", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scenario: OSPF is configured but idle — no neighbours and an empty LSDB.
    /// Expected: OspfNotInUse.
    /// </summary>
    [Fact]
    public async Task NoNeighboursAndEmptyLsdb_IsNotInUse()
    {
        OspfPresenceResult result = await DetectAsync(Fake(neighbours: [], lsas: []));

        Assert.Equal(OspfPresenceStatus.OspfNotInUse, result.Status);
    }

    /// <summary>
    /// Scenario: the OSPF menu does not exist (routing package not installed/enabled on RouterOS 6).
    /// Expected: OspfNotInUse — OSPF cannot be running.
    /// </summary>
    [Fact]
    public async Task OspfMenuAbsent_IsNotInUse()
    {
        TikFakeConnection fake = new TikFakeConnection()
            .WithTrap(static r => r.First() == OspfActivityDetector.NeighbourCommand, "no such command prefix");

        OspfPresenceResult result = await DetectAsync(fake);

        Assert.Equal(OspfPresenceStatus.OspfNotInUse, result.Status);
        Assert.Contains("menu is absent", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scenario: unusable OSPF state — neighbour read times out, LSA read fails, a neighbour has no state, an LSA has
    /// no originator, or local addresses cannot be read to classify LSAs.
    /// Expected: DetectionFailed, never OspfNotInUse.
    /// </summary>
    [Theory]
    [InlineData("neighbour-trap")]
    [InlineData("lsa-trap")]
    [InlineData("neighbour-no-state")]
    [InlineData("lsa-no-originator")]
    [InlineData("address-trap")]
    public async Task UnusableOutput_IsDetectionFailed(string fault)
    {
        TikFakeConnection fake = fault switch
        {
            "neighbour-trap" => new TikFakeConnection()
                .WithTrap(static r => r.First() == OspfActivityDetector.NeighbourCommand, "timeout"),
            "lsa-trap" => new TikFakeConnection()
                .WithResponse(static r => r.First() == OspfActivityDetector.NeighbourCommand, [new TikFakeDoneSentence()])
                .WithTrap(static r => r.First() == OspfActivityDetector.LsaCommand, "timeout"),
            "neighbour-no-state" => Fake(neighbours: [new() { ["router-id"] = "10.16.0.11" }], lsas: []),
            "lsa-no-originator" => Fake(neighbours: [], lsas: [new() { ["type"] = "router" }]),
            _ => new TikFakeConnection()
                .WithResponse(static r => r.First() == OspfActivityDetector.NeighbourCommand, [new TikFakeDoneSentence()])
                .WithResponse(
                    static r => r.First() == OspfActivityDetector.LsaCommand,
                    [Sentence(Lsa("10.16.0.11")), new TikFakeDoneSentence()])
                .WithResponse(
                    static r => r.First() == OspfActivityDetector.InstanceCommand,
                    [Sentence(new() { ["router-id"] = "0.0.0.0" }), new TikFakeDoneSentence()])
                .WithTrap(static r => r.First() == OspfActivityDetector.AddressCommand, "timeout"),
        };

        OspfPresenceResult result = await DetectAsync(fake);

        Assert.Equal(OspfPresenceStatus.DetectionFailed, result.Status);
        Assert.StartsWith("OSPF usage detection failed:", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Scenario: the caller cancels before detection.
    /// Expected: cancellation propagates instead of being reported as a detection failure.
    /// </summary>
    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OspfActivityDetector.DetectAsync(Fake(neighbours: [], lsas: []), routerOsV7: false, cts.Token));
    }

    /// <summary>
    /// Scenario: OSPF configuration is read for the unused-configuration warning on RouterOS 6 (network statements)
    /// and RouterOS 7 (interface-templates), with a mix of enabled and disabled entries.
    /// Expected: only enabled entries are counted, from the version-appropriate menu.
    /// </summary>
    [Theory]
    [InlineData(false, "/routing/ospf/network/print")]
    [InlineData(true, "/routing/ospf/interface-template/print")]
    public async Task CountConfiguredOspfEntries_CountsEnabledEntriesFromVersionMenu(bool routerOsV7, string command)
    {
        TikFakeConnection fake = new TikFakeConnection().WithResponse(
            r => r.First() == command,
            [
                Sentence(new() { [".id"] = "*1", ["disabled"] = "false" }),
                Sentence(new() { [".id"] = "*2", ["disabled"] = "true" }),
                Sentence(new() { [".id"] = "*3" }),
                new TikFakeDoneSentence(),
            ]);

        int? count = await OspfActivityDetector.CountConfiguredOspfEntriesAsync(fake, routerOsV7, CancellationToken.None);

        Assert.Equal(2, count);
    }

    /// <summary>
    /// Scenario: the OSPF configuration menu traps.
    /// Expected: null — the count is diagnostic only and never fails the gate.
    /// </summary>
    [Fact]
    public async Task CountConfiguredOspfEntries_ReadFailure_ReturnsNull()
    {
        TikFakeConnection fake = new TikFakeConnection()
            .WithTrap(static r => r.First() == "/routing/ospf/network/print", "no such command prefix");

        Assert.Null(await OspfActivityDetector.CountConfiguredOspfEntriesAsync(fake, routerOsV7: false, CancellationToken.None));
    }

    /// <summary>
    /// Scenario: OSPF not in use and enabled OSPF configuration exists.
    /// Expected: status stays OspfNotInUse (upgrade proceeds) and the detail warns the configuration is unused.
    /// </summary>
    [Fact]
    public async Task WithUnusedConfiguration_KeepsNotInUse_AndWarns()
    {
        OspfPresenceResult result = (await DetectAsync(Fake(neighbours: [], lsas: []))).WithUnusedConfiguration(3);

        Assert.Equal(OspfPresenceStatus.OspfNotInUse, result.Status);
        Assert.Equal(3, result.ConfiguredOspfEntryCount);
        Assert.Contains("3 enabled OSPF configuration entries are present but unused", result.Detail, StringComparison.Ordinal);
    }

    /// <summary>Runs RouterOS 6 detection against <paramref name="fake"/>.</summary>
    private static Task<OspfPresenceResult> DetectAsync(TikFakeConnection fake) =>
        OspfActivityDetector.DetectAsync(fake, routerOsV7: false, CancellationToken.None);

    /// <summary>
    /// Fake scripted with neighbour and LSA rows, one OSPF instance and local address 10.92.136.44/24.
    /// </summary>
    private static TikFakeConnection Fake(
        Dictionary<string, string>[] neighbours,
        Dictionary<string, string>[] lsas,
        string instanceRouterId = "0.0.0.0") =>
        new TikFakeConnection()
            .WithResponse(static r => r.First() == OspfActivityDetector.NeighbourCommand, Sentences(neighbours))
            .WithResponse(static r => r.First() == OspfActivityDetector.LsaCommand, Sentences(lsas))
            .WithResponse(
                static r => r.First() == OspfActivityDetector.InstanceCommand,
                Sentences([new() { ["name"] = "default", ["router-id"] = instanceRouterId }]))
            .WithResponse(
                static r => r.First() == OspfActivityDetector.AddressCommand,
                Sentences([new() { ["address"] = "10.92.136.44/24", ["interface"] = "ether1" }]));

    /// <summary>Rows followed by a done sentence.</summary>
    private static ITikSentence[] Sentences(Dictionary<string, string>[] rows) =>
        [.. rows.Select(Sentence), new TikFakeDoneSentence()];

    /// <summary>Wraps a row as a reply sentence.</summary>
    private static ITikSentence Sentence(Dictionary<string, string> row) => new TikFakeReSentence(row);

    /// <summary>OSPF neighbour row in <paramref name="state"/>.</summary>
    private static Dictionary<string, string> Neighbour(string state) => new()
    {
        ["router-id"] = "10.16.0.11",
        ["address"] = "10.92.136.1",
        ["interface"] = "ether1",
        ["state"] = state,
    };

    /// <summary>RouterOS 6 style LSA row (no self-originated flag) from <paramref name="originator"/>.</summary>
    private static Dictionary<string, string> Lsa(string originator) => new()
    {
        ["area"] = "backbone",
        ["type"] = "router",
        ["id"] = originator,
        ["originator"] = originator,
    };
}
