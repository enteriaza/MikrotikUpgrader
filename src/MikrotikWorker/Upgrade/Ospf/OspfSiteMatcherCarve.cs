// -----------------------------------------------------------------------------
// File: OspfSiteMatcherCarve.cs
//
// Description:
// Removes active backbone backhaul subnets from site matcher networks that
// contain them (for example a site /24 numbered around its own backhaul /30s).
//
// -----------------------------------------------------------------------------

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Carves backbone backhaul subnets out of site matcher networks by CIDR subtraction, so the passive site template
/// never matches a backhaul address while every other address in the original network stays covered.
/// </summary>
internal static class OspfSiteMatcherCarve
{
    /// <summary>
    /// Broadest site network that is carved; broader matchers (for example <c>0.0.0.0/0</c>) stay fail-closed.
    /// </summary>
    public const int MinimumCarvablePrefixLength = 16;

    /// <summary>
    /// Returns the minimal set of prefixes covering <paramref name="network"/> minus every prefix in
    /// <paramref name="holes"/>, in address order.
    /// </summary>
    public static List<OspfIpPrefix> Subtract(OspfIpPrefix network, IReadOnlyCollection<OspfIpPrefix> holes)
    {
        List<OspfIpPrefix> result = [];
        SubtractInto(network, holes, result);
        return result;
    }

    /// <summary>
    /// True when <paramref name="network"/> is fully covered by <paramref name="siteNetworks"/> together with the
    /// planned backhaul subnets carved out of it, and at least one backhaul lies inside it.
    /// </summary>
    public static bool CoversCarved(
        OspfIpPrefix network,
        IEnumerable<OspfIpPrefix> siteNetworks,
        IEnumerable<OspfIpPrefix> backhaulNetworks)
    {
        List<OspfIpPrefix> inside = backhaulNetworks.Where(b => network.Contains(b) && !b.Equals(network)).ToList();
        if (inside.Count == 0)
        {
            return false;
        }

        List<OspfIpPrefix> covering = [.. inside, .. siteNetworks];
        return Subtract(network, covering).Count == 0;
    }

    /// <summary>
    /// Carves planned backhaul subnets out of every site matcher network (<see cref="MinimumCarvablePrefixLength"/> or
    /// longer, containing no planned loopback) that strictly contains one. Source site templates that matched the
    /// pre-carve target are recorded as superseded so cleanup treats them as known legacy.
    /// </summary>
    /// <param name="sites">Consolidated site matchers.</param>
    /// <param name="sourceSites">Site matchers before consolidation (carry captured source semantics).</param>
    /// <param name="backhauls">Planned active backbone backhauls.</param>
    /// <param name="loopbacks">Planned backbone loopbacks.</param>
    /// <param name="superseded">Receives superseded source identities.</param>
    /// <param name="notes">Receives one note per carved network.</param>
    /// <returns>The site matchers with carved networks.</returns>
    public static List<OspfPlanSiteNetworkTemplate> Carve(
        IReadOnlyList<OspfPlanSiteNetworkTemplate> sites,
        IReadOnlyList<OspfPlanSiteNetworkTemplate> sourceSites,
        IReadOnlyList<OspfPlanBackhaulTemplate> backhauls,
        IReadOnlyList<OspfPlanLoopbackTemplate> loopbacks,
        List<OspfSupersededTemplateIdentity> superseded,
        List<string> notes)
    {
        List<OspfIpPrefix> backhaulNets = [];
        foreach (OspfPlanBackhaulTemplate bh in backhauls)
        {
            if (OspfIpPrefix.TryParse(bh.NetworkCidr, out OspfIpPrefix p))
            {
                backhaulNets.Add(p);
            }
        }

        List<OspfIpPrefix> loopbackNets = [];
        foreach (OspfPlanLoopbackTemplate loop in loopbacks)
        {
            if (OspfIpPrefix.TryParse(loop.NetworkCidr, out OspfIpPrefix p))
            {
                loopbackNets.Add(p);
            }
        }

        List<OspfPlanSiteNetworkTemplate> result = [];
        foreach (OspfPlanSiteNetworkTemplate site in sites)
        {
            List<string> networks = [];
            bool changed = false;
            foreach (string part in OspfNetworkList.Split(site.NetworkCidr))
            {
                List<OspfIpPrefix> inside = OspfIpPrefix.TryParse(part, out OspfIpPrefix net)
                    && net.PrefixLength >= MinimumCarvablePrefixLength
                    && !loopbackNets.Any(net.Contains)
                        ? backhaulNets.Where(b => net.Contains(b) && !b.Equals(net)).ToList()
                        : [];
                if (inside.Count == 0)
                {
                    networks.Add(part);
                    continue;
                }

                List<OspfIpPrefix> remainder = Subtract(net, inside);
                networks.AddRange(remainder.Select(static r => r.ToCidrString()));
                changed = true;
                notes.Add(
                    $"{OspfMigrationPlanner.SiteMatcherCarvedNotePrefix}site matcher '{net.ToCidrString()}' in area "
                    + $"'{site.AreaName}' contains backhaul(s) {string.Join(", ", inside.Select(static i => i.ToCidrString()))}; "
                    + $"planned as {string.Join(", ", remainder.Select(static r => r.ToCidrString()))} so the passive site "
                    + "template never matches a backhaul.");
            }

            if (!changed)
            {
                result.Add(site);
                continue;
            }

            foreach (OspfPlanSiteNetworkTemplate source in sourceSites)
            {
                if (OspfSiteMatcherConsolidation.MatchesPlannedSite(
                        source.AreaName,
                        source.Interfaces,
                        source.NetworkCidr,
                        passive: true,
                        disabled: false,
                        site))
                {
                    superseded.Add(OspfTemplateSemanticIdentity.FromCaptured(
                        source.AreaName,
                        source.Interfaces,
                        source.NetworkCidr,
                        passive: true,
                        source.CapturedSemantics));
                }
            }

            result.Add(new OspfPlanSiteNetworkTemplate
            {
                AreaName = site.AreaName,
                Interfaces = site.Interfaces,
                NetworkCidr = OspfNetworkList.JoinCanonical(networks),
                Comment = site.Comment,
                Passive = site.Passive,
                CapturedSemantics = site.CapturedSemantics,
            });
        }

        return result;
    }

    private static void SubtractInto(OspfIpPrefix network, IReadOnlyCollection<OspfIpPrefix> holes, List<OspfIpPrefix> result)
    {
        if (holes.Any(h => h.Contains(network)))
        {
            return;
        }

        if (!holes.Any(h => network.Contains(h)))
        {
            result.Add(network);
            return;
        }

        int childLength = network.PrefixLength + 1;
        uint upperHalf = network.NetworkAddress | (1u << (32 - childLength));
        SubtractInto(new OspfIpPrefix(network.NetworkAddress, childLength), holes, result);
        SubtractInto(new OspfIpPrefix(upperHalf, childLength), holes, result);
    }
}
