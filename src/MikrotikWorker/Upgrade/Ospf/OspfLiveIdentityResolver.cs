// -----------------------------------------------------------------------------
// File: OspfLiveIdentityResolver.cs
//
// Description:
// Resolves deterministic ROS7 target identities onto the live RouterOS 7
// inventory.
//
// -----------------------------------------------------------------------------

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Resolves deterministic ROS7 target identities onto the live RouterOS 7 inventory.
/// </summary>
/// <remarks>
/// Target fleet identities are:
/// instance <c>default-v2</c>, backbone <c>backbone-v2</c>/<c>0.0.0.0</c>,
/// site <c>{Identity}-v2</c>/<c>{Loopback}</c>, Router ID = Loopback <c>/32</c> in <c>10.0.0.0/8</c>.
/// Legacy live instance/area names and non-matching live router-ids are discovery inputs;
/// migration renames/normalises them. Live <c>.id</c> values are ephemeral for the current
/// inventory snapshot only.
/// </remarks>
internal static class OspfLiveIdentityResolver
{
    /// <summary>
    /// Resolves the plan's deterministic ROS7 instance, backbone area and site area onto the live inventory.
    /// </summary>
    /// <remarks>
    /// Fails closed on a missing plan identity, a plan Router ID that does not match the Loopback /32,
    /// missing/ambiguous OSPFv2 instance selection, areas with empty or foreign instance ownership,
    /// or area-id conflicts. A legacy live router-id that differs from the Loopback is accepted for
    /// binding and normalised later by <c>SetInstanceRouterIdAsync</c>.
    /// </remarks>
    /// <param name="plan">Migration plan whose logical names and Router ID are being resolved.</param>
    /// <param name="inventory">Live RouterOS 7 OSPF inventory snapshot.</param>
    /// <param name="ipAddresses">Live IP address inventory used to derive the Loopback Router ID.</param>
    /// <returns>A successful result with the live binding, or a failed result listing every error found.</returns>
    public static OspfLiveIdentityResolutionResult Resolve(
        OspfMigrationPlan plan,
        OspfV7Inventory inventory,
        IReadOnlyList<OspfIpAddressRow> ipAddresses)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(ipAddresses);

        List<string> errors = [];

        if (string.IsNullOrWhiteSpace(plan.Identity))
        {
            return Failed("Plan router identity is missing; cannot derive deterministic site area name.");
        }

        IReadOnlyList<OspfIpAddressRow> eligibleAddresses = OspfInventoryEligibility.Eligible(ipAddresses);
        IReadOnlyList<OspfInstanceRow> eligibleInstances =
            OspfInventoryEligibility.Eligible(inventory.Instances);
        IReadOnlyList<OspfAreaRow> eligibleAreas = OspfInventoryEligibility.Eligible(inventory.Areas);

        // Use the immutable plan Router ID to disambiguate multiple in-scope Loopback addresses.
        OspfLoopbackRouterIdResult loopback = OspfLoopbackRouterId.Derive(eligibleAddresses, plan.RouterId);
        if (!loopback.Succeeded || string.IsNullOrWhiteSpace(loopback.RouterId))
        {
            return Failed(loopback.Errors.Count > 0
                ? loopback.Errors
                : ["Loopback Router ID derivation failed."]);
        }

        string derivedRid = loopback.RouterId!;
        if (!OspfLoopbackRouterId.EqualsRouterId(plan.RouterId, derivedRid))
        {
            return Failed(
                $"Plan router-id '{plan.RouterId}' does not match Loopback /32-derived Router ID '{derivedRid}'.");
        }

        if (!string.IsNullOrWhiteSpace(plan.LoopbackCidr)
            && !string.Equals(plan.LoopbackCidr, loopback.LoopbackCidr, StringComparison.OrdinalIgnoreCase))
        {
            return Failed(
                $"Plan Loopback CIDR '{plan.LoopbackCidr}' does not match live Loopback '{loopback.LoopbackCidr}'.");
        }

