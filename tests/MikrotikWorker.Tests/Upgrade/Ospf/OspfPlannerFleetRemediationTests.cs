// -----------------------------------------------------------------------------
// File: OspfPlannerFleetRemediationTests.cs
//
// Description:
// Unit tests for planner remediation of fleet configuration drift: Router ID
// loopback in the site area, site matchers containing backhaul subnets, site
// area-id not equal to the Loopback Router ID, and broadcast/ptmp backhauls.
//
// -----------------------------------------------------------------------------

using System.Net;
using MikrotikWorker.Upgrade.Ospf;

namespace MikrotikWorker.Tests.Upgrade.Ospf;

/// <summary>
/// Planner remediation rules derived from the BN fleet pre-flight.
/// </summary>
public sealed class OspfPlannerFleetRemediationTests
{
    private static readonly OspfInterfaceTemplateRow BackhaulTemplate = new()
    {
        Area = "backbone",
        Interfaces = "ether1",
        Networks = "10.0.0.0/30",
        Type = "ptp",
        Cost = "10",
        Passive = false,
    };

    private static readonly OspfInterfaceTemplateRow BackboneLoopbackTemplate = new()
    {
        Area = "backbone",
        Interfaces = "lo",
        Networks = "10.16.0.1/32",
        Passive = true,
    };

    private static readonly OspfInterfaceTemplateRow SiteTemplate = new()
    {
        Area = "site",
        Networks = "10.10.0.0/16",
        Passive = true,
    };

    private static readonly OspfNeighbourRow BackhaulNeighbour = new() { Address = "10.0.0.2", State = "Full" };

