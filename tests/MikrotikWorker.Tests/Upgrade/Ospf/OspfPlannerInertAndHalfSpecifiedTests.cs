// -----------------------------------------------------------------------------
// File: OspfPlannerInertAndHalfSpecifiedTests.cs
//
// Description:
// Unit tests for planner handling of inert RouterOS 6 OSPF configuration
// (statements and interface entries RouterOS never activates), duplicate
// dynamic interface rows, and RouterOS 7 half-specified backhaul templates.
//
// -----------------------------------------------------------------------------

using System.Net;
using MikrotikWorker.Upgrade.Ospf;

namespace MikrotikWorker.Tests.Upgrade.Ospf;

/// <summary>
/// Planner rules derived from fleet pre-flight failures on BR boards.
/// </summary>
public sealed class OspfPlannerInertAndHalfSpecifiedTests
{
    /// <summary>
    /// Scenario: a v6 backbone network statement (100.67.92.0/24) that no local address falls in.
    /// Expected: the plan succeeds, the statement produces no backhaul, and a note records it as inert.
    /// </summary>
    [Fact]
    public void V6_BackboneNetworkMatchingNoAddress_IsInertAndSkipped()
    {
        OspfCaptureSnapshot snapshot = V6(networks:
        [
            Net("backbone", "10.16.0.1/32"),
            Net("backbone", "10.0.0.0/30"),
            Net("backbone", "100.67.92.0/24"),
            Net("site", "10.10.0.0/16"),
        ]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanBackhaulTemplate backhaul = Assert.Single(result.Plan.ActiveBackhauls);
        Assert.Equal("10.0.0.0/30", backhaul.NetworkCidr);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("100.67.92.0/24", StringComparison.Ordinal)
            && n.Contains("never activates", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a v6 backbone /30 on a passive stub interface (camera/PM link) with no OSPF neighbour.
    /// Expected: the plan succeeds; the /30 is a stub advertisement, not a backhaul.
    /// </summary>
    [Fact]
    public void V6_BackboneStubOnPassiveInterfaceWithoutNeighbour_IsNotABackhaul()
    {
        OspfCaptureSnapshot snapshot = V6(
            networks: [.. BaselineNetworks, Net("backbone", "10.0.0.4/30")],
            interfaces: [Iface("ether1", "ptp", "100"), Passive("ether2")],
            addresses: [.. BaselineAddresses, Addr("10.0.0.5/30", "10.0.0.4", "ether2")]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal("ether1", Assert.Single(result.Plan.ActiveBackhauls).Interface);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("10.0.0.4/30", StringComparison.Ordinal)
            && n.Contains("stub advertisement", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a v6 backbone /30 on an explicit broadcast interface that has a Full neighbour.
    /// Expected: the plan succeeds with a broadcast backhaul (not converted to ptp) and a flagged note.
    /// </summary>
    [Fact]
    public void V6_BackboneNetworkOnBroadcastInterfaceWithFullNeighbour_KeepsBroadcast()
    {
        OspfCaptureSnapshot snapshot = V6(
            networks: [.. BaselineNetworks, Net("backbone", "10.0.0.4/30")],
            interfaces: [Iface("ether1", "ptp", "100"), Iface("ether2", "broadcast", "10")],
            addresses: [.. BaselineAddresses, Addr("10.0.0.5/30", "10.0.0.4", "ether2")],
            neighbours: [new OspfNeighbourRow { Address = "10.0.0.6", State = "Full", Interface = "ether2" }]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanBackhaulTemplate broadcast = Assert.Single(result.Plan.ActiveBackhauls, b => b.Interface == "ether2");
        Assert.Equal("broadcast", broadcast.Type);
        Assert.Equal("10.0.0.4/30", broadcast.NetworkCidr);
        Assert.Equal("ptp", Assert.Single(result.Plan.ActiveBackhauls, b => b.Interface == "ether1").Type);
        Assert.Contains(result.Plan.NormalisationNotes, n =>
            n.StartsWith(OspfMigrationPlanner.NonPtpBackhaulNotePrefix, StringComparison.Ordinal) && n.Contains("'ether2'", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a v6 backbone /30 on a broadcast interface with no OSPF neighbour.
    /// Expected: it is a stub advertisement, not a backhaul.
    /// </summary>
    [Fact]
    public void V6_BackboneNetworkOnBroadcastInterfaceWithoutNeighbour_IsNotABackhaul()
    {
        OspfCaptureSnapshot snapshot = V6(
            networks: [.. BaselineNetworks, Net("backbone", "10.0.0.4/30")],
            interfaces: [Iface("ether1", "ptp", "100"), Iface("ether2", "broadcast", "10")],
            addresses: [.. BaselineAddresses, Addr("10.0.0.5/30", "10.0.0.4", "ether2")]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal("ether1", Assert.Single(result.Plan.ActiveBackhauls).Interface);
    }

    /// <summary>
    /// Scenario: an active PTP server LAN (a /28 on Public_Servers_Bridge) in the backbone with no OSPF neighbour.
    /// Expected: the plan succeeds; the LAN is neither a backhaul nor an error.
    /// </summary>
    [Fact]
    public void V6_ActivePtpLanWithoutNeighbour_IsNotABackhaul()
    {
        OspfCaptureSnapshot snapshot = V6(
            networks: [.. BaselineNetworks, Net("backbone", "196.216.132.224/28")],
            interfaces: [Iface("ether1", "ptp", "100"), Iface("Public_Servers_Bridge", "ptp", "12")],
            addresses: [.. BaselineAddresses, Addr("196.216.132.225/28", "196.216.132.224", "Public_Servers_Bridge")],
            neighbours: [new OspfNeighbourRow { Address = "10.0.0.2", State = "Full", Interface = "ether1" }]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal("ether1", Assert.Single(result.Plan.ActiveBackhauls).Interface);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("196.216.132.224/28", StringComparison.Ordinal)
            && n.Contains("LAN", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a backbone public pool (196.216.132.0/22) that activates only on dynamic PPPoE sessions, whose OSPF
    /// interface rows are active PTP (default interface=all passive=no), and whose local address is the loopback.
    /// Expected: the plan succeeds; neither the pool nor the sessions are treated as backhauls.
    /// </summary>
    [Fact]
    public void V6_PppoeCustomerPoolAndSessions_AreNotBackhauls()
    {
        OspfCaptureSnapshot snapshot = V6(
            networks: [.. BaselineNetworks, Net("backbone", "196.216.132.0/22")],
            interfaces:
            [
                Iface("ether1", "ptp", "100"),
                Iface("<pppoe-cust1>", "ptp", "1"),
                Iface("<pppoe-cust2>", "ptp", "1"),
            ],
            addresses:
            [
                .. BaselineAddresses,
                Addr("10.16.0.1/32", "196.216.134.60", "<pppoe-cust1>"),
                Addr("10.16.0.1/32", "196.216.134.61", "<pppoe-cust2>"),
            ]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal("ether1", Assert.Single(result.Plan.ActiveBackhauls).Interface);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("196.216.132.0/22", StringComparison.Ordinal)
            && n.Contains("PPPoE", StringComparison.Ordinal));
        Assert.Contains(result.Plan.NormalisationNotes, n => n.StartsWith("2 active OSPF interface(s)", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a PPPoE session interface with a Full OSPF neighbour (a PPPoE-carried backhaul).
    /// Expected: the plan fails closed rather than discarding the adjacency.
    /// </summary>
    [Fact]
    public void V6_PppoeSessionWithFullNeighbour_StillFails()
    {
        OspfCaptureSnapshot snapshot = V6(
            interfaces: [Iface("ether1", "ptp", "100"), Iface("<pppoe-br145>", "ptp", "10")],
            addresses: [.. BaselineAddresses, Addr("10.16.0.1/32", "10.10.5.1", "<pppoe-br145>")],
            neighbours: [new OspfNeighbourRow { Address = "10.10.5.1", State = "Full", Interface = "<pppoe-br145>" }]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Plan.ValidationErrors, e => e.Contains("<pppoe-br145>", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: RouterOS 6 lists two dynamic OSPF interface rows for ether1 (one per activated address).
    /// Expected: the backbone /30 maps to a single backhaul instead of failing with matches=2.
    /// </summary>
    [Fact]
    public void V6_DuplicateDynamicInterfaceRows_MapToOneBackhaul()
    {
        OspfCaptureSnapshot snapshot = V6(interfaces:
        [
            Iface("ether1", "ptp", "100"),
            Iface("ether1", "ptp", "100"),
        ]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal("ether1", Assert.Single(result.Plan.ActiveBackhauls).Interface);
    }

    /// <summary>
    /// Scenario: an active PTP OSPF interface entry (ether5) whose interface has no address in any OSPF network.
    /// Expected: the entry is inert on RouterOS 6, so the plan succeeds with a note.
    /// </summary>
    [Fact]
    public void V6_ActivePtpInterfaceWithNoCoveredAddress_IsInertAndSkipped()
    {
        OspfCaptureSnapshot snapshot = V6(interfaces:
        [
            Iface("ether1", "ptp", "100"),
            Iface("ether5", "ptp", "10"),
        ]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Single(result.Plan.ActiveBackhauls);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("'ether5'", StringComparison.Ordinal)
            && n.Contains("never runs OSPF", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: an active PTP OSPF interface on the management bridge, covered only by a site network, with no neighbour.
    /// Expected: the plan succeeds; the interface becomes passive under the site matcher.
    /// </summary>
    [Fact]
    public void V6_SiteOnlyActivePtpInterfaceWithoutNeighbour_BecomesPassive()
    {
        OspfCaptureSnapshot snapshot = V6(interfaces:
        [
            Iface("ether1", "ptp", "100"),
            Iface("bridge-local", "ptp", "10"),
        ]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("'bridge-local'", StringComparison.Ordinal)
            && n.Contains("becomes passive", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: the same site-only active PTP interface, but a Full neighbour is formed on it.
    /// Expected: the plan fails closed, because making it passive would drop a live adjacency.
    /// </summary>
    [Fact]
    public void V6_SiteOnlyActivePtpInterfaceWithFullNeighbour_StillFails()
    {
        OspfCaptureSnapshot snapshot = V6(
            interfaces:
            [
                Iface("ether1", "ptp", "100"),
                Iface("bridge-local", "ptp", "10"),
            ],
            neighbours: [new OspfNeighbourRow { Address = "10.10.1.2", State = "Full", Interface = "bridge-local" }]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Plan.ValidationErrors, e => e.Contains("'bridge-local'", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a v7 active backbone PTP template that sets only networks=10.0.0.0/30.
    /// Expected: the interface is resolved from the address table and the source template is recorded as superseded.
    /// </summary>
    [Fact]
    public void V7_NetworksOnlyBackhaulTemplate_ResolvesInterfaceAndRecordsSuperseded()
    {
        OspfCaptureSnapshot snapshot = V7(new OspfInterfaceTemplateRow
        {
            Area = "backbone",
            Networks = "10.0.0.0/30",
            Type = "ptp",
            Cost = "62",
            Passive = false,
        });

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanBackhaulTemplate backhaul = Assert.Single(result.Plan.ActiveBackhauls);
        Assert.Equal("ether1", backhaul.Interface);
        Assert.Equal("10.0.0.0/30", backhaul.NetworkCidr);
        Assert.Equal(10, backhaul.Cost);
        Assert.Contains(result.Plan.SupersededTemplates, s =>
            string.IsNullOrEmpty(s.Interfaces) && s.NetworkCidr == "10.0.0.0/30" && !s.Passive);
    }

    /// <summary>
    /// Scenario: a v7 active backbone PTP template that sets only interfaces=ether1.
    /// Expected: the network is resolved from ether1's single /30 and the source template is recorded as superseded.
    /// </summary>
    [Fact]
    public void V7_InterfacesOnlyBackhaulTemplate_ResolvesNetworkAndRecordsSuperseded()
    {
        OspfCaptureSnapshot snapshot = V7(new OspfInterfaceTemplateRow
        {
            Area = "backbone",
            Interfaces = "ether1",
            Type = "ptp",
            Passive = false,
        });

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanBackhaulTemplate backhaul = Assert.Single(result.Plan.ActiveBackhauls);
        Assert.Equal("ether1", backhaul.Interface);
        Assert.Equal("10.0.0.0/30", backhaul.NetworkCidr);
        Assert.Contains(result.Plan.SupersededTemplates, s => s.Interfaces == "ether1" && !s.Passive);
    }

    /// <summary>
    /// Scenario: cleanup inventory holds the planned backhaul plus the original interfaces-only template on the same interface.
    /// Expected: the original template is KnownLegacy (removable), not Unknown (which would fail cleanup closed).
    /// </summary>
    [Fact]
    public void V7_InterfacesOnlySourceTemplate_IsKnownLegacyDuringCleanup()
    {
        OspfMigrationPlan plan = OspfMigrationPlanner.Build(V7(new OspfInterfaceTemplateRow
        {
            Area = "backbone",
            Interfaces = "ether1",
            Type = "ptp",
            Passive = false,
        })).Plan;
        OspfSupersededTemplateIdentity source = Assert.Single(plan.SupersededTemplates, s => s.Interfaces == "ether1");
        OspfPlanBackhaulTemplate backhaul = Assert.Single(plan.ActiveBackhauls);

        List<OspfTemplateInventoryRow> rows =
        [
            new()
            {
                Id = "*1",
                Area = backhaul.AreaName,
                Interfaces = backhaul.Interface,
                Networks = backhaul.NetworkCidr,
                Type = "ptp",
                Cost = "10",
                Passive = false,
                AreaInstanceName = source.AreaInstanceName,
            },
            new()
            {
                Id = "*2",
                Area = plan.PassiveLoopbacks[0].AreaName,
                Interfaces = plan.PassiveLoopbacks[0].Interface,
                Networks = plan.PassiveLoopbacks[0].NetworkCidr,
                Passive = true,
                AreaInstanceName = source.AreaInstanceName,
            },
            new()
            {
                Id = "*A",
                Area = plan.PassiveSiteNetworks[0].AreaName,
                Interfaces = "all",
                Networks = plan.PassiveSiteNetworks[0].NetworkCidr,
                Passive = true,
                AreaInstanceName = source.AreaInstanceName,
            },
            new()
            {
                Id = "*L",
                Area = source.AreaName,
                Interfaces = "ether1",
                Networks = string.Empty,
                Type = "ptp",
                Passive = false,
                AreaInstanceName = source.AreaInstanceName,
            },
        ];

        OspfTemplateClassificationReport report = OspfTemplateCleanupClassifier.ClassifyOrThrow(plan, rows);

        Assert.Equal("*L", Assert.Single(report.KnownLegacy).Row.Id);
        Assert.Empty(report.Unknown);
    }

    /// <summary>
    /// Scenario: an interfaces-only v7 backbone template on an interface carrying two /30 subnets.
    /// Expected: the plan fails closed because the network cannot be resolved unambiguously.
    /// </summary>
    [Fact]
    public void V7_InterfacesOnlyBackhaulTemplateWithTwoSubnets_Fails()
    {
        OspfCaptureSnapshot snapshot = V7(
            new OspfInterfaceTemplateRow { Area = "backbone", Interfaces = "ether1", Type = "ptp", Passive = false },
            extraAddresses: [Addr("10.0.0.5/30", "10.0.0.4", "ether1")]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Plan.ValidationErrors, e => e.Contains("expected exactly one", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: a networks-only v7 backbone template that matches no local /30, alongside a full backhaul template.
    /// Expected: the plan succeeds, the inert template produces no backhaul, and it is noted.
    /// </summary>
    [Fact]
    public void V7_NetworksOnlyTemplateMatchingNoAddress_IsInert()
    {
        OspfCaptureSnapshot snapshot = V7(
            new OspfInterfaceTemplateRow
            {
                Area = "backbone",
                Interfaces = "ether1",
                Networks = "10.0.0.0/30",
                Type = "ptp",
                Cost = "10",
                Passive = false,
            },
            extraTemplates:
            [
                new OspfInterfaceTemplateRow { Area = "backbone", Networks = "10.99.0.0/30", Type = "ptp", Passive = false },
            ]);

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(snapshot);

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Single(result.Plan.ActiveBackhauls);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.Contains("10.99.0.0/30", StringComparison.Ordinal)
            && n.Contains("never", StringComparison.Ordinal));
    }

    private static readonly OspfNetworkRow[] BaselineNetworks =
    [
        Net("backbone", "10.16.0.1/32"),
        Net("backbone", "10.0.0.0/30"),
        Net("site", "10.10.0.0/16"),
    ];

    private static readonly OspfIpAddressRow[] BaselineAddresses =
    [
        Addr("10.16.0.1/32", "10.16.0.1", "lo"),
        Addr("10.0.0.1/30", "10.0.0.0", "ether1"),
        Addr("10.10.1.1/24", "10.10.1.0", "bridge-local"),
    ];

    private static OspfInterfaceRow Passive(string name) => new()
    {
        Interface = name,
        NetworkType = "ptp",
        Cost = "1",
        Passive = true,
    };

    private static OspfCaptureSnapshot V6(
        IReadOnlyList<OspfNetworkRow>? networks = null,
        IReadOnlyList<OspfInterfaceRow>? interfaces = null,
        IReadOnlyList<OspfIpAddressRow>? addresses = null,
        IReadOnlyList<OspfNeighbourRow>? neighbours = null) =>
        new()
        {
            ImportId = Guid.NewGuid(),
            JobId = "import:1",
            RouterIp = IPAddress.Parse("10.0.0.1"),
            Identity = "BR01.POP001.001.access",
            RouterOsVersion = "6.49.23",
            Architecture = "mipsbe",
            SourceKind = OspfCaptureSourceKind.RouterOsV6,
            Instances = [new OspfInstanceRow { Name = "default", RouterId = "10.16.0.1", IsDefault = true }],
            Areas = [Backbone(), SiteArea()],
            AreaRanges = [new OspfAreaRangeRow { Area = "site", Range = "10.10.0.0/16" }],
            Networks = networks ??
            [
                Net("backbone", "10.16.0.1/32"),
                Net("backbone", "10.0.0.0/30"),
                Net("site", "10.10.0.0/16"),
            ],
            Interfaces = interfaces ?? [Iface("ether1", "ptp", "100")],
            IpAddresses = addresses ??
            [
                Addr("10.16.0.1/32", "10.16.0.1", "lo"),
                Addr("10.0.0.1/30", "10.0.0.0", "ether1"),
                Addr("10.10.1.1/24", "10.10.1.0", "bridge-local"),
            ],
            Neighbours = neighbours ?? [],
            RoutingFilters = [],
            OspfV3Objects = [],
        };

    private static OspfCaptureSnapshot V7(
        OspfInterfaceTemplateRow backhaulTemplate,
        IReadOnlyList<OspfInterfaceTemplateRow>? extraTemplates = null,
        IReadOnlyList<OspfIpAddressRow>? extraAddresses = null) =>
        new()
        {
            ImportId = Guid.NewGuid(),
            JobId = "job",
            RouterIp = IPAddress.Parse("10.0.0.1"),
            Identity = "BR01",
            RouterOsVersion = "7.23.8",
            Architecture = "arm64",
            SourceKind = OspfCaptureSourceKind.RouterOsV7,
            Instances = [new OspfInstanceRow { Name = "default-v2", RouterId = "10.16.0.1", Version = "2" }],
            Areas = [Backbone(), SiteArea()],
            AreaRanges = [new OspfAreaRangeRow { Area = "site", Range = "10.10.0.0/16" }],
            InterfaceTemplates =
            [
                backhaulTemplate,
                new OspfInterfaceTemplateRow { Area = "backbone", Interfaces = "lo", Networks = "10.16.0.1/32", Passive = true },
                new OspfInterfaceTemplateRow { Area = "site", Networks = "10.10.0.0/16", Passive = true },
                .. extraTemplates ?? [],
            ],
            IpAddresses =
            [
                Addr("10.16.0.1/32", "10.16.0.1", "lo"),
                Addr("10.0.0.1/30", "10.0.0.0", "ether1"),
                Addr("10.10.1.1/24", "10.10.1.0", "bridge-local"),
                .. extraAddresses ?? [],
            ],
            RoutingFilters = [],
            OspfV3Objects = [],
        };

    private static OspfAreaRow Backbone() => new() { Name = "backbone", AreaId = "0.0.0.0", Type = "default" };

    private static OspfAreaRow SiteArea() => new() { Name = "site", AreaId = "10.16.0.1", Type = "stub" };

    private static OspfNetworkRow Net(string area, string network) => new() { Area = area, Network = network };

    private static OspfInterfaceRow Iface(string name, string type, string cost) => new()
    {
        Interface = name,
        NetworkType = type,
        Cost = cost,
        Passive = false,
    };

    private static OspfIpAddressRow Addr(string address, string network, string iface) => new()
    {
        Address = address,
        Network = network,
        Interface = iface,
    };
}