        string expectedInstance = string.IsNullOrWhiteSpace(plan.TargetInstanceName)
            ? OspfFleetNaming.Ros7InstanceName
            : plan.TargetInstanceName;
        string expectedBackbone = string.IsNullOrWhiteSpace(plan.TargetBackboneAreaName)
            ? OspfFleetNaming.Ros7BackboneAreaName
            : plan.TargetBackboneAreaName;
        string expectedSite = string.IsNullOrWhiteSpace(plan.TargetSiteAreaName)
            ? OspfFleetNaming.Ros7SiteAreaName(plan.Identity)
            : plan.TargetSiteAreaName;

        List<OspfInstanceRow> v2Instances = eligibleInstances
            .Where(static i => !string.Equals(i.Version, "3", StringComparison.OrdinalIgnoreCase))
            .ToList();

        OspfInstanceRow? instance = SelectLiveOspfV2Instance(
            v2Instances,
            eligibleAreas,
            expectedInstance,
            derivedRid,
            errors);
        if (instance is null)
        {
            return Failed(errors.Count > 0 ? errors : ["OSPFv2 instance resolution failed."]);
        }

        // Another OSPFv2 instance already using the target literal RID is a collision.
        List<OspfInstanceRow> ridCollisions = v2Instances
            .Where(i =>
                !ReferenceEquals(i, instance)
                && OspfLoopbackRouterId.EqualsRouterId(i.RouterId, derivedRid))
            .ToList();
        if (ridCollisions.Count > 0)
        {
            return Failed(
                $"Target Loopback Router ID '{derivedRid}' is already configured on another OSPFv2 instance "
                + $"'{ridCollisions[0].Name}'; refusing identity collision.");
        }

        string liveInstanceName = instance.Name!;
        OspfAreaRow? backbone = ResolveExpectedArea(
            eligibleAreas,
            liveInstanceName,
            expectedBackbone,
            OspfFleetNaming.BackboneAreaId,
            "backbone",
            errors);
        string? siteSourceAreaId = plan.Areas
            .FirstOrDefault(static a => !a.IsBackbone && !string.IsNullOrWhiteSpace(a.SourceAreaId))
            ?.SourceAreaId;
        OspfAreaRow? site = ResolveExpectedArea(
            eligibleAreas,
            liveInstanceName,
            expectedSite,
            derivedRid,
            "site",
            errors,
            siteSourceAreaId);

        if (errors.Count > 0 || backbone is null || site is null)
        {
            return Failed(errors.Count > 0 ? errors : ["Deterministic area resolution failed."]);
        }

        if (string.Equals(backbone.Name, site.Name, StringComparison.OrdinalIgnoreCase))
        {
            return Failed(
                $"Backbone and site resolve to the same live area '{backbone.Name}'; refusing.");
        }

        Dictionary<string, OspfLiveAreaBinding> areaBindings = new(StringComparer.Ordinal);
        foreach (OspfPlanArea planned in plan.Areas)
        {
            if (planned.IsBackbone
                || string.Equals(planned.AreaId, OspfFleetNaming.BackboneAreaId, StringComparison.Ordinal))
            {
                areaBindings[planned.Name] = new OspfLiveAreaBinding
                {
                    LogicalName = planned.Name,
                    LiveName = backbone.Name!,
                    AreaId = OspfFleetNaming.BackboneAreaId,
                    LiveObjectId = backbone.Id,
                };
            }
            else
            {
                areaBindings[planned.Name] = new OspfLiveAreaBinding
                {
                    LogicalName = planned.Name,
                    LiveName = site.Name!,
                    AreaId = derivedRid,
                    LiveObjectId = site.Id,
                };
            }
        }

        foreach (string referenced in CollectReferencedAreaNames(plan))
        {
            if (!areaBindings.ContainsKey(referenced))
            {
                errors.Add(
                    $"Plan references area '{referenced}' on templates/ranges but that area is not present in plan.Areas.");
            }
        }

        if (errors.Count > 0)
        {
            return Failed(errors);
        }