    /// <summary>
    /// Scenario: a v7 router advertises its Router ID loopback /32 only in the site area.
    /// Expected: the plan succeeds with a passive backbone loopback, a flagged note, no site matcher for the /32, and
    /// the source template recorded as superseded.
    /// </summary>
    [Fact]
    public void V7_LoopbackInSiteArea_MovesToBackbone()
    {
        OspfInterfaceTemplateRow siteLoopback = new()
        {
            Area = "site",
            Interfaces = "lo",
            Networks = "10.16.0.1/32",
            Type = "ptp",
            Cost = "1",
            Passive = false,
        };

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V7([BackhaulTemplate, siteLoopback, SiteTemplate]));

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanLoopbackTemplate loop = Assert.Single(result.Plan.PassiveLoopbacks);
        Assert.Equal("backbone", loop.AreaName);
        Assert.Equal("10.16.0.1/32", loop.NetworkCidr);
        Assert.Equal("lo", loop.Interface);
        Assert.DoesNotContain(result.Plan.PassiveSiteNetworks, s => s.NetworkCidr.Contains("10.16.0.1/32", StringComparison.Ordinal));
        Assert.Contains(result.Plan.NormalisationNotes, n => n.StartsWith(OspfMigrationPlanner.LoopbackMovedNotePrefix, StringComparison.Ordinal));
        Assert.Contains(result.Plan.SupersededTemplates, s => s.AreaName == "site" && s.NetworkCidr == "10.16.0.1/32");
    }

    /// <summary>
    /// Scenario: cleanup inventory holds the planned templates plus the original site-area loopback template.
    /// Expected: the original template is KnownLegacy (removable), not Unknown.
    /// </summary>
    [Fact]
    public void V7_LoopbackInSiteArea_SourceTemplateIsKnownLegacyDuringCleanup()
    {
        OspfInterfaceTemplateRow siteLoopback = new()
        {
            Area = "site",
            Interfaces = "lo",
            Networks = "10.16.0.1/32",
            Passive = true,
        };
        OspfMigrationPlan plan = OspfMigrationPlanner.Build(V7([BackhaulTemplate, siteLoopback, SiteTemplate])).Plan;
        OspfSupersededTemplateIdentity source = Assert.Single(plan.SupersededTemplates, s => s.NetworkCidr == "10.16.0.1/32");
        OspfPlanBackhaulTemplate backhaul = Assert.Single(plan.ActiveBackhauls);
        OspfPlanLoopbackTemplate loop = Assert.Single(plan.PassiveLoopbacks);
        OspfPlanSiteNetworkTemplate site = Assert.Single(plan.PassiveSiteNetworks);

        List<OspfTemplateInventoryRow> rows =
        [
            new() { Id = "*1", Area = backhaul.AreaName, Interfaces = backhaul.Interface, Networks = backhaul.NetworkCidr, Type = "ptp", Cost = "10", AreaInstanceName = source.AreaInstanceName },
            new() { Id = "*2", Area = loop.AreaName, Interfaces = loop.Interface, Networks = loop.NetworkCidr, Passive = true, AreaInstanceName = source.AreaInstanceName },
            new() { Id = "*3", Area = site.AreaName, Interfaces = "all", Networks = site.NetworkCidr, Passive = true, AreaInstanceName = source.AreaInstanceName },
            new() { Id = "*L", Area = "site", Interfaces = "lo", Networks = "10.16.0.1/32", Passive = true, AreaInstanceName = source.AreaInstanceName },
        ];

        OspfTemplateClassificationReport report = OspfTemplateCleanupClassifier.ClassifyOrThrow(plan, rows);

        Assert.Equal("*L", Assert.Single(report.KnownLegacy).Row.Id);
        Assert.Empty(report.Unknown);
    }

    /// <summary>
    /// Scenario: a v6 router has its Router ID loopback /32 network statement in the site area.
    /// Expected: the plan succeeds with the /32 as a passive backbone loopback and no site matcher for it.
    /// </summary>
    [Fact]
    public void V6_LoopbackInSiteArea_MovesToBackbone()
    {
        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V6(
        [
            new OspfNetworkRow { Area = "backbone", Network = "10.0.0.0/30" },
            new OspfNetworkRow { Area = "site", Network = "10.16.0.1/32" },
            new OspfNetworkRow { Area = "site", Network = "10.10.0.0/16" },
        ]));

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanLoopbackTemplate loop = Assert.Single(result.Plan.PassiveLoopbacks);
        Assert.Equal("backbone", loop.AreaName);
        Assert.Equal("lo", loop.Interface);
        Assert.DoesNotContain(result.Plan.PassiveSiteNetworks, s => s.NetworkCidr.Contains("10.16.0.1/32", StringComparison.Ordinal));
        Assert.Contains(result.Plan.NormalisationNotes, n => n.StartsWith(OspfMigrationPlanner.LoopbackMovedNotePrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: the loopback /32 is in both the backbone and the site area.
    /// Expected: one backbone loopback is planned (no duplicate).
    /// </summary>
    [Fact]
    public void V6_LoopbackInBothAreas_PlansOneBackboneLoopback()
    {
        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V6(
        [
            new OspfNetworkRow { Area = "backbone", Network = "10.16.0.1/32" },
            new OspfNetworkRow { Area = "backbone", Network = "10.0.0.0/30" },
            new OspfNetworkRow { Area = "site", Network = "10.16.0.1/32" },
            new OspfNetworkRow { Area = "site", Network = "10.10.0.0/16" },
        ]));

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Single(result.Plan.PassiveLoopbacks);
    }

    /// <summary>
    /// Scenario: the site /16 contains a second backbone backhaul /30 (10.10.1.128/30), and the management bridge /24
    /// overlaps it.
    /// Expected: the plan succeeds; the site matcher becomes the /16 minus the backhaul, never matching the backhaul,
    /// and still covers the /16 together with the backhaul.
    /// </summary>
    [Fact]
    public void V7_SiteMatcherContainingBackhaul_IsCarved()
    {
        OspfInterfaceTemplateRow second = new()
        {
            Area = "backbone",
            Interfaces = "ether2",
            Networks = "10.10.1.128/30",
            Type = "ptp",
            Cost = "10",
            Passive = false,
        };

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V7(
            [BackhaulTemplate, second, BackboneLoopbackTemplate, SiteTemplate],
            extraAddresses: [Addr("10.10.1.129/30", "10.10.1.128", "ether2")],
            neighbours: [BackhaulNeighbour, new OspfNeighbourRow { Address = "10.10.1.130", State = "Full" }]));

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal(2, result.Plan.ActiveBackhauls.Count);
        Assert.True(OspfNetworkList.TryParseAll(
            Assert.Single(result.Plan.PassiveSiteNetworks).NetworkCidr,
            out List<OspfIpPrefix> nets,
            out _));
        Assert.True(OspfIpPrefix.TryParse("10.10.1.128/30", out OspfIpPrefix bh));
        Assert.True(OspfIpPrefix.TryParse("10.10.0.0/16", out OspfIpPrefix site));
        Assert.DoesNotContain(nets, n => n.Contains(bh));
        Assert.True(OspfSiteMatcherCarve.CoversCarved(site, nets, [bh]));
        Assert.Contains(result.Plan.NormalisationNotes, n => n.StartsWith(OspfMigrationPlanner.SiteMatcherCarvedNotePrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: CeresShell-style site /24 10.12.34.0/24 containing backhauls 10.12.34.80/30 and 10.12.34.84/30.
    /// Expected: the remainder is the minimal prefix set covering everything else in the /24.
    /// </summary>
    [Fact]
    public void Subtract_RemovesBackhaulsFromSite24()
    {
        Assert.True(OspfIpPrefix.TryParse("10.12.34.0/24", out OspfIpPrefix site));
        Assert.True(OspfIpPrefix.TryParse("10.12.34.80/30", out OspfIpPrefix a));
        Assert.True(OspfIpPrefix.TryParse("10.12.34.84/30", out OspfIpPrefix b));

        List<OspfIpPrefix> remainder = OspfSiteMatcherCarve.Subtract(site, [a, b]);

        Assert.Equal(
            ["10.12.34.0/26", "10.12.34.64/28", "10.12.34.88/29", "10.12.34.96/27", "10.12.34.128/25"],
            remainder.Select(static r => r.ToCidrString()));
        Assert.True(OspfSiteMatcherCarve.CoversCarved(site, remainder, [a, b]));
        Assert.False(OspfSiteMatcherCarve.CoversCarved(site, remainder.Skip(1), [a, b]));
    }

    /// <summary>
    /// Scenario: the site area-id (10.16.254.1) differs from the Loopback Router ID and every neighbour is on a backhaul.
    /// Expected: the plan succeeds and renumbers the site area to 10.16.0.1, recording the source area-id.
    /// </summary>
    [Fact]
    public void SiteAreaIdMismatch_AllNeighboursOnBackhauls_IsRenumbered()
    {
        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V7(
            [BackhaulTemplate, BackboneLoopbackTemplate, SiteTemplate],
            siteAreaId: "10.16.254.1",
            neighbours: [BackhaulNeighbour]));

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        OspfPlanArea site = Assert.Single(result.Plan.Areas, static a => !a.IsBackbone);
        Assert.Equal("10.16.0.1", site.AreaId);
        Assert.Equal("10.16.254.1", site.SourceAreaId);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.StartsWith(OspfMigrationPlanner.SiteAreaRenumberedNotePrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: the site area-id differs from the Loopback Router ID and a neighbour is inside the site area.
    /// Expected: the plan fails closed, because renumbering would drop that adjacency.
    /// </summary>
    [Fact]
    public void SiteAreaIdMismatch_NeighbourInSiteArea_StillFails()
    {
        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V7(
            [BackhaulTemplate, BackboneLoopbackTemplate, SiteTemplate],
            siteAreaId: "10.16.254.1",
            neighbours: [BackhaulNeighbour, new OspfNeighbourRow { Address = "10.10.1.2", State = "Full" }]));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Plan.ValidationErrors, e => e.Contains("cannot be renumbered safely", StringComparison.Ordinal)
            && e.Contains("10.10.1.2", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: an active v7 backbone broadcast template whose Full neighbour is reported without an interface.
    /// Expected: the backhaul is planned with type broadcast (not ptp) and a flagged note.
    /// </summary>
    [Fact]
    public void V7_BroadcastBackhaulWithAddressOnlyNeighbour_KeepsBroadcast()
    {
        OspfInterfaceTemplateRow broadcast = new()
        {
            Area = "backbone",
            Interfaces = "ether1",
            Networks = "10.0.0.0/30",
            Type = "broadcast",
            Cost = "10",
            Passive = false,
        };

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V7(
            [broadcast, BackboneLoopbackTemplate, SiteTemplate],
            neighbours: [BackhaulNeighbour]));

        Assert.True(result.Succeeded, string.Join("; ", result.Plan.ValidationErrors));
        Assert.Equal("broadcast", Assert.Single(result.Plan.ActiveBackhauls).Type);
        Assert.Contains(result.Plan.NormalisationNotes, n => n.StartsWith(OspfMigrationPlanner.NonPtpBackhaulNotePrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: an active v7 backbone template with a Full neighbour but no explicit network type.
    /// Expected: the plan fails closed because the type to keep is unknown.
    /// </summary>
    [Fact]
    public void V7_UntypedBackhaulWithNeighbour_Fails()
    {
        OspfInterfaceTemplateRow untyped = new()
        {
            Area = "backbone",
            Interfaces = "ether1",
            Networks = "10.0.0.0/30",
            Cost = "10",
            Passive = false,
        };

        OspfPlanValidationResult result = OspfMigrationPlanner.Build(V7(
            [untyped, BackboneLoopbackTemplate, SiteTemplate],
            neighbours: [BackhaulNeighbour]));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Plan.ValidationErrors, e => e.Contains("not explicit ptp, broadcast or ptmp", StringComparison.Ordinal));
    }

    /// <summary>
    /// Scenario: RouterOS 6 and RouterOS 7 spellings of the backhaul network types.
    /// Expected: spellings normalise to ptp/broadcast/ptmp and only equal types match.
    /// </summary>
    [Theory]
    [InlineData("point-to-point", "ptp", true)]
    [InlineData("ptp", "ptp", true)]
    [InlineData("broadcast", "broadcast", true)]
    [InlineData("point-to-multipoint", "ptmp", true)]
    [InlineData("broadcast", "ptp", false)]
    [InlineData(null, "ptp", false)]
    [InlineData("nbma", "nbma", false)]
    public void BackhaulType_Matches(string? live, string planned, bool expected) =>
        Assert.Equal(expected, OspfBackhaulType.Matches(live, planned));

    private static OspfCaptureSnapshot V7(
        IReadOnlyList<OspfInterfaceTemplateRow> templates,
        string siteAreaId = "10.16.0.1",
        IReadOnlyList<OspfIpAddressRow>? extraAddresses = null,
        IReadOnlyList<OspfNeighbourRow>? neighbours = null) =>
        new()
        {
            ImportId = Guid.NewGuid(),
            JobId = "job",
            RouterIp = IPAddress.Parse("10.0.0.1"),
            Identity = "BR01",
            RouterOsVersion = "7.20.7",
            Architecture = "arm64",
            SourceKind = OspfCaptureSourceKind.RouterOsV7,
            Instances = [new OspfInstanceRow { Name = "default-v2", RouterId = "10.16.0.1", Version = "2" }],
            Areas =
            [
                new OspfAreaRow { Name = "backbone", AreaId = "0.0.0.0", Type = "default" },
                new OspfAreaRow { Name = "site", AreaId = siteAreaId, Type = "stub" },
            ],
            AreaRanges = [new OspfAreaRangeRow { Area = "site", Range = "10.10.0.0/16" }],
            InterfaceTemplates = templates,
            IpAddresses =
            [
                Addr("10.16.0.1/32", "10.16.0.1", "lo"),
                Addr("10.0.0.1/30", "10.0.0.0", "ether1"),
                Addr("10.10.1.1/24", "10.10.1.0", "bridge-local"),
                .. extraAddresses ?? [],
            ],
            Neighbours = neighbours ?? [],
            RoutingFilters = [],
            OspfV3Objects = [],
        };

    private static OspfCaptureSnapshot V6(IReadOnlyList<OspfNetworkRow> networks) =>
        new()
        {
            ImportId = Guid.NewGuid(),
            JobId = "import:1",
            RouterIp = IPAddress.Parse("10.0.0.1"),
            Identity = "BR01.POP001.001.access",
            RouterOsVersion = "6.47.9",
            Architecture = "mipsbe",
            SourceKind = OspfCaptureSourceKind.RouterOsV6,
            Instances = [new OspfInstanceRow { Name = "default", RouterId = "10.16.0.1", IsDefault = true }],
            Areas =
            [
                new OspfAreaRow { Name = "backbone", AreaId = "0.0.0.0", Type = "default" },
                new OspfAreaRow { Name = "site", AreaId = "10.16.0.1", Type = "stub" },
            ],
            AreaRanges = [new OspfAreaRangeRow { Area = "site", Range = "10.10.0.0/16" }],
            Networks = networks,
            Interfaces = [new OspfInterfaceRow { Interface = "ether1", NetworkType = "ptp", Cost = "10", Passive = false }],
            IpAddresses =
            [
                Addr("10.16.0.1/32", "10.16.0.1", "lo"),
                Addr("10.0.0.1/30", "10.0.0.0", "ether1"),
                Addr("10.10.1.1/24", "10.10.1.0", "bridge-local"),
            ],
            Neighbours = [],
            RoutingFilters = [],
            OspfV3Objects = [],
        };

    private static OspfIpAddressRow Addr(string address, string network, string iface) => new()
    {
        Address = address,
        Network = network,
        Interface = iface,
    };
}