        return new OspfLiveIdentityResolutionResult
        {
            Succeeded = true,
            Binding = new OspfLiveIdentityBinding
            {
                LogicalInstanceName = plan.InstanceName,
                LiveInstanceName = liveInstanceName,
                LiveInstanceId = instance.Id,
                LiveRouterId = instance.RouterId,
                DerivedLoopbackRouterId = derivedRid,
                LoopbackInterfaceName = loopback.LoopbackInterfaceName,
                Areas = areaBindings,
            },
        };
    }

    /// <summary>
    /// Selects the live OSPFv2 instance to migrate: prefer fleet name <paramref name="expectedInstance"/>,
    /// else the sole v2 instance, else the unique instance owning backbone area-id 0.0.0.0.
    /// </summary>
    private static OspfInstanceRow? SelectLiveOspfV2Instance(
        IReadOnlyList<OspfInstanceRow> v2Instances,
        IReadOnlyList<OspfAreaRow> areas,
        string expectedInstance,
        string derivedRid,
        List<string> errors)
    {
        if (v2Instances.Count == 0)
        {
            errors.Add("No live OSPFv2 instance is present.");
            return null;
        }

        List<OspfInstanceRow> named = v2Instances
            .Where(i => string.Equals(i.Name, expectedInstance, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (named.Count > 1)
        {
            errors.Add($"Multiple live OSPFv2 instances named '{expectedInstance}'; refusing.");
            return null;
        }

        if (named.Count == 1)
        {
            return named[0];
        }

        // Fleet name missing — discover without selecting arbitrarily.
        if (v2Instances.Count == 1)
        {
            return v2Instances[0];
        }

        List<OspfAreaRow> backboneAreas = areas
            .Where(a =>
                string.Equals(
                    string.IsNullOrWhiteSpace(a.AreaId) ? OspfFleetNaming.BackboneAreaId : a.AreaId.Trim(),
                    OspfFleetNaming.BackboneAreaId,
                    StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(a.Instance))
            .ToList();
        List<string> owners = backboneAreas
            .Select(static a => a.Instance!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (owners.Count == 1)
        {
            OspfInstanceRow? owner = v2Instances.FirstOrDefault(i =>
                string.Equals(i.Name, owners[0], StringComparison.OrdinalIgnoreCase));
            if (owner is not null)
            {
                return owner;
            }
        }

        // Prefer unique instance whose literal RID already equals the loopback (post-normalisation case).
        List<OspfInstanceRow> byRid = v2Instances
            .Where(i => OspfLoopbackRouterId.EqualsRouterId(i.RouterId, derivedRid))
            .ToList();
        if (byRid.Count == 1)
        {
            return byRid[0];
        }

        errors.Add(
            $"Expected ROS7 OSPFv2 instance '{expectedInstance}' is missing and "
            + $"{v2Instances.Count} OSPFv2 instance(s) remain without unique backbone/RID ownership; refusing.");
        return null;
    }

    /// <summary>
    /// Produces a copy of the plan whose area names and instance name refer to the live objects in the binding.
    /// </summary>
    /// <remarks>
    /// All other plan content is copied unchanged. Superseded identities and captured site semantics are re-aligned to the
    /// live instance, and a normalisation note describing the remapping is appended.
    /// </remarks>
    /// <param name="plan">Plan expressed in logical names.</param>
    /// <param name="binding">Binding returned by <see cref="Resolve"/>.</param>
    /// <returns>The remapped plan.</returns>
    /// <exception cref="InvalidOperationException">The plan references an area that the binding does not map.</exception>
    public static OspfMigrationPlan RemapPlan(OspfMigrationPlan plan, OspfLiveIdentityBinding binding)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(binding);

        string MapArea(string logical) =>
            binding.Areas.TryGetValue(logical, out OspfLiveAreaBinding? mapped)
                ? mapped.LiveName
                : throw new InvalidOperationException(
                    $"OSPF live identity binding is missing area mapping for '{logical}'.");

        return new OspfMigrationPlan
        {
            ImportId = plan.ImportId,
            JobId = plan.JobId,
            RouterIp = plan.RouterIp,
            Identity = plan.Identity,
            SourceRouterOsVersion = plan.SourceRouterOsVersion,
            Architecture = plan.Architecture,
            SourceKind = plan.SourceKind,
            ContentHash = plan.ContentHash,
            InstanceName = binding.LiveInstanceName,
            RouterId = plan.RouterId,
            TargetInstanceName = plan.TargetInstanceName,
            TargetBackboneAreaName = plan.TargetBackboneAreaName,
            TargetSiteAreaName = plan.TargetSiteAreaName,
            LoopbackInterfaceName = binding.LoopbackInterfaceName ?? plan.LoopbackInterfaceName,
            LoopbackCidr = plan.LoopbackCidr,
            ObservedInScopeLoopbackAddresses = plan.ObservedInScopeLoopbackAddresses,
            IgnoredOutsideRangeLoopbackAddresses = plan.IgnoredOutsideRangeLoopbackAddresses,
            DerivedManagementCidr = plan.DerivedManagementCidr,
            DerivedManagementCidrs = OspfMigrationPlanner.GetDerivedManagementCidrs(plan),
            Areas = plan.Areas
                .Select(a => new OspfPlanArea
                {
                    Name = MapArea(a.Name),
                    AreaId = a.AreaId,
                    SourceAreaId = a.SourceAreaId,
                    IsBackbone = a.IsBackbone,
                    TargetType = a.TargetType,
                    NoSummaries = a.NoSummaries,
                    DefaultCost = a.DefaultCost,
                    SourceDefaultCost = a.SourceDefaultCost,
                })
                .ToList(),
            AreaRanges = plan.AreaRanges
                .Select(r => new OspfPlanAreaRange
                {
                    AreaName = MapArea(r.AreaName),
                    RangeCidr = r.RangeCidr,
                    Comment = r.Comment,
                    Advertise = r.Advertise,
                })
                .ToList(),
            ActiveBackhauls = plan.ActiveBackhauls
                .Select(b => new OspfPlanBackhaulTemplate
                {
                    AreaName = MapArea(b.AreaName),
                    Interface = b.Interface,
                    NetworkCidr = b.NetworkCidr,
                    Cost = b.Cost,
                    Type = b.Type,
                    Passive = b.Passive,
                    SourceCost = b.SourceCost,
                })
                .ToList(),
            PassiveLoopbacks = plan.PassiveLoopbacks
                .Select(l => new OspfPlanLoopbackTemplate
                {
                    AreaName = MapArea(l.AreaName),
                    NetworkCidr = l.NetworkCidr,
                    Interface = l.Interface,
                    Passive = l.Passive,
                })
                .ToList(),
            PassiveSiteNetworks = plan.PassiveSiteNetworks
                .Select(s => new OspfPlanSiteNetworkTemplate
                {
                    AreaName = MapArea(s.AreaName),
                    Interfaces = s.Interfaces,
                    NetworkCidr = s.NetworkCidr,
                    Comment = s.Comment,
                    Passive = s.Passive,
                    CapturedSemantics = RemapCapturedSemantics(s.CapturedSemantics, binding.LiveInstanceName),
                })
                .ToList(),
            SupersededTemplates = plan.SupersededTemplates
                .Select(s => RemapSupersededIdentity(s, MapArea, binding.LiveInstanceName))
                .ToList(),
            RemoveAllRoutingFilters = plan.RemoveAllRoutingFilters,
            ClearAllRedistribution = plan.ClearAllRedistribution,
            RemoveAllOspfV3 = plan.RemoveAllOspfV3,
            OspfV3ToRemove = plan.OspfV3ToRemove,
            NormalisationNotes = plan.NormalisationNotes
                .Append(
                    $"Live ROS7 identity resolved: instance '{plan.InstanceName}' → '{binding.LiveInstanceName}' "
                    + $"(Loopback RID {binding.DerivedLoopbackRouterId}); "
                    + string.Join(
                        "; ",
                        binding.Areas.Values.Select(static a => $"area '{a.LogicalName}' → '{a.LiveName}'")))
                .ToList(),
            ValidationErrors = plan.ValidationErrors,
        };
    }

    /// <summary>
    /// Locates the single live area that matches the expected name and area-id under the live instance.
    /// </summary>
    /// <param name="liveAreas">All live area rows.</param>
    /// <param name="liveInstanceName">Live OSPFv2 instance that must own the area.</param>
    /// <param name="expectedName">Deterministic area name.</param>
    /// <param name="expectedAreaId">Deterministic area-id; an unset live backbone area-id is treated as <c>0.0.0.0</c>.</param>
    /// <param name="role">Role label (<c>backbone</c> or <c>site</c>) used in error messages.</param>
    /// <param name="errors">Receives a message for every violation found.</param>
    /// <param name="sourceAreaId">Area-id the live area has before the migration renumbers it to <paramref name="expectedAreaId"/>; null when not renumbered.</param>
    /// <returns>The matching area, or null when it is missing, ambiguous, owned by another instance, or has an incompatible area-id.</returns>
    private static OspfAreaRow? ResolveExpectedArea(
        IReadOnlyList<OspfAreaRow> liveAreas,
        string liveInstanceName,
        string expectedName,
        string expectedAreaId,
        string role,
        List<string> errors,
        string? sourceAreaId = null)
    {
        bool IdMatches(string? id) =>
            string.Equals(id, expectedAreaId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(sourceAreaId)
                && string.Equals(id, sourceAreaId, StringComparison.OrdinalIgnoreCase));

        List<OspfAreaRow> emptyInstance = liveAreas
            .Where(static a => string.IsNullOrWhiteSpace(a.Instance))
            .ToList();
        if (emptyInstance.Any(a =>
                string.Equals(a.Name, expectedName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(a.AreaId) && IdMatches(a.AreaId.Trim()))))
        {
            errors.Add(
                $"Live OSPF {role} area '{expectedName}' (area-id={expectedAreaId}) has empty instance ownership; "
                + "RouterOS 7 requires an explicit instance.");
            return null;
        }

        List<OspfAreaRow> underInstance = liveAreas
            .Where(a =>
                !string.IsNullOrWhiteSpace(a.Instance)
                && string.Equals(a.Instance, liveInstanceName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        List<OspfAreaRow> byName = underInstance
            .Where(a => string.Equals(a.Name, expectedName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byName.Count > 1)
        {
            errors.Add($"Multiple live {role} areas named '{expectedName}' under instance '{liveInstanceName}'.");
            return null;
        }

        if (byName.Count == 0)
        {
            List<OspfAreaRow> foreign = liveAreas
                .Where(a =>
                    string.Equals(a.Name, expectedName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(a.Instance)
                    && !string.Equals(a.Instance, liveInstanceName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (foreign.Count > 0)
            {
                errors.Add(
                    $"Expected {role} area '{expectedName}' belongs to instance '{foreign[0].Instance}', "
                    + $"not '{liveInstanceName}'.");
                return null;
            }

            // Fallback: unique area-id under the live instance (legacy names without -v2 suffix).
            List<OspfAreaRow> byAreaIdFallback = underInstance
                .Where(a => IdMatches(
                    string.IsNullOrWhiteSpace(a.AreaId) ? OspfFleetNaming.BackboneAreaId : a.AreaId.Trim()))
                .ToList();
            if (byAreaIdFallback.Count == 1)
            {
                return byAreaIdFallback[0];
            }

            if (byAreaIdFallback.Count > 1)
            {
                errors.Add(
                    $"Multiple live areas share area-id '{expectedAreaId}' under instance '{liveInstanceName}'.");
                return null;
            }

            errors.Add(
                $"Expected ROS7 {role} area '{expectedName}' (area-id={expectedAreaId}) is missing "
                + $"under instance '{liveInstanceName}'.");
            return null;
        }

        OspfAreaRow area = byName[0];
        string liveAreaId = string.IsNullOrWhiteSpace(area.AreaId)
            ? OspfFleetNaming.BackboneAreaId
            : area.AreaId.Trim();
        // ROS7 export may omit area-id for backbone (defaults to 0.0.0.0).
        if (string.IsNullOrWhiteSpace(area.AreaId)
            && string.Equals(expectedAreaId, OspfFleetNaming.BackboneAreaId, StringComparison.Ordinal))
        {
            liveAreaId = OspfFleetNaming.BackboneAreaId;
        }

        if (!IdMatches(liveAreaId))
        {
            errors.Add(
                $"Live {role} area '{area.Name}' area-id '{area.AreaId ?? "<unset>"}' is incompatible with "
                + $"expected '{expectedAreaId}'.");
            return null;
        }

        List<OspfAreaRow> byAreaId = underInstance
            .Where(a => IdMatches(
                string.IsNullOrWhiteSpace(a.AreaId) ? OspfFleetNaming.BackboneAreaId : a.AreaId.Trim()))
            .ToList();
        if (byAreaId.Count > 1)
        {
            errors.Add(
                $"Multiple live areas share area-id '{expectedAreaId}' under instance '{liveInstanceName}'.");
            return null;
        }

        return area;
    }

    /// <summary>Collects the distinct area names referenced by the plan's ranges and backhaul, loopback and site templates.</summary>
    private static IEnumerable<string> CollectReferencedAreaNames(OspfMigrationPlan plan)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (OspfPlanAreaRange range in plan.AreaRanges)
        {
            if (!string.IsNullOrWhiteSpace(range.AreaName))
            {
                names.Add(range.AreaName);
            }
        }

        foreach (OspfPlanBackhaulTemplate bh in plan.ActiveBackhauls)
        {
            if (!string.IsNullOrWhiteSpace(bh.AreaName))
            {
                names.Add(bh.AreaName);
            }
        }

        foreach (OspfPlanLoopbackTemplate loop in plan.PassiveLoopbacks)
        {
            if (!string.IsNullOrWhiteSpace(loop.AreaName))
            {
                names.Add(loop.AreaName);
            }
        }

        foreach (OspfPlanSiteNetworkTemplate site in plan.PassiveSiteNetworks)
        {
            if (!string.IsNullOrWhiteSpace(site.AreaName))
            {
                names.Add(site.AreaName);
            }
        }

        return names;
    }

    /// <summary>Copies a superseded identity, mapping its area name to the live area and pointing its area instance at the live instance when one is known.</summary>
    private static OspfSupersededTemplateIdentity RemapSupersededIdentity(
        OspfSupersededTemplateIdentity source,
        Func<string, string> mapArea,
        string liveInstanceName) =>
        new()
        {
            AreaName = mapArea(source.AreaName),
            Interfaces = source.Interfaces,
            NetworkCidr = source.NetworkCidr,
            Passive = source.Passive,
            Disabled = source.Disabled,
            Type = source.Type,
            Cost = source.Cost,
            Auth = source.Auth,
            AuthId = source.AuthId,
            AuthKeyFingerprint = source.AuthKeyFingerprint,
            AuthKeyPresent = source.AuthKeyPresent,
            AuthKeyAmbiguous = source.AuthKeyAmbiguous,
            Priority = source.Priority,
            UseBfd = source.UseBfd,
            HelloInterval = source.HelloInterval,
            DeadInterval = source.DeadInterval,
            RetransmitInterval = source.RetransmitInterval,
            TransmitDelay = source.TransmitDelay,
            InstanceId = source.InstanceId,
            // Align area→instance with the live ROS7 instance so provenance matches inventory rows.
            AreaInstanceName = string.IsNullOrWhiteSpace(liveInstanceName)
                ? source.AreaInstanceName
                : liveInstanceName,
            PrefixList = source.PrefixList,
            VlinkNeighborId = source.VlinkNeighborId,
            VlinkTransitArea = source.VlinkTransitArea,
            Comment = source.Comment,
        };

    /// <summary>Copies captured template semantics, pointing the area instance at the live instance when one is known; returns null when there is nothing to copy.</summary>
    private static OspfCapturedTemplateSemantics? RemapCapturedSemantics(
        OspfCapturedTemplateSemantics? source,
        string liveInstanceName)
    {
        if (source is null)
        {
            return null;
        }

        return new OspfCapturedTemplateSemantics
        {
            Disabled = source.Disabled,
            Type = source.Type,
            Cost = source.Cost,
            Auth = source.Auth,
            AuthId = source.AuthId,
            AuthKeyFingerprint = source.AuthKeyFingerprint,
            AuthKeyPresent = source.AuthKeyPresent,
            AuthKeyAmbiguous = source.AuthKeyAmbiguous,
            Priority = source.Priority,
            UseBfd = source.UseBfd,
            HelloInterval = source.HelloInterval,
            DeadInterval = source.DeadInterval,
            RetransmitInterval = source.RetransmitInterval,
            TransmitDelay = source.TransmitDelay,
            InstanceId = source.InstanceId,
            AreaInstanceName = string.IsNullOrWhiteSpace(liveInstanceName)
                ? source.AreaInstanceName
                : liveInstanceName,
            PrefixList = source.PrefixList,
            VlinkNeighborId = source.VlinkNeighborId,
            VlinkTransitArea = source.VlinkTransitArea,
            Comment = source.Comment,
        };
    }

    /// <summary>Creates a failed resolution result with a single error.</summary>
    private static OspfLiveIdentityResolutionResult Failed(string error) => Failed([error]);

    /// <summary>Creates a failed resolution result carrying a copy of the given errors.</summary>
    private static OspfLiveIdentityResolutionResult Failed(IReadOnlyList<string> errors) =>
        new()
        {
            Succeeded = false,
            Errors = errors.ToList(),
        };
}

/// <summary>
/// Outcome of resolving planned OSPF identities onto live inventory.
/// </summary>
internal sealed class OspfLiveIdentityResolutionResult
{
    /// <summary>True when identities were resolved; when false see <see cref="Errors"/>.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Live bindings for the instance and areas; present only on success.</summary>
    public OspfLiveIdentityBinding? Binding { get; init; }

    /// <summary>Reasons resolution failed; empty on success.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>Errors joined with <c>; </c> for logging, or null on success.</summary>
    public string? Detail => Succeeded ? null : string.Join("; ", Errors);
}

/// <summary>
/// Binding of a planned template identity to a live object.
/// </summary>
internal sealed class OspfLiveIdentityBinding
{
    /// <summary>Instance name as it appears in the plan.</summary>
    public required string LogicalInstanceName { get; init; }

    /// <summary>Name of the live OSPFv2 instance that was matched.</summary>
    public required string LiveInstanceName { get; init; }

    /// <summary>RouterOS <c>.id</c> of the live instance, valid for the inventory snapshot only.</summary>
    public string? LiveInstanceId { get; init; }

    /// <summary>Router ID configured on the live instance.</summary>
    public string? LiveRouterId { get; init; }

    /// <summary>Router ID derived from the Loopback /32 address and verified against the plan and live instance.</summary>
    public required string DerivedLoopbackRouterId { get; init; }

    /// <summary>Loopback interface that supplied the Router ID, when known.</summary>
    public string? LoopbackInterfaceName { get; init; }

    /// <summary>Live area bindings keyed by the plan's logical area name (ordinal).</summary>
    public required IReadOnlyDictionary<string, OspfLiveAreaBinding> Areas { get; init; }
}

/// <summary>
/// Binding of a planned area identity to a live area.
/// </summary>
internal sealed class OspfLiveAreaBinding
{
    /// <summary>Area name as it appears in the plan.</summary>
    public required string LogicalName { get; init; }

    /// <summary>Name of the live area it resolved to.</summary>
    public required string LiveName { get; init; }

    /// <summary>Area-id of the live area (<c>0.0.0.0</c> for the backbone, the derived Router ID for the site area).</summary>
    public required string AreaId { get; init; }

    /// <summary>RouterOS <c>.id</c> of the live area, valid for the inventory snapshot only.</summary>
    public string? LiveObjectId { get; init; }
}
