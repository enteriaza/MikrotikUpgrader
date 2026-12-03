// -----------------------------------------------------------------------------
// File: OspfMikrotikOperations.cs
//
// Description:
// Production tik4net adapter for OSPF capture, inventory reads, and
// reconciliation mutations used by the OSPF migration/reconcile path.
//
// -----------------------------------------------------------------------------

using System.Globalization;
using MikrotikWorker.Assessment;
using tik4net;
using TikSpecial = tik4net.TikSpecialProperties;

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Production tik4net OSPF capture/reconcile adapter.
/// </summary>
/// <param name="logger">Logger for capture, reconcile and cleanup diagnostics.</param>
internal sealed class OspfMikrotikOperations(ILogger<OspfMikrotikOperations> logger) : IOspfMikrotikOperations
{
    /// <inheritdoc />
    public async Task<OspfCaptureSnapshot> CaptureAsync(
        ITikConnection connection,
        OspfCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        List<OspfIpAddressRow> addresses = (await ReadIpAddressInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false)).ToList();

        // Version-specific filter inventory: never issue the v6 menu on RouterOS 7 (or vice versa).
        List<OspfRoutingFilterRow> filters = request.SourceKind == OspfCaptureSourceKind.RouterOsV7
            ? await ReadV7RoutingFilterInventoryAsync(connection, cancellationToken).ConfigureAwait(false)
            : await ReadV6RoutingFilterInventoryAsync(connection, cancellationToken).ConfigureAwait(false);

        if (request.SourceKind == OspfCaptureSourceKind.RouterOsV6)
        {
            return await CaptureV6Async(connection, request, addresses, filters, cancellationToken)
                .ConfigureAwait(false);
        }

        return await CaptureV7Async(connection, request, addresses, filters, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a RouterOS 6 capture snapshot from the legacy OSPF menus (instances, areas, ranges, networks, interfaces) plus any OSPFv3 objects.
    /// </summary>
    /// <param name="connection">Open RouterOS connection.</param>
    /// <param name="request">Capture request supplying identity and version metadata for the snapshot.</param>
    /// <param name="addresses">Already-read IP address inventory.</param>
    /// <param name="filters">Already-read routing-filter inventory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The captured RouterOS 6 snapshot.</returns>
    private async Task<OspfCaptureSnapshot> CaptureV6Async(
        ITikConnection connection,
        OspfCaptureRequest request,
        List<OspfIpAddressRow> addresses,
        List<OspfRoutingFilterRow> filters,
        CancellationToken cancellationToken)
    {
        List<OspfInstanceRow> instances = await PrintMappedAsync(
                connection,
                "/routing/ospf/instance/print",
                MapInstance,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfAreaRow> areas = await PrintMappedAsync(
                connection,
                "/routing/ospf/area/print",
                MapAreaV6,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfAreaRangeRow> ranges = await PrintMappedAsync(
                connection,
                "/routing/ospf/area/range/print",
                MapRange,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfNetworkRow> networks = await PrintMappedAsync(
                connection,
                "/routing/ospf/network/print",
                MapNetwork,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfInterfaceRow> interfaces = await PrintMappedAsync(
                connection,
                "/routing/ospf/interface/print",
                MapInterfaceV6,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfV3ObjectRef> v3 = await CaptureV6OspfV3Async(connection, cancellationToken)
            .ConfigureAwait(false);

        List<OspfNeighbourRow> neighbours = await CaptureNeighbourInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        return new OspfCaptureSnapshot
        {
            ImportId = request.ImportId,
            JobId = request.JobId,
            RouterIp = request.RouterIp,
            Identity = request.Identity,
            RouterOsVersion = request.RouterOsVersion,
            Architecture = request.Architecture,
            SourceKind = OspfCaptureSourceKind.RouterOsV6,
            Instances = instances,
            Areas = areas,
            AreaRanges = ranges,
            Networks = networks,
            Interfaces = interfaces,
            IpAddresses = addresses,
            Neighbours = neighbours,
            RoutingFilters = filters,
            OspfV3Objects = v3,
        };
    }

    /// <summary>
    /// Builds a RouterOS 7 capture snapshot from the v7 inventory, excluding OSPFv3 instances from the instance list.
    /// </summary>
    /// <param name="connection">Open RouterOS connection.</param>
    /// <param name="request">Capture request supplying identity and version metadata for the snapshot.</param>
    /// <param name="addresses">Already-read IP address inventory.</param>
    /// <param name="filters">Already-read routing-filter inventory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The captured RouterOS 7 snapshot.</returns>
    private async Task<OspfCaptureSnapshot> CaptureV7Async(
        ITikConnection connection,
        OspfCaptureRequest request,
        List<OspfIpAddressRow> addresses,
        List<OspfRoutingFilterRow> filters,
        CancellationToken cancellationToken)
    {
        OspfV7Inventory inventory = await ReadV7InventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        List<OspfNeighbourRow> neighbours = await CaptureNeighbourInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        List<OspfRoutingIdRow> routingIds = await CaptureRoutingIdInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        return new OspfCaptureSnapshot
        {
            ImportId = request.ImportId,
            JobId = request.JobId,
            RouterIp = request.RouterIp,
            Identity = request.Identity,
            RouterOsVersion = request.RouterOsVersion,
            Architecture = request.Architecture,
            SourceKind = OspfCaptureSourceKind.RouterOsV7,
            Instances = inventory.Instances.Where(static i =>
                !string.Equals(i.Version, "3", StringComparison.OrdinalIgnoreCase)).ToList(),
            Areas = inventory.Areas,
            AreaRanges = inventory.AreaRanges,
            InterfaceTemplates = inventory.Templates,
            IpAddresses = addresses,
            RoutingIds = routingIds,
            Neighbours = neighbours,
            RoutingFilters = filters,
            OspfV3Objects = inventory.OspfV3Objects,
        };
    }

    /// <summary>Lists the OSPFv3 objects (instance, area, range, interface, network) on a RouterOS 6 device. A submenu that is absent or unsupported counts as empty; any other failure propagates.</summary>
    private async Task<List<OspfV3ObjectRef>> CaptureV6OspfV3Async(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        string[] paths =
        [
            "/routing/ospf-v3/instance/print",
            "/routing/ospf-v3/area/print",
            "/routing/ospf-v3/area/range/print",
            "/routing/ospf-v3/interface/print",
            "/routing/ospf-v3/network/print",
        ];

        List<OspfV3ObjectRef> result = [];
        foreach (string path in paths)
        {
            try
            {
                IEnumerable<ITikReSentence> rows = await connection
                    .CreateCommand(path)
                    .ExecuteListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (ITikReSentence row in rows)
                {
                    result.Add(new OspfV3ObjectRef
                    {
                        Path = path.Replace("/print", string.Empty, StringComparison.Ordinal),
                        Id = Field(row, ".id"),
                        Name = Field(row, "name"),
                        Kind = path,
                    });
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsAbsentMenuException(ex))
            {
                // Unsupported or absent submenu is empty for that path only; keep scanning siblings.
                logger.LogInformation("OSPFv3 menu {Path} absent or unsupported on RouterOS v6; treating path as empty",
                    path);
                continue;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"OSPFv3 capture failed for {path}: {ex.Message}",
                    ex);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<OspfV7Inventory> ReadV7InventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken = default)
    {
        // Each required OSPFv3 residual collection is captured independently. A failed query/parse
        // must never surface as an empty successful collection (empty ≠ proven absent).
        List<OspfInstanceRow> instances = await CaptureRequiredCollectionAsync(
                connection,
                "instances",
                "/routing/ospf/instance/print",
                MapInstance,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfAreaRow> areas = await CaptureRequiredCollectionAsync(
                connection,
                "areas",
                "/routing/ospf/area/print",
                MapAreaV7,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfAreaRangeRow> ranges = await CaptureRequiredCollectionAsync(
                connection,
                "area-ranges",
                "/routing/ospf/area/range/print",
                MapRange,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfInterfaceTemplateRow> templates = await CaptureRequiredCollectionAsync(
                connection,
                "interface-templates",
                "/routing/ospf/interface-template/print",
                MapInterfaceTemplate,
                cancellationToken)
            .ConfigureAwait(false);

        // Always the RouterOS v7 rule menus — never the legacy /routing/filter table.
        List<OspfRoutingFilterRow> filters = await ReadV7RoutingFilterInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        List<OspfV3ObjectRef> v3 = instances
            .Where(static i => string.Equals(i.Version, "3", StringComparison.OrdinalIgnoreCase))
            .Select(static i => new OspfV3ObjectRef
            {
                Path = "/routing/ospf/instance", Id = i.Id, Name = i.Name, Kind = "instance-v3",
            })
            .ToList();

        return new OspfV7Inventory
        {
            CaptureStatus = OspfInventoryCaptureStatus.Complete,
            Instances = instances,
            Areas = areas,
            AreaRanges = ranges,
            Templates = templates,
            Filters = filters,
            OspfV3Objects = v3,
        };
    }

    /// <inheritdoc />
    public async Task RemoveAllRoutingFiltersAsync(
        ITikConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();

        RouterOsVersion version = await ReadRouterOsVersionOrThrowAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        if (version.IsV7OrLater)
        {
            await RemoveAllRowsByIdAsync(
                    connection,
                    OspfRoutingFilterMenus.V7FilterRulePrint,
                    OspfRoutingFilterMenus.V7FilterRuleRemove,
                    requiredMenu: true,
                    cancellationToken)
                .ConfigureAwait(false);
            await RemoveAllRowsByIdAsync(
                    connection,
                    OspfRoutingFilterMenus.V7FilterSelectRulePrint,
                    OspfRoutingFilterMenus.V7FilterSelectRuleRemove,
                    requiredMenu: false,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await RemoveAllRowsByIdAsync(
                connection,
                OspfRoutingFilterMenus.V6FilterPrint,
                OspfRoutingFilterMenus.V6FilterRemove,
                requiredMenu: true,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> CountRoutingFiltersAsync(
        ITikConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();

        RouterOsVersion version = await ReadRouterOsVersionOrThrowAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        if (version.IsV7OrLater)
        {
            return (await ReadV7RoutingFilterInventoryAsync(connection, cancellationToken).ConfigureAwait(false))
                .Count;
        }

        return (await ReadV6RoutingFilterInventoryAsync(connection, cancellationToken).ConfigureAwait(false))
            .Count;
    }

    /// <inheritdoc />
    public async Task ClearOspfRedistributionAsync(
        ITikConnection connection,
        string instanceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/instance/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (ITikReSentence row in rows)
        {
            if (string.Equals(Field(row, "version"), "3", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(Field(row, "name"), instanceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? id = Field(row, ".id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            ITikCommand set = connection.CreateCommand("/routing/ospf/instance/set");
            set.AddParameter(".id", id);
            set.AddParameter("redistribute", "");
            await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task ClearOspfInstanceFilterReferencesAsync(
        ITikConnection connection,
        string instanceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/instance/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (ITikReSentence row in rows)
        {
            // Never mutate OSPFv3 instances here — dedicated RemoveOspfV3Async owns that path.
            if (string.Equals(Field(row, "version"), "3", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(Field(row, "name"), instanceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? id = Field(row, ".id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            // RouterOS 7 uses in-filter + out-filter-chain/out-filter-select.
            // Do NOT unset bare "out-filter" — it is ambiguous with out-filter-chain/select.
            string[] filterProperties =
            [
                "in-filter",
                "in-filter-chain",
                "out-filter-chain",
                "out-filter-select",
            ];

            foreach (string propertyName in filterProperties)
            {
                string? current = Field(row, propertyName);
                if (string.IsNullOrWhiteSpace(current))
                {
                    continue;
                }

                await UnsetPropertyAsync(
                        connection,
                        "/routing/ospf/instance/unset",
                        id,
                        propertyName,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            logger.LogInformation(
                "Cleared OSPFv2 instance filter references via unset (when set). Id={Id}, Name={Name}",
                id,
                Field(row, "name") ?? "<unnamed>");
        }
    }

    /// <inheritdoc />
    public async Task SetInstanceRouterIdAsync(
        ITikConnection connection,
        string instanceName,
        string routerId,
        CancellationToken cancellationToken = default)
    {
        string? id = await FindInstanceIdAsync(connection, instanceName, cancellationToken)
            .ConfigureAwait(false);
        if (id is null)
        {
            throw new InvalidOperationException($"OSPF instance '{instanceName}' not found.");
        }

        ITikCommand set = connection.CreateCommand("/routing/ospf/instance/set");
        set.AddParameter(".id", id);
        set.AddParameter("router-id", routerId);
        await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OspfIpAddressRow>> ReadIpAddressInventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // Unfiltered /ip/address/print exposes all assigned IPv4 addresses, including those whose
        // interface is disabled when RouterOS still lists the address row.
        return await PrintMappedAsync(
                connection,
                "/ip/address/print",
                MapIpAddress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Captures OSPF neighbour rows for plan-time backbone adjacency evidence.</summary>
    private async Task<List<OspfNeighbourRow>> CaptureNeighbourInventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Dictionary<string, string>> rows =
            await ReadOspfNeighboursAsync(connection, cancellationToken).ConfigureAwait(false);
        return rows
            .Select(static n => new OspfNeighbourRow
            {
                Address = GetDict(n, "address"),
                RouterId = GetDict(n, "router-id"),
                State = GetDict(n, "state"),
                Interface = GetDict(n, "interface") ?? GetDict(n, "iface"),
            })
            .ToList();
    }

    /// <summary>Captures <c>/routing/id</c> rows used to resolve symbolic OSPF router-id references.</summary>
    private async Task<List<OspfRoutingIdRow>> CaptureRoutingIdInventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PrintMappedAsync(
                    connection,
                    "/routing/id/print",
                    static row => new OspfRoutingIdRow
                    {
                        Id = Field(row, ".id"),
                        Name = Field(row, "name"),
                        Address = Field(row, "id") ?? Field(row, "address"),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Menu absent on ROS6 / older builds — treat as empty rather than failing capture.
            logger.LogDebug(ex, "OSPF capture: /routing/id inventory unavailable; treating as empty");
            return [];
        }
    }

    /// <inheritdoc />
    public async Task EnsureOspfAreaAsync(
        ITikConnection connection,
        string instanceName,
        OspfPlanArea area,
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/area/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        ITikReSentence? existing = rows.FirstOrDefault(r =>
            string.Equals(Field(r, "instance"), instanceName, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(Field(r, "name"), area.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Field(r, "area-id"), area.AreaId, StringComparison.Ordinal)));
        // Fallback only for dangling/empty instance ownership on the intended OSPFv2 instance path.
        // Never adopt an area that already belongs to a different named instance (e.g. residual OSPFv3).
        existing ??= rows.FirstOrDefault(r =>
            (string.IsNullOrWhiteSpace(Field(r, "instance"))
             || string.Equals(Field(r, "instance"), instanceName, StringComparison.OrdinalIgnoreCase))
            && (string.Equals(Field(r, "name"), area.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Field(r, "area-id"), area.AreaId, StringComparison.Ordinal)));

        ITikReSentence? foreignCollision = rows.FirstOrDefault(r =>
            !string.IsNullOrWhiteSpace(Field(r, "instance"))
            && !string.Equals(Field(r, "instance"), instanceName, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(Field(r, "name"), area.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Field(r, "area-id"), area.AreaId, StringComparison.Ordinal)));
        if (existing is null && foreignCollision is not null)
        {
            throw new InvalidOperationException(
                $"Refusing OSPFv2 area ensure for '{area.Name}' (area-id={area.AreaId}): a live area "
                + $"with the same name/area-id belongs to instance '{Field(foreignCollision, "instance")}'.");
        }

        if (existing is null)
        {
            ITikCommand add = connection.CreateCommand("/routing/ospf/area/add");
            add.AddParameter("name", area.Name);
            add.AddParameter("area-id", area.AreaId);
            add.AddParameter("instance", instanceName);
            add.AddParameter("type", area.TargetType);
            if (area.DefaultCost is not null)
            {
                add.AddParameter("default-cost", area.DefaultCost);
            }

            // Never set no-summaries on add — fleet stub areas must permit inter-area summaries.
            await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation(
                "OSPF area added name={Name} default-cost={DefaultCost} source-default-cost={SourceDefaultCost}",
                area.Name,
                area.DefaultCost ?? "<unset>",
                area.SourceDefaultCost ?? "<unset>");
            return;
        }

        string areaId = Field(existing, ".id")!;
        ITikCommand set = connection.CreateCommand("/routing/ospf/area/set");
        set.AddParameter(".id", areaId);
        // Keep area→instance association valid after instance rename (e.g. default → default-v2).
        set.AddParameter("instance", instanceName);
        string? liveAreaId = Field(existing, "area-id");
        if (!string.IsNullOrWhiteSpace(area.SourceAreaId)
            && string.Equals(liveAreaId, area.SourceAreaId, StringComparison.Ordinal))
        {
            set.AddParameter("area-id", area.AreaId);
            logger.LogWarning(
                "OSPF area '{Name}' area-id renumbered {Old} → {New} (Loopback Router ID)",
                area.Name,
                liveAreaId,
                area.AreaId);
        }

        set.AddParameter("type", area.TargetType);
        if (area.DefaultCost is not null)
        {
            set.AddParameter("default-cost", area.DefaultCost);
        }

        await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // no-summaries is a flag (()). Setting =no enables it. Clear via /unset only. Never enable.
        if (!area.NoSummaries && IsFlagPresent(Field(existing, "no-summaries")))
        {
            await UnsetPropertyAsync(
                    connection,
                    "/routing/ospf/area/unset",
                    areaId,
                    "no-summaries",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else if (area.NoSummaries)
        {
            throw new InvalidOperationException(
                $"Refusing to enable no-summaries on area '{area.Name}'; fleet policy requires it absent.");
        }

        if (area.DefaultCost is null)
        {
            // RouterOS API unset via /routing/ospf/area/unset =value-name=default-cost (tik4net UnsetValueName).
            await UnsetPropertyAsync(
                    connection,
                    "/routing/ospf/area/unset",
                    areaId,
                    "default-cost",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        logger.LogInformation(
            "OSPF area updated name={Name} default-cost={DefaultCost} source-default-cost={SourceDefaultCost}",
            area.Name,
            area.DefaultCost ?? "<unset>",
            area.SourceDefaultCost ?? "<unset>");
    }

    /// <inheritdoc />
    public async Task EnsureOspfAreaRangeAsync(
        ITikConnection connection,
        OspfPlanAreaRange range,
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/area/range/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        bool exists = rows.Any(r =>
            string.Equals(Field(r, "area"), range.AreaName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ReadAreaRangePrefix(r)?.Trim(), range.RangeCidr, StringComparison.Ordinal));
        if (exists)
        {
            return;
        }

        ITikCommand add = connection.CreateCommand("/routing/ospf/area/range/add");
        add.AddParameter("area", range.AreaName);
        // RouterOS 7 uses prefix= (v6 export syntax used range=).
        add.AddParameter("prefix", range.RangeCidr);
        if (!string.IsNullOrWhiteSpace(range.Comment))
        {
            add.AddParameter("comment", range.Comment);
        }

        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureBackhaulTemplateAsync(
        ITikConnection connection,
        OspfPlanBackhaulTemplate template,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Passive)
        {
            throw new OspfBackboneMutationGuardException(
                $"Refusing backhaul ensure for '{template.Interface}': plan Passive must be false.");
        }

        if (template.Cost != OspfMigrationPlanner.FleetBackhaulCost)
        {
            throw new OspfBackboneMutationGuardException(
                $"Refusing backhaul ensure for '{template.Interface}': cost must be {OspfMigrationPlanner.FleetBackhaulCost}.");
        }

        if (!OspfBackhaulType.IsAllowed(template.Type))
        {
            throw new OspfBackboneMutationGuardException(
                $"Refusing backhaul ensure for '{template.Interface}': type '{template.Type}' is not ptp, broadcast or ptmp.");
        }

        if (!OspfBackhaulType.IsPtp(template.Type))
        {
            logger.LogWarning(
                "Backhaul '{Interface}' {Network} kept on source network type '{Type}' (not converted to ptp); "
                + "the peer must use the same type",
                template.Interface,
                template.NetworkCidr,
                template.Type);
        }

        List<ITikReSentence> rows = (await connection
                .CreateCommand("/routing/ospf/interface-template/print")
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToList();

        List<ITikReSentence> matches = rows
            .Where(r =>
                string.Equals(Field(r, "area"), template.AreaName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Field(r, "interfaces"), template.Interface, StringComparison.Ordinal)
                && string.Equals(NormalizeCidr(Field(r, "networks")), NormalizeCidr(template.NetworkCidr),
                    StringComparison.Ordinal))
            .ToList();

        if (matches.Count > 1)
        {
            throw new OspfBackboneMutationGuardException(
                $"Ambiguous backhaul template match for '{template.Interface}' {template.NetworkCidr} (count={matches.Count}); fail-closed.");
        }

        if (matches.Count == 1)
        {
            ITikReSentence existing = matches[0];
            string id = Field(existing, ".id")
                        ?? throw new OspfBackboneMutationGuardException("Backhaul template .id missing.");

            // CRITICAL: passive on interface-template is a flag (()). Presence enables it.
            // NEVER send =passive=… on an active backhaul set/add. Clear only via /unset.
            bool needsPassiveClear = IsFlagPresent(Field(existing, "passive"));
            bool disabled = IsTruthy(Field(existing, "disabled"));
            bool typeOk = OspfBackhaulType.Matches(Field(existing, "type"), template.Type);
            bool costOk = string.Equals(
                Field(existing, "cost"),
                template.Cost.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal);

            if (needsPassiveClear)
            {
                logger.LogWarning(
                    "Backhaul template .id={Id} is currently passive; clearing flag via unset before asserting active state",
                    id);
                await UnsetPropertyAsync(
                        connection,
                        "/routing/ospf/interface-template/unset",
                        id,
                        "passive",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (needsPassiveClear || disabled || !typeOk || !costOk)
            {
                ITikCommand set = connection.CreateCommand("/routing/ospf/interface-template/set");
                set.AddParameter(".id", id);
                set.AddParameter("disabled", "no");
                set.AddParameter("type", template.Type);
                set.AddParameter("cost", template.Cost.ToString(CultureInfo.InvariantCulture));
                // Intentionally omit passive — sending passive=no enables the flag on ROS7.
                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await AssertBackhaulTemplateActiveAsync(connection, template, id, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        ITikCommand add = connection.CreateCommand("/routing/ospf/interface-template/add");
        add.AddParameter("area", template.AreaName);
        add.AddParameter("interfaces", template.Interface);
        add.AddParameter("networks", template.NetworkCidr);
        add.AddParameter("type", template.Type);
        add.AddParameter("cost", template.Cost.ToString(CultureInfo.InvariantCulture));
        add.AddParameter("disabled", "no");
        // Do not add passive parameter — default is active.
        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await AssertBackhaulTemplateActiveAsync(connection, template, expectedId: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureLoopbackTemplateAsync(
        ITikConnection connection,
        OspfPlanLoopbackTemplate template,
        IReadOnlyList<OspfPlanBackhaulTemplate> protectedBackhauls,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!template.Passive)
        {
            throw new InvalidOperationException($"Loopback '{template.NetworkCidr}' must be Passive=true.");
        }

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/interface-template/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        List<ITikReSentence> matches = rows
            .Where(r => MatchesLoopbackTemplateRow(r, template))
            .ToList();

        if (matches.Count > 1)
        {
            throw new OspfBackboneMutationGuardException(
                $"Ambiguous loopback template match for {template.NetworkCidr} (count={matches.Count}); fail-closed.");
        }

        if (matches.Count == 1)
        {
            ITikReSentence existing = matches[0];
            string id = Field(existing, ".id")
                        ?? throw new OspfBackboneMutationGuardException("Loopback template .id missing.");
            ForbidProtectedBackhaulMutation(id, existing, protectedBackhauls, "loopback ensure");

            string? currentType = Field(existing, "type");
            // RouterOS 7 rejects /unset value-name=type. Recreate only when an explicit PTP type was forced.
            // Default print values such as broadcast must not trigger remove/recreate every run.
            // Make-before-break is NOT used: overlapping interface-template matchers (interfaces=/networks=)
            // can apply concurrently under OR-style matching, and AssertLoopback requires exactly one row.
            bool forcedPtp = !string.IsNullOrWhiteSpace(currentType)
                             && (currentType.Equals("ptp", StringComparison.OrdinalIgnoreCase)
                                 || currentType.Equals("point-to-point", StringComparison.OrdinalIgnoreCase));
            if (forcedPtp)
            {
                await RecreateLoopbackWithoutForcedPtpAsync(
                        connection,
                        template,
                        id,
                        currentType!,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            bool disabled = IsTruthy(Field(existing, "disabled"));
            bool passiveOk = IsFlagPresent(Field(existing, "passive")) || IsTruthy(Field(existing, "passive"));
            if (disabled || !passiveOk)
            {
                ITikCommand set = connection.CreateCommand("/routing/ospf/interface-template/set");
                set.AddParameter(".id", id);
                set.AddParameter("disabled", "no");
                SetFlagEnabled(set, "passive");
                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await AssertLoopbackTemplateStateAsync(connection, template, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await AddPassiveLoopbackTemplateAsync(connection, template, cancellationToken)
            .ConfigureAwait(false);
        await AssertLoopbackTemplateStateAsync(connection, template, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Remove-then-recreate for forced PTP Loopbacks. Stages are logged explicitly so a mid-sequence
    /// failure can be diagnosed without replaying stale <c>.id</c> values.
    /// </summary>
    private async Task RecreateLoopbackWithoutForcedPtpAsync(
        ITikConnection connection,
        OspfPlanLoopbackTemplate template,
        string removedId,
        string priorType,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Loopback PTP clear stage=remove-begin .id={Id} type={Type} area={Area} interfaces={If} networks={Net}",
            removedId,
            priorType,
            template.AreaName,
            template.Interface,
            template.NetworkCidr);

        try
        {
            await RemoveByIdAsync(
                    connection,
                    "/routing/ospf/interface-template/remove",
                    removedId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback recreate stage=remove-failed .id={removedId} type={priorType}; "
                + "old template may still be present. Re-read inventory before any retry.",
                ex);
        }

        logger.LogWarning(
            "Loopback PTP clear stage=removed .id={Id}; Loopback OSPF advertisement may be absent until replacement is verified",
            removedId);

        try
        {
            await AddPassiveLoopbackTemplateAsync(connection, template, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback recreate stage=add-failed after-remove .id={removedId} type={priorType}; "
                + "Loopback advertisement is absent. Re-read complete inventory and derive next operation from actual state; "
                + "do not replay using the stale removed .id.",
                ex);
        }

        logger.LogInformation(
            "Loopback PTP clear stage=added after-remove prior.id={Id}; verifying replacement",
            removedId);

        try
        {
            await AssertLoopbackTemplateStateAsync(connection, template, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback recreate stage=verify-failed after-remove-and-add prior.id={removedId}; "
                + "replacement missing or incorrect. Re-read inventory before retry; do not mark migration successful.",
                ex);
        }

        logger.LogInformation(
            "Loopback PTP clear stage=verified prior.id={Id} networks={Net}",
            removedId,
            template.NetworkCidr);
    }

    /// <summary>Adds a passive interface-template for the planned loopback. The <c>interfaces</c> matcher is set only when the plan names an interface, and no <c>type</c> is set so loopbacks are never forced to point-to-point.</summary>
    private static async Task AddPassiveLoopbackTemplateAsync(
        ITikConnection connection,
        OspfPlanLoopbackTemplate template,
        CancellationToken cancellationToken)
    {
        ITikCommand add = connection.CreateCommand("/routing/ospf/interface-template/add");
        add.AddParameter("area", template.AreaName);
        add.AddParameter("networks", template.NetworkCidr);
        if (!string.IsNullOrWhiteSpace(template.Interface))
        {
            add.AddParameter("interfaces", template.Interface);
        }

        SetFlagEnabled(add, "passive");
        // Do not set type — never force PTP on loopbacks.
        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureSiteNetworkTemplateAsync(
        ITikConnection connection,
        OspfPlanSiteNetworkTemplate template,
        IReadOnlyList<OspfPlanBackhaulTemplate> protectedBackhauls,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!template.Passive)
        {
            throw new InvalidOperationException($"Site matcher '{template.NetworkCidr}' must be Passive=true.");
        }

        if (string.IsNullOrWhiteSpace(template.Interfaces))
        {
            throw new InvalidOperationException(
                $"Site matcher '{template.NetworkCidr}' must declare an interfaces matcher.");
        }

        await EnsurePlannedSiteTemplateAsync(
                connection,
                template,
                protectedBackhauls,
                cancellationToken)
            .ConfigureAwait(false);

        await AssertSiteNetworkTemplateStateAsync(connection, template, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task AssertSiteNetworkTemplateStateAsync(
        ITikConnection connection,
        OspfPlanSiteNetworkTemplate template,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(template);
        cancellationToken.ThrowIfCancellationRequested();

        if (!template.Passive)
        {
            throw new InvalidOperationException(
                $"Site matcher '{template.NetworkCidr}' assertion requires Passive=true.");
        }

        if (!OspfSiteMatcherConsolidation.IsAllInterfaces(template.Interfaces)
            && string.IsNullOrWhiteSpace(template.Interfaces))
        {
            throw new InvalidOperationException(
                $"Site matcher '{template.NetworkCidr}' assertion requires a non-empty interfaces matcher.");
        }

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/interface-template/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        List<ITikReSentence> matches = rows
            .Where(r =>
                OspfSiteMatcherConsolidation.MatchesPlannedSite(
                    Field(r, "area"),
                    Field(r, "interfaces"),
                    Field(r, "networks"),
                    IsFlagPresent(Field(r, "passive")) || IsTruthy(Field(r, "passive")),
                    IsTruthy(Field(r, "disabled")),
                    template))
            .ToList();

        if (matches.Count == 0)
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed: planned matcher area='{template.AreaName}' "
                + $"interfaces='{template.Interfaces}' networks='{template.NetworkCidr}' is absent on readback. "
                + "Cleanup must not start.");
        }

        if (matches.Count > 1)
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed: planned matcher area='{template.AreaName}' "
                + $"interfaces='{template.Interfaces}' networks='{template.NetworkCidr}' matches {matches.Count} live rows. "
                + "Cleanup must not start.");
        }

        ITikReSentence live = matches[0];
        string? liveId = Field(live, ".id");
        if (string.IsNullOrWhiteSpace(liveId))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed: matching row for '{template.NetworkCidr}' has no .id. "
                + "Cleanup must not start.");
        }

        if (!string.Equals(Field(live, "area"), template.AreaName, StringComparison.OrdinalIgnoreCase))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed (.id={liveId}): area='{Field(live, "area")}' expected '{template.AreaName}'. "
                + "Cleanup must not start.");
        }

        if (!OspfSiteMatcherConsolidation.InterfacesEqual(Field(live, "interfaces"), template.Interfaces))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed (.id={liveId}): interfaces='{Field(live, "interfaces")}' "
                + $"expected '{template.Interfaces}'. Cleanup must not start.");
        }

        if (!OspfNetworkList.SetsEqual(Field(live, "networks"), template.NetworkCidr))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed (.id={liveId}): networks='{Field(live, "networks")}' "
                + $"expected exact set '{template.NetworkCidr}'. Cleanup must not start.");
        }

        if (!IsFlagPresent(Field(live, "passive")) && !IsTruthy(Field(live, "passive")))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed (.id={liveId}): passive is absent. Cleanup must not start.");
        }

        if (IsTruthy(Field(live, "disabled")))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed (.id={liveId}): template is disabled. Cleanup must not start.");
        }

        string? type = Field(live, "type");
        if (!string.IsNullOrWhiteSpace(type)
            && (type.Equals("ptp", StringComparison.OrdinalIgnoreCase)
                || type.Equals("point-to-point", StringComparison.OrdinalIgnoreCase)))
        {
            throw new OspfBackboneMutationGuardException(
                $"Site template assertion failed (.id={liveId}): unexpected explicit PTP type '{type}'. "
                + "Cleanup must not start.");
        }

        logger.LogInformation(
            "Site template asserted .id={Id} area={Area} interfaces={If} networks={Net}",
            liveId,
            template.AreaName,
            template.Interfaces,
            template.NetworkCidr);
    }

    /// <inheritdoc />
    public async Task RemoveObsoleteTemplatesAsync(
        ITikConnection connection,
        OspfMigrationPlan plan,
        CancellationToken cancellationToken = default)
    {
        // Classify complete inventory and abort before ANY deletion if conflicting unknowns exist.
        // Unrelated PreservedUnmanaged templates are retained and never deleted.
        List<OspfTemplateInventoryRow> initial = await PrintTemplateInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        OspfTemplateClassificationReport initialReport = OspfTemplateCleanupClassifier.ClassifyOrThrow(plan, initial);

        if (initialReport.PreservedUnmanaged.Count > 0)
        {
            logger.LogInformation(
                "Preserving {Count} unrelated OSPF template(s) during cleanup: {Detail}",
                initialReport.PreservedUnmanaged.Count,
                string.Join(
                    " | ",
                    initialReport.PreservedUnmanaged.Select(static p => p.Row.Describe())));
        }

        List<string> legacyFingerprints = initialReport.KnownLegacy
            .Select(static l => OspfTemplateCleanupClassifier.LegacyFingerprint(l.Row))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        HashSet<string> protectedIds = OspfTemplateCleanupClassifier.ProtectedIds(initialReport);
        int expectedPlannedCount = initialReport.PlannedProtectedCount;
        int expectedPreservedCount = initialReport.PreservedUnmanaged.Count;

        foreach (string fingerprint in legacyFingerprints)
        {
            List<OspfTemplateInventoryRow> live = await PrintTemplateInventoryAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            OspfTemplateClassificationReport liveReport = OspfTemplateCleanupClassifier.ClassifyOrThrow(plan, live);

            HashSet<string> liveProtected = OspfTemplateCleanupClassifier.ProtectedIds(liveReport);
            if (!protectedIds.SetEquals(liveProtected))
            {
                throw new OspfBackboneMutationGuardException(
                    "Protected OSPF template identity set changed during cleanup; aborting further deletions.");
            }

            List<OspfClassifiedTemplate> candidates = liveReport.KnownLegacy
                .Where(l => string.Equals(
                    OspfTemplateCleanupClassifier.LegacyFingerprint(l.Row),
                    fingerprint,
                    StringComparison.Ordinal))
                .ToList();

            if (candidates.Count == 0)
            {
                logger.LogInformation(
                    "Known-legacy OSPF template fingerprint already absent before remove ({Fingerprint})",
                    fingerprint);
                continue;
            }

            if (candidates.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Known-legacy OSPF template fingerprint matches {candidates.Count} live rows during cleanup; aborting. "
                    + string.Join(" | ", candidates.Select(static c => c.Row.Describe())));
            }

            OspfClassifiedTemplate candidate = candidates[0];
            string currentId = candidate.Row.Id
                               ?? throw new InvalidOperationException(
                                   "Known-legacy template missing .id after refresh; aborting.");

            if (protectedIds.Contains(currentId)
                || candidate.Classification != OspfTemplateClassification.KnownLegacy)
            {
                throw new OspfBackboneMutationGuardException(
                    $"Refusing remove of .id={currentId}: refreshed classification is {candidate.Classification} ({candidate.Row.Describe()}).");
            }

            await RemoveByIdAsync(
                    connection,
                    "/routing/ospf/interface-template/remove",
                    currentId,
                    cancellationToken)
                .ConfigureAwait(false);
            logger.LogInformation(
                "Removed known-legacy OSPF template .id={Id} interfaces={If} networks={Net}",
                currentId,
                candidate.Row.Interfaces,
                candidate.Row.Networks);

            List<OspfTemplateInventoryRow> after = await PrintTemplateInventoryAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            if (after.Any(r => string.Equals(r.Id, currentId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Known-legacy OSPF template .id={currentId} still present after remove.");
            }

            if (after.Any(r => string.Equals(
                    OspfTemplateCleanupClassifier.LegacyFingerprint(r),
                    fingerprint,
                    StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Known-legacy OSPF template fingerprint still present after remove of .id={currentId}.");
            }
        }

        List<OspfTemplateInventoryRow> finalRows = await PrintTemplateInventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        OspfTemplateClassificationReport finalReport = OspfTemplateCleanupClassifier.ClassifyOrThrow(plan, finalRows);
        int expectedFinalCount = expectedPlannedCount + expectedPreservedCount;
        if (finalRows.Count != expectedFinalCount
            || finalReport.KnownLegacy.Count != 0
            || finalReport.Unknown.Count != 0
            || finalReport.PlannedProtectedCount != expectedPlannedCount
            || finalReport.PreservedUnmanaged.Count != expectedPreservedCount)
        {
            throw new InvalidOperationException(
                $"OSPF template cleanup final inventory invalid: count={finalRows.Count}, "
                + $"planned-protected={finalReport.PlannedProtectedCount}, "
                + $"preserved-unmanaged={finalReport.PreservedUnmanaged.Count}, "
                + $"legacy={finalReport.KnownLegacy.Count}, conflicting-unknown={finalReport.Unknown.Count}, "
                + $"expected planned={expectedPlannedCount}, expected preserved={expectedPreservedCount}.");
        }
    }

    /// <summary>Reads every OSPF interface-template and maps it to a sanitised inventory row, resolving each row's area to its owning instance.</summary>
    private async Task<List<OspfTemplateInventoryRow>> PrintTemplateInventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> areaInstances = await PrintAreaInstanceMapAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/interface-template/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(r => MapTemplateInventoryRow(r, areaInstances)).ToList();
    }

    /// <summary>Reads <c>/routing/ospf/area</c> and maps area name to owning instance name (case-insensitive); areas missing either value are skipped.</summary>
    private async Task<Dictionary<string, string>> PrintAreaInstanceMapAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> areas = await connection
            .CreateCommand("/routing/ospf/area/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (ITikReSentence area in areas)
        {
            string? name = Field(area, "name");
            string? instance = Field(area, "instance");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(instance))
            {
                continue;
            }

            map[name] = instance;
        }

        return map;
    }

    /// <summary>Maps a live interface-template row to a sanitised inventory row. Auth-key aliases are reduced to presence, fingerprint and ambiguity, so plaintext keys are never retained.</summary>
    private static OspfTemplateInventoryRow MapTemplateInventoryRow(
        ITikReSentence row,
        IReadOnlyDictionary<string, string> areaInstances)
    {
        OspfTemplateSemanticIdentity.AuthKeyResolution authKey =
            OspfTemplateSemanticIdentity.ResolveAuthKey(
                Field(row, "auth-key"),
                Field(row, "authentication-key"));
        string? area = Field(row, "area");
        string? areaInstance = null;
        if (!string.IsNullOrWhiteSpace(area)
            && areaInstances.TryGetValue(area, out string? resolved))
        {
            areaInstance = resolved;
        }

        (bool disabled, OspfAdminState adminState) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new OspfTemplateInventoryRow
        {
            Id = Field(row, ".id"),
            Area = area,
            Interfaces = Field(row, "interfaces"),
            Networks = Field(row, "networks") ?? Field(row, "network"),
            Type = Field(row, "type"),
            Cost = Field(row, "cost"),
            Passive = IsFlagPresent(Field(row, "passive")) || IsTruthy(Field(row, "passive")),
            Disabled = disabled,
            AdminState = adminState,
            Auth = Field(row, "auth"),
            AuthId = Field(row, "auth-id"),
            AuthKeyPresent = authKey.Present,
            AuthKeyFingerprint = authKey.Fingerprint,
            AuthKeyAmbiguous = authKey.Ambiguous,
            Priority = Field(row, "priority"),
            UseBfd = Field(row, "use-bfd"),
            HelloInterval = Field(row, "hello-interval"),
            DeadInterval = Field(row, "dead-interval"),
            RetransmitInterval = Field(row, "retransmit-interval"),
            TransmitDelay = Field(row, "transmit-delay"),
            InstanceId = Field(row, "instance-id"),
            AreaInstanceName = areaInstance,
            PrefixList = Field(row, "prefix-list"),
            VlinkNeighborId = Field(row, "vlink-neighbor-id"),
            VlinkTransitArea = Field(row, "vlink-transit-area"),
            Comment = OspfTemplateSemanticIdentity.NormalizeComment(Field(row, "comment")),
        };
    }

    /// <summary>
    /// Parses an optional RouterOS boolean.
    /// </summary>
    /// <param name="value">Raw field value; null or empty means not set.</param>
    /// <returns>True for <c>true</c>/<c>yes</c>/<c>1</c>, false for <c>false</c>/<c>no</c>/<c>0</c>, otherwise null (unset or unrecognised).</returns>
    private static bool? ParseOptionalBool(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length == 0)
        {
            return null;
        }

        if (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value == "1")
        {
            return true;
        }

        if (value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("no", StringComparison.OrdinalIgnoreCase)
            || value == "0")
        {
            return false;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task RemoveOspfV3Async(
        ITikConnection connection,
        OspfMigrationPlan plan,
        CancellationToken cancellationToken = default)
    {
        // Plan is retained for interface compatibility; OSPFv3 removal is mandatory and driven by
        // live inventory selection (plan.RemoveAllOspfV3 cannot suppress removal).
        _ = plan;
        OspfV7Inventory inventory = await ReadV7InventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        OspfV3RemovalSelection.Result selection = OspfV3RemovalSelection.Build(inventory);
        if (!selection.Succeeded)
        {
            throw new InvalidOperationException(
                selection.FailureDetail ?? "OSPFv3 removal selection failed closed.");
        }

        foreach (string id in selection.TemplateIds)
        {
            await RemoveByIdAsync(connection, "/routing/ospf/interface-template/remove", id, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (string id in selection.RangeIds)
        {
            await RemoveByIdAsync(connection, "/routing/ospf/area/range/remove", id, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (string id in selection.AreaIds)
        {
            await RemoveByIdAsync(connection, "/routing/ospf/area/remove", id, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (string id in selection.InstanceIds)
        {
            await RemoveByIdAsync(connection, "/routing/ospf/instance/remove", id, cancellationToken)
                .ConfigureAwait(false);
        }

        if (selection.InstanceIds.Count > 0)
        {
            logger.LogInformation(
                "Removed OSPFv3 objects by .id (templates={Templates}, ranges={Ranges}, areas={Areas}, instances={Instances})",
                selection.TemplateIds.Count,
                selection.RangeIds.Count,
                selection.AreaIds.Count,
                selection.InstanceIds.Count);
        }
    }

    /// <summary>
    /// Clears a RouterOS property using the API <c>/…/unset</c> command with
    /// <see cref="TikSpecialProperties.UnsetValueName"/> (=value-name=…).
    /// </summary>
    private static async Task UnsetPropertyAsync(
        ITikConnection connection,
        string unsetCommand,
        string id,
        string propertyName,
        CancellationToken cancellationToken)
    {
        ITikCommand unset = connection.CreateCommand(unsetCommand);
        unset.AddParameter(".id", id);
        unset.AddParameter(TikSpecial.UnsetValueName, propertyName);
        await unset.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ensures the planned passive site matcher exists. A single exact match is corrected in place when disabled, non-passive or mismatched; otherwise a single area-wide <c>interfaces=all</c> row is adopted for correction (when the plan uses <c>all</c>), or the template is added. Ambiguous matches fail closed, and protected backhauls are never modified.</summary>
    private async Task EnsurePlannedSiteTemplateAsync(
        ITikConnection connection,
        OspfPlanSiteNetworkTemplate template,
        IReadOnlyList<OspfPlanBackhaulTemplate> protectedBackhauls,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/interface-template/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        List<ITikReSentence> exact = rows
            .Where(r =>
                OspfSiteMatcherConsolidation.MatchesPlannedSite(
                    Field(r, "area"),
                    Field(r, "interfaces"),
                    Field(r, "networks"),
                    IsFlagPresent(Field(r, "passive")) || IsTruthy(Field(r, "passive")),
                    IsTruthy(Field(r, "disabled")),
                    template))
            .ToList();

        // For interfaces=all plans, allow a single area-scoped all-interfaces row to be corrected.
        List<ITikReSentence> areaAll = OspfSiteMatcherConsolidation.IsAllInterfaces(template.Interfaces)
            ? rows
                .Where(r =>
                    string.Equals(Field(r, "area"), template.AreaName, StringComparison.OrdinalIgnoreCase)
                    && OspfSiteMatcherConsolidation.IsAllInterfaces(Field(r, "interfaces")))
                .ToList()
            : [];

        ITikReSentence? existing = exact.Count == 1
            ? exact[0]
            : exact.Count == 0 && areaAll.Count == 1
                ? areaAll[0]
                : null;

        if (exact.Count > 1 || (exact.Count == 0 && areaAll.Count > 1))
        {
            throw new InvalidOperationException(
                $"Ambiguous site template match for {template.AreaName} interfaces={template.Interfaces} networks={template.NetworkCidr}; fail-closed.");
        }

        if (existing is not null)
        {
            string id = Field(existing, ".id")!;
            ForbidProtectedBackhaulMutation(id, existing, protectedBackhauls, "site ensure");

            bool disabled = IsTruthy(Field(existing, "disabled"));
            bool passiveOk = IsFlagPresent(Field(existing, "passive")) || IsTruthy(Field(existing, "passive"));
            bool interfacesOk = OspfSiteMatcherConsolidation.InterfacesEqual(
                Field(existing, "interfaces"),
                template.Interfaces);
            bool networksOk = OspfNetworkList.SetsEqual(Field(existing, "networks"), template.NetworkCidr);
            bool commentOk = string.IsNullOrWhiteSpace(template.Comment)
                             || string.Equals(Field(existing, "comment"), template.Comment, StringComparison.Ordinal);

            if (disabled || !passiveOk || !interfacesOk || !networksOk || !commentOk)
            {
                ITikCommand set = connection.CreateCommand("/routing/ospf/interface-template/set");
                set.AddParameter(".id", id);
                set.AddParameter("disabled", "no");
                set.AddParameter("interfaces", template.Interfaces);
                set.AddParameter("networks", template.NetworkCidr);
                SetFlagEnabled(set, "passive");
                if (!string.IsNullOrWhiteSpace(template.Comment))
                {
                    set.AddParameter("comment", template.Comment);
                }

                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        ITikCommand add = connection.CreateCommand("/routing/ospf/interface-template/add");
        add.AddParameter("area", template.AreaName);
        add.AddParameter("interfaces", template.Interfaces);
        add.AddParameter("networks", template.NetworkCidr);
        SetFlagEnabled(add, "passive");
        if (!string.IsNullOrWhiteSpace(template.Comment))
        {
            add.AddParameter("comment", template.Comment);
        }

        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OspfManagementPlaneBaseline> CaptureManagementPlaneBaselineAsync(
        ITikConnection connection,
        OspfMigrationPlan plan,
        string managementHost,
        CancellationToken cancellationToken = default)
    {
        OspfPlanBackhaulTemplate? bh = plan.ActiveBackhauls.FirstOrDefault();
        OspfV7Inventory inventory = await ReadV7InventoryAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        OspfInterfaceTemplateRow? liveBh = bh is null
            ? null
            : inventory.Templates.FirstOrDefault(t => OspfBackboneSafety.IsDesignatedBackhaulTemplate(t, bh));

        IReadOnlyList<Dictionary<string, string>> neighbours =
            await ReadOspfNeighboursAsync(connection, cancellationToken).ConfigureAwait(false);
        Dictionary<string, string>? full = neighbours.FirstOrDefault(n =>
            string.Equals(GetDict(n, "state"), "Full", StringComparison.OrdinalIgnoreCase));

        string? neighbourAddress = full is null
            ? GetDict(neighbours.FirstOrDefault(), "address")
            : GetDict(full, "address");
        string? neighbourRouterId = full is null
            ? GetDict(neighbours.FirstOrDefault(), "router-id")
            : GetDict(full, "router-id");

        ManagementRouteObservation route = await ObserveManagementRouteAsync(
                connection,
                managementHost,
                cancellationToken)
            .ConfigureAwait(false);

        bool dependsOnBackbone = RouteDependsOnBackbone(
            route,
            bh?.Interface,
            neighbourAddress);

        return new OspfManagementPlaneBaseline
        {
            ManagementHost = managementHost,
            BackboneInterface = bh?.Interface ?? liveBh?.Interfaces,
            BackboneTemplateId = liveBh?.Id,
            BackboneArea = liveBh?.Area ?? bh?.AreaName,
            BackboneNetwork = liveBh?.Networks ?? bh?.NetworkCidr,
            BackboneWasActive = liveBh is { Disabled: false, Passive: false },
            BackboneTemplatePassive = liveBh?.Passive ?? false,
            BackboneTemplateDisabled = liveBh?.Disabled ?? false,
            NeighbourAddress = neighbourAddress,
            NeighbourRouterId = neighbourRouterId,
            NeighbourState = full is null ? GetDict(neighbours.FirstOrDefault(), "state") : GetDict(full, "state"),
            NeighbourWasFull = full is not null,
            ManagementRouteDst = route.DstAddress,
            ManagementRouteGateway = route.Gateway,
            ManagementRouteImmediateGw = route.ImmediateGw,
            ManagementOutgoingInterface = route.OutgoingInterface,
            ManagementRouteActive = route.Active,
            ManagementRouteObserved = route.Observed,
            ManagementRouteDependsOnBackbone = dependsOnBackbone,
        };
    }

    /// <inheritdoc />
    public async Task AssertBackboneStillActiveAsync(
        ITikConnection connection,
        OspfMigrationPlan plan,
        OspfManagementPlaneBaseline baseline,
        CancellationToken cancellationToken = default,
        bool requireFleetCost = true)
    {
        foreach (OspfPlanBackhaulTemplate bh in plan.ActiveBackhauls)
        {
            // Do not force TargetBackboneAreaName (backbone-v2) over the live-remapped area
            // name. RemapPlan may bind logical backbone → live "backbone" (area-id 0.0.0.0
            // fallback) while Target remains backbone-v2; mid-apply templates still say
            // area=backbone. Post-verify may still pass an unmapped logical plan whose live
            // rows already use backbone-v2. Assert matches acceptable backbone area names.
            await AssertBackhaulTemplateActiveAsync(
                    connection,
                    bh,
                    expectedId: null,
                    cancellationToken,
                    requireCostMatch: requireFleetCost,
                    plan: plan)
                .ConfigureAwait(false);
        }

        if (baseline.NeighbourWasFull)
        {
            IReadOnlyList<Dictionary<string, string>> neighbours =
                await ReadOspfNeighboursAsync(connection, cancellationToken).ConfigureAwait(false);
            bool stillFull = neighbours.Any(n =>
                string.Equals(GetDict(n, "state"), "Full", StringComparison.OrdinalIgnoreCase)
                && (baseline.NeighbourAddress is null
                    || string.Equals(GetDict(n, "address"), baseline.NeighbourAddress, StringComparison.Ordinal))
                && (baseline.NeighbourRouterId is null
                    || string.Equals(
                        GetDict(n, "router-id"),
                        baseline.NeighbourRouterId,
                        StringComparison.Ordinal)));

            if (!stillFull)
            {
                throw new OspfBackboneMutationGuardException(
                    $"OSPF neighbour dropped from Full after backbone mutation (prior address={baseline.NeighbourAddress}, router-id={baseline.NeighbourRouterId}). Aborting further OSPF mutations.");
            }
        }

        if (!baseline.ManagementRouteObserved)
        {
            // Route was not observable at baseline — neighbour Full alone is never treated as
            // management reachability proof.
            return;
        }

        ManagementRouteObservation liveRoute = await ObserveManagementRouteAsync(
                connection,
                baseline.ManagementHost,
                cancellationToken)
            .ConfigureAwait(false);

        if (!liveRoute.Observed || !liveRoute.Active)
        {
            throw new OspfBackboneMutationGuardException(
                $"Management route to '{baseline.ManagementHost}' missing or inactive after mutation (baseline dst={baseline.ManagementRouteDst}). Aborting further OSPF mutations.");
        }

        if (!string.Equals(liveRoute.DstAddress, baseline.ManagementRouteDst, StringComparison.Ordinal)
            || !string.Equals(
                liveRoute.Gateway ?? liveRoute.ImmediateGw,
                baseline.ManagementRouteGateway ?? baseline.ManagementRouteImmediateGw,
                StringComparison.Ordinal)
            || !string.Equals(
                liveRoute.OutgoingInterface,
                baseline.ManagementOutgoingInterface,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new OspfBackboneMutationGuardException(
                $"Management route to '{baseline.ManagementHost}' changed after mutation "
                + $"(dst {baseline.ManagementRouteDst}->{liveRoute.DstAddress}, "
                + $"gw {baseline.ManagementRouteGateway}->{liveRoute.Gateway}, "
                + $"outIf {baseline.ManagementOutgoingInterface}->{liveRoute.OutgoingInterface}). "
                + "Aborting further OSPF mutations. Note: this is route verification, not end-to-end connectivity proof.");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Dictionary<string, string>>> ReadOspfNeighboursAsync(
        ITikConnection connection,
        CancellationToken cancellationToken = default)
    {
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/neighbor/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows
            .Select(static r => r.Words.ToDictionary(static kv => kv.Key, static kv => kv.Value))
            .ToList();
    }

    /// <inheritdoc />
    public async Task EnsureOspfInstanceNameAsync(
        ITikConnection connection,
        string currentName,
        string targetName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        if (string.Equals(currentName, targetName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/instance/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        List<ITikReSentence> list = rows.ToList();

        ITikReSentence? targetExisting = list.FirstOrDefault(r =>
            string.Equals(Field(r, "name"), targetName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Field(r, "version"), "3", StringComparison.OrdinalIgnoreCase));
        ITikReSentence? current = list.FirstOrDefault(r =>
            string.Equals(Field(r, "name"), currentName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Field(r, "version"), "3", StringComparison.OrdinalIgnoreCase));

        if (current is null)
        {
            throw new InvalidOperationException(
                $"Cannot rename OSPFv2 instance '{currentName}' → '{targetName}': source instance is missing.");
        }

        if (targetExisting is not null
            && !string.Equals(Field(targetExisting, ".id"), Field(current, ".id"), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cannot rename OSPFv2 instance '{currentName}' → '{targetName}': target name already exists "
                + $"on .id={Field(targetExisting, ".id")}.");
        }

        string id = Field(current, ".id")
                    ?? throw new InvalidOperationException(
                        $"OSPFv2 instance '{currentName}' has no .id; refusing rename.");
        ITikCommand set = connection.CreateCommand("/routing/ospf/instance/set");
        set.AddParameter(".id", id);
        set.AddParameter("name", targetName);
        await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "Renamed OSPFv2 instance '{From}' → '{To}' (.id={Id})",
            currentName,
            targetName,
            id);

        // Verify live name.
        IEnumerable<ITikReSentence> after = await connection
            .CreateCommand("/routing/ospf/instance/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        ITikReSentence? renamed = after.FirstOrDefault(r =>
            string.Equals(Field(r, ".id"), id, StringComparison.Ordinal));
        if (renamed is null
            || !string.Equals(Field(renamed, "name"), targetName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"OSPFv2 instance rename verification failed: expected name '{targetName}' on .id={id}.");
        }

        // Rebind only areas that already pointed at the previous OSPFv2 instance name. This uses the
        // prior instance= string (not name/area-id fallback), so OSPFv3 areas are never selected.
        await RebindOspfV2AreaInstanceReferencesAsync(
                connection,
                currentName,
                targetName,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sets <c>instance=</c> to <paramref name="targetInstanceName"/> on every area whose current
    /// <c>instance</c> equals <paramref name="previousInstanceName"/>, addressing each row by
    /// <c>.id</c>. Does not match by area name or area-id.
    /// </summary>
    private async Task RebindOspfV2AreaInstanceReferencesAsync(
        ITikConnection connection,
        string previousInstanceName,
        string targetInstanceName,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> areas = await connection
            .CreateCommand("/routing/ospf/area/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        List<string> reboundIds = [];
        foreach (ITikReSentence area in areas)
        {
            if (!string.Equals(Field(area, "instance"), previousInstanceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? areaId = Field(area, ".id");
            if (string.IsNullOrWhiteSpace(areaId))
            {
                throw new InvalidOperationException(
                    $"OSPFv2 area '{Field(area, "name")}' still references instance '{previousInstanceName}' "
                    + "but has no .id; refusing ambiguous rebind after instance rename.");
            }

            ITikCommand set = connection.CreateCommand("/routing/ospf/area/set");
            set.AddParameter(".id", areaId);
            set.AddParameter("instance", targetInstanceName);
            await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            reboundIds.Add(areaId);
        }

        if (reboundIds.Count > 0)
        {
            // Read-back: API acceptance alone is not proof the instance= ownership changed.
            IEnumerable<ITikReSentence> after = await connection
                .CreateCommand("/routing/ospf/area/print")
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
            Dictionary<string, ITikReSentence> byId = after
                .Select(static r => (Id: Field(r, ".id"), Row: r))
                .Where(static t => !string.IsNullOrWhiteSpace(t.Id))
                .ToDictionary(static t => t.Id!, static t => t.Row, StringComparer.Ordinal);

            foreach (string areaId in reboundIds)
            {
                if (!byId.TryGetValue(areaId, out ITikReSentence? row)
                    || !string.Equals(Field(row, "instance"), targetInstanceName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"OSPFv2 area rebind verification failed: expected instance '{targetInstanceName}' "
                        + $"on .id={areaId} after rename from '{previousInstanceName}'.");
                }
            }

            logger.LogInformation(
                "Rebound {Count} OSPF area(s) from instance '{From}' → '{To}' after rename",
                reboundIds.Count,
                previousInstanceName,
                targetInstanceName);
        }
    }

    /// <inheritdoc />
    public async Task TryRemoveUnusedRoutingIdAsync(
        ITikConnection connection,
        string? routingIdName,
        CancellationToken cancellationToken = default)
    {
        // Conservative policy: the OSPF migration always writes a literal Loopback IPv4 router-id.
        // Deleting a /routing/id object requires proving no non-OSPF consumer (e.g. BGP) still
        // references it. This worker does not have a complete cross-protocol reference inventory,
        // so obsolete entries are retained rather than risk deleting a live reference.
        if (string.IsNullOrWhiteSpace(routingIdName)
            || OspfLoopbackRouterId.IsDottedQuadIPv4(routingIdName))
        {
            return;
        }

        string name = routingIdName.Trim();
        try
        {
            IEnumerable<ITikReSentence> instances = await connection
                .CreateCommand("/routing/ospf/instance/print")
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
            bool stillReferencedByOspf = instances.Any(r =>
                string.Equals(Field(r, "router-id"), name, StringComparison.OrdinalIgnoreCase));
            if (stillReferencedByOspf)
            {
                logger.LogInformation(
                    "Preserving /routing/id '{Name}' because an OSPF instance still references it",
                    name);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Skipping /routing/id cleanup for '{Name}'; cannot read OSPF instances to assess references",
                name);
            return;
        }

        logger.LogInformation(
            "Retaining /routing/id '{Name}' after OSPF router-id normalisation: complete non-OSPF "
            + "reference inventory is unavailable; deletion is skipped to protect BGP and other consumers",
            name);
    }

    /// <summary>Re-reads the interface-templates and asserts the planned backhaul is present, not passive, not disabled and optionally still at the planned cost; throws <see cref="OspfBackboneMutationGuardException"/> otherwise.</summary>
    private async Task AssertBackhaulTemplateActiveAsync(
        ITikConnection connection,
        OspfPlanBackhaulTemplate template,
        string? expectedId,
        CancellationToken cancellationToken,
        bool requireCostMatch = true,
        OspfMigrationPlan? plan = null)
    {
        List<ITikReSentence> rows = (await connection
                .CreateCommand("/routing/ospf/interface-template/print")
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToList();

        List<ITikReSentence> matches = rows
            .Where(r =>
                (expectedId is null || string.Equals(Field(r, ".id"), expectedId, StringComparison.Ordinal))
                && MatchesBackhaulArea(Field(r, "area"), template, plan)
                && string.Equals(Field(r, "interfaces"), template.Interface, StringComparison.Ordinal)
                && string.Equals(
                    NormalizeCidr(ReadNetworksField(r)),
                    NormalizeCidr(template.NetworkCidr),
                    StringComparison.Ordinal))
            .ToList();

        if (matches.Count > 1)
        {
            throw new OspfBackboneMutationGuardException(
                $"Ambiguous backhaul template match for '{template.Interface}' {template.NetworkCidr} "
                + $"(count={matches.Count}); fail-closed.");
        }

        ITikReSentence? live = matches.Count == 1 ? matches[0] : null;
        if (live is null)
        {
            string expectedAreas = plan is null
                ? template.AreaName
                : string.Join("|", EnumerateAcceptableBackboneAreaNames(plan, template));
            string observed = string.Join(
                "; ",
                rows.Select(static r =>
                    $"id={Field(r, ".id") ?? "<none>"} area={Field(r, "area") ?? "<none>"} "
                    + $"if={Field(r, "interfaces") ?? "<none>"} "
                    + $"net={ReadNetworksField(r) ?? "<none>"} "
                    + $"disabled={Field(r, "disabled") ?? "<omit>"}"));
            throw new OspfBackboneMutationGuardException(
                $"Backhaul template '{template.Interface}' {template.NetworkCidr} missing after mutation. "
                + $"Expected area in [{expectedAreas}]. Observed templates: {(observed.Length == 0 ? "<none>" : observed)}");
        }

        if (IsFlagPresent(Field(live, "passive")))
        {
            throw new OspfBackboneMutationGuardException(
                $"Backbone safety failure: backhaul .id={Field(live, ".id")} is passive after ensure (RouterOS flag).");
        }

        OspfAdminState adminState = OspfInventoryEligibility.ParseAdminState(Field(live, "disabled"));
        if (adminState != OspfAdminState.Enabled)
        {
            throw new OspfBackboneMutationGuardException(
                adminState == OspfAdminState.Unknown
                    ? $"Backbone safety failure: backhaul .id={Field(live, ".id")} has unknown/malformed disabled state after ensure."
                    : $"Backbone safety failure: backhaul .id={Field(live, ".id")} is disabled after ensure.");
        }

        if (requireCostMatch
            && !string.Equals(
                Field(live, "cost"),
                template.Cost.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
        {
            throw new OspfBackboneMutationGuardException(
                $"Backbone safety failure: backhaul cost is '{Field(live, "cost")}', expected {template.Cost}.");
        }
    }

    /// <summary>
    /// Exact area match, or — when a plan is supplied — any acceptable backbone area name for a
    /// backbone-role backhaul (live remapped name and/or <see cref="OspfMigrationPlan.TargetBackboneAreaName"/>).
    /// </summary>
    private static bool MatchesBackhaulArea(
        string? liveArea,
        OspfPlanBackhaulTemplate template,
        OspfMigrationPlan? plan)
    {
        if (string.Equals(liveArea, template.AreaName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (plan is null || string.IsNullOrWhiteSpace(liveArea))
        {
            return false;
        }

        if (!IsBackboneRoleBackhaul(plan, template))
        {
            return false;
        }

        foreach (string acceptable in EnumerateAcceptableBackboneAreaNames(plan, template))
        {
            if (string.Equals(liveArea, acceptable, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the planned backhaul is bound to the backbone role (live or logical name).
    /// </summary>
    private static bool IsBackboneRoleBackhaul(
        OspfMigrationPlan plan,
        OspfPlanBackhaulTemplate template)
    {
        if (plan.Areas.Any(a =>
                a.IsBackbone
                && string.Equals(a.Name, template.AreaName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string target = string.IsNullOrWhiteSpace(plan.TargetBackboneAreaName)
            ? OspfFleetNaming.Ros7BackboneAreaName
            : plan.TargetBackboneAreaName;
        if (string.Equals(template.AreaName, target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Unmapped ROS6 logical capture name.
        return string.Equals(template.AreaName, "backbone", StringComparison.OrdinalIgnoreCase)
               && plan.Areas.Any(static a => a.IsBackbone);
    }

    /// <summary>
    /// Acceptable live area names for a backbone backhaul: the template's own area, the
    /// fleet target (<c>backbone-v2</c>), and any <see cref="OspfPlanArea.IsBackbone"/> name
    /// already remapped onto the plan (often still <c>backbone</c> before a rename).
    /// </summary>
    private static IEnumerable<string> EnumerateAcceptableBackboneAreaNames(
        OspfMigrationPlan plan,
        OspfPlanBackhaulTemplate template)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(template.AreaName))
        {
            names.Add(template.AreaName);
        }

        string target = string.IsNullOrWhiteSpace(plan.TargetBackboneAreaName)
            ? OspfFleetNaming.Ros7BackboneAreaName
            : plan.TargetBackboneAreaName;
        names.Add(target);

        foreach (OspfPlanArea area in plan.Areas.Where(static a => a.IsBackbone))
        {
            if (!string.IsNullOrWhiteSpace(area.Name))
            {
                names.Add(area.Name);
            }
        }

        return names;
    }

    /// <summary>Throws <see cref="OspfBackboneMutationGuardException"/> when the row matches a protected active backhaul (same interface and normalised network), preventing a site or cleanup operation from touching the backbone.</summary>
    private static void ForbidProtectedBackhaulMutation(
        string id,
        ITikReSentence row,
        IReadOnlyList<OspfPlanBackhaulTemplate> protectedBackhauls,
        string operation)
    {
        foreach (OspfPlanBackhaulTemplate bh in protectedBackhauls)
        {
            if (string.Equals(Field(row, "interfaces"), bh.Interface, StringComparison.Ordinal)
                && string.Equals(NormalizeCidr(Field(row, "networks")), NormalizeCidr(bh.NetworkCidr),
                    StringComparison.Ordinal))
            {
                throw new OspfBackboneMutationGuardException(
                    $"Refusing {operation} on .id={id}: matches protected active backhaul '{bh.Interface}' {bh.NetworkCidr}.");
            }
        }
    }

    /// <summary>Re-reads the interface-templates and asserts exactly one matches the planned loopback and that it has the planned area, interface and network, is passive, enabled and not point-to-point. The preceding add/set response is deliberately not trusted.</summary>
    private async Task AssertLoopbackTemplateStateAsync(
        ITikConnection connection,
        OspfPlanLoopbackTemplate template,
        CancellationToken cancellationToken)
    {
        // Independent print — never treat the preceding add/set response as proof.
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/interface-template/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        List<ITikReSentence> matches = rows
            .Where(r => MatchesLoopbackTemplateRow(r, template))
            .ToList();

        if (matches.Count == 0)
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template assertion failed: no template for area='{template.AreaName}' "
                + $"interfaces='{template.Interface}' networks='{template.NetworkCidr}'.");
        }

        if (matches.Count > 1)
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template assertion failed: {matches.Count} templates match "
                + $"area='{template.AreaName}' interfaces='{template.Interface}' networks='{template.NetworkCidr}'.");
        }

        ITikReSentence live = matches[0];
        string? liveId = Field(live, ".id");
        if (string.IsNullOrWhiteSpace(liveId))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template '{template.NetworkCidr}' matching row has no .id after ensure.");
        }

        if (!string.Equals(Field(live, "area"), template.AreaName, StringComparison.OrdinalIgnoreCase))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template .id={liveId} area='{Field(live, "area")}' expected '{template.AreaName}'.");
        }

        if (!string.Equals(
                Field(live, "interfaces") ?? string.Empty,
                template.Interface ?? string.Empty,
                StringComparison.Ordinal))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template .id={liveId} interfaces='{Field(live, "interfaces")}' "
                + $"expected '{template.Interface}'.");
        }

        if (!string.Equals(
                NormalizeCidr(Field(live, "networks")),
                NormalizeCidr(template.NetworkCidr),
                StringComparison.Ordinal))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template .id={liveId} networks='{Field(live, "networks")}' "
                + $"expected '{template.NetworkCidr}'.");
        }

        if (!IsFlagPresent(Field(live, "passive")) && !IsTruthy(Field(live, "passive")))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template .id={liveId} networks='{template.NetworkCidr}' is not passive after ensure.");
        }

        string? type = Field(live, "type");
        if (!string.IsNullOrWhiteSpace(type)
            && (type.Equals("ptp", StringComparison.OrdinalIgnoreCase)
                || type.Equals("point-to-point", StringComparison.OrdinalIgnoreCase)))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template .id={liveId} networks='{template.NetworkCidr}' still has explicit PTP type '{type}' after ensure.");
        }

        if (IsTruthy(Field(live, "disabled")))
        {
            throw new OspfBackboneMutationGuardException(
                $"Loopback template .id={liveId} networks='{template.NetworkCidr}' is disabled after ensure.");
        }
    }

    /// <summary>Returns true when the row matches the planned loopback on area (case-insensitive), normalised network and interface (null and empty are equivalent).</summary>
    private static bool MatchesLoopbackTemplateRow(ITikReSentence row, OspfPlanLoopbackTemplate template) =>
        string.Equals(Field(row, "area"), template.AreaName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(
            NormalizeCidr(Field(row, "networks")),
            NormalizeCidr(template.NetworkCidr),
            StringComparison.Ordinal)
        && string.Equals(
            Field(row, "interfaces") ?? string.Empty,
            template.Interface ?? string.Empty,
            StringComparison.Ordinal);

    /// <summary>Finds the most specific route covering the management host from <c>/ip/route</c>, preferring active routes and then the longest prefix. Returns <see cref="ManagementRouteObservation.None"/> when the host is not a valid IPv4 address or no route covers it.</summary>
    private async Task<ManagementRouteObservation> ObserveManagementRouteAsync(
        ITikConnection connection,
        string managementHost,
        CancellationToken cancellationToken)
    {
        if (!System.Net.IPAddress.TryParse(managementHost, out System.Net.IPAddress? hostIp)
            || hostIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            logger.LogWarning(
                "Management host '{Host}' is not a parseable IPv4 address; skipping route observation",
                managementHost);
            return ManagementRouteObservation.None;
        }

        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/ip/route/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);

        ManagementRouteObservation? best = null;
        int bestPrefix = -1;
        foreach (ITikReSentence row in rows)
        {
            string? dst = Field(row, "dst-address");
            if (string.IsNullOrWhiteSpace(dst) || !TryParseCidr(dst, out uint network, out int prefix))
            {
                continue;
            }

            if (!Ipv4HostInPrefix(hostIp, network, prefix))
            {
                continue;
            }

            // RouterOS route print: active=true/yes means selected. Empty/absent is not active.
            string? activeRaw = Field(row, "active");
            bool active = string.Equals(activeRaw, "true", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(activeRaw, "yes", StringComparison.OrdinalIgnoreCase);

            // Prefer active routes; among equals, prefer longest prefix.
            if (best is { } current)
            {
                if (current.Active && !active)
                {
                    continue;
                }

                if (current.Active == active && prefix < bestPrefix)
                {
                    continue;
                }
            }

            string? gateway = Field(row, "gateway");
            string? immediate = Field(row, "immediate-gw") ?? gateway;
            best = new ManagementRouteObservation(
                Observed: true,
                Active: active,
                DstAddress: dst,
                Gateway: gateway,
                ImmediateGw: immediate,
                OutgoingInterface: ExtractOutgoingInterface(immediate) ?? ExtractOutgoingInterface(gateway));
            bestPrefix = prefix;
        }

        return best ?? ManagementRouteObservation.None;
    }

    /// <summary>Returns true when the observed management route's gateway, immediate gateway or outgoing interface refers to the backbone interface or the backbone neighbour address, meaning the management path would be lost if the backbone were disturbed.</summary>
    private static bool RouteDependsOnBackbone(
        ManagementRouteObservation route,
        string? backboneInterface,
        string? neighbourAddress)
    {
        if (!route.Observed)
        {
            return false;
        }

        string haystack = $"{route.Gateway}|{route.ImmediateGw}|{route.OutgoingInterface}";
        if (!string.IsNullOrWhiteSpace(backboneInterface)
            && haystack.Contains(backboneInterface, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(neighbourAddress)
            && haystack.Contains(neighbourAddress, StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>Extracts the outgoing interface from a RouterOS gateway value: the part after <c>%</c> (for example <c>10.0.0.1%ether1</c>), the value itself when it is a bare interface name, or null for a plain IP address or blank input.</summary>
    private static string? ExtractOutgoingInterface(string? gateway)
    {
        if (string.IsNullOrWhiteSpace(gateway))
        {
            return null;
        }

        // RouterOS forms: "10.16.248.77%eth-01_BH01.Tommy-Shylock" or bare interface name.
        int pct = gateway.IndexOf('%');
        if (pct >= 0 && pct < gateway.Length - 1)
        {
            return gateway[(pct + 1)..];
        }

        if (gateway.Contains('.', StringComparison.Ordinal) && System.Net.IPAddress.TryParse(gateway, out _))
        {
            return null;
        }

        return gateway;
    }

    /// <summary>Parses an IPv4 CIDR into a network address and prefix length. Returns false for non-IPv4 input, a missing or invalid prefix, or a prefix outside 0-32.</summary>
    private static bool TryParseCidr(string cidr, out uint network, out int prefix)
    {
        network = 0;
        prefix = -1;
        string[] parts = cidr.Split('/');
        if (parts.Length != 2
            || !System.Net.IPAddress.TryParse(parts[0], out System.Net.IPAddress? net)
            || net.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(parts[1], out prefix)
            || prefix is < 0 or > 32)
        {
            return false;
        }

        byte[] b = net.GetAddressBytes();
        network = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        return true;
    }

    /// <summary>Returns true when the IPv4 host lies inside the given network and prefix length; non-IPv4 hosts never match.</summary>
    private static bool Ipv4HostInPrefix(System.Net.IPAddress host, uint network, int prefix)
    {
        byte[] b = host.GetAddressBytes();
        if (b.Length != 4)
        {
            return false;
        }

        uint h = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return (h & mask) == (network & mask);
    }

    /// <summary>
    /// Observed <c>/ip/route</c> fields for the management destination used in backbone safety checks.
    /// </summary>
    /// <param name="Observed">True when a covering route row was found.</param>
    /// <param name="Active">True when the observed route is active.</param>
    /// <param name="DstAddress">Destination address/prefix from the route row.</param>
    /// <param name="Gateway">Gateway from the route row.</param>
    /// <param name="ImmediateGw">Immediate gateway when present.</param>
    /// <param name="OutgoingInterface">Outgoing interface when present.</param>
    private readonly record struct ManagementRouteObservation(
        bool Observed,
        bool Active,
        string? DstAddress,
        string? Gateway,
        string? ImmediateGw,
        string? OutgoingInterface)
    {
        /// <summary>Empty observation when no covering management route was found.</summary>
        public static ManagementRouteObservation None { get; } = new(false, false, null, null, null, null);
    }

    /// <summary>
    /// Enables a RouterOS flag property (<c>()</c> datatype) via empty value. Never use yes/no for flags
    /// such as <c>passive</c> on OSPF interface-templates — <c>passive=no</c> still enables the flag.
    /// </summary>
    private static void SetFlagEnabled(ITikCommand command, string flagName) =>
        command.AddParameter(flagName, string.Empty);

    /// <summary>Returns true when the RouterOS field is present (even if empty), which on ROS print output means the flag is set.</summary>
    private static bool IsFlagPresent(string? value) =>
        value is not null; // presence including empty string means the flag is set/true on ROS print

    /// <summary>Removes a RouterOS row by <c>.id</c> using the given remove command; does nothing when the id is null or blank.</summary>
    private static async Task RemoveByIdAsync(
        ITikConnection connection,
        string removeCommand,
        string? id,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        ITikCommand remove = connection.CreateCommand(removeCommand);
        remove.AddParameter(".id", id);
        await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns the <c>.id</c> of the OSPF instance with the given name (case-insensitive), or null when not found.</summary>
    private async Task<string?> FindInstanceIdAsync(
        ITikConnection connection,
        string instanceName,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand("/routing/ospf/instance/print")
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        return Field(
            rows.FirstOrDefault(r =>
                string.Equals(Field(r, "name"), instanceName, StringComparison.OrdinalIgnoreCase)),
            ".id");
    }

    /// <summary>
    /// Reads and parses the RouterOS version from <c>/system/resource/print</c>.
    /// </summary>
    /// <param name="connection">Open RouterOS connection.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The parsed version.</returns>
    /// <exception cref="InvalidOperationException">The command failed or the version text could not be parsed; routing-filter operations are refused.</exception>
    private async Task<RouterOsVersion> ReadRouterOsVersionOrThrowAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> rows;
        try
        {
            rows = await connection
                .CreateCommand("/system/resource/print")
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Unable to read RouterOS version from /system/resource/print; refusing routing-filter operations.",
                ex);
        }

        string? versionText = Field(rows.FirstOrDefault(), "version");
        if (!RouterOsVersion.TryParse(versionText, out RouterOsVersion version))
        {
            throw new InvalidOperationException(
                $"Unable to parse RouterOS version '{versionText}' from /system/resource/print; refusing routing-filter operations.");
        }

        return version;
    }

    /// <summary>Reads the RouterOS 6 routing-filter inventory.</summary>
    private static async Task<List<OspfRoutingFilterRow>> ReadV6RoutingFilterInventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken) =>
        await PrintMappedAsync(
                connection,
                OspfRoutingFilterMenus.V6FilterPrint,
                MapRoutingFilterRow,
                cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Reads the RouterOS 7 routing-filter inventory: the rule menu is required and any failure propagates, while an absent select-rule menu is treated as empty. Both lists are combined.</summary>
    private async Task<List<OspfRoutingFilterRow>> ReadV7RoutingFilterInventoryAsync(
        ITikConnection connection,
        CancellationToken cancellationToken)
    {
        // Required menu — any failure fails closed (including "no such command").
        List<OspfRoutingFilterRow> rules = await PrintMappedAsync(
                connection,
                OspfRoutingFilterMenus.V7FilterRulePrint,
                MapRoutingFilterRow,
                cancellationToken)
            .ConfigureAwait(false);

        List<OspfRoutingFilterRow> selectRules;
        try
        {
            selectRules = await PrintMappedAsync(
                    connection,
                    OspfRoutingFilterMenus.V7FilterSelectRulePrint,
                    MapRoutingFilterRow,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsAbsentMenuException(ex))
        {
            logger.LogInformation(
                "RouterOS v7 menu {Path} absent or unsupported; treating select-rule inventory as empty",
                OspfRoutingFilterMenus.V7FilterSelectRulePrint);
            selectRules = [];
        }

        List<OspfRoutingFilterRow> combined = new(rules.Count + selectRules.Count);
        combined.AddRange(rules);
        combined.AddRange(selectRules);
        return combined;
    }

    /// <summary>
    /// Removes every row returned by a print command, skipping rows without an <c>.id</c>.
    /// </summary>
    /// <param name="connection">Open RouterOS connection.</param>
    /// <param name="printCommand">Command that lists the rows.</param>
    /// <param name="removeCommand">Command that removes a row by <c>.id</c>.</param>
    /// <param name="requiredMenu">When true any inventory failure aborts with an exception; when false an absent or unsupported menu is skipped.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The inventory of a required menu could not be read.</exception>
    private async Task RemoveAllRowsByIdAsync(
        ITikConnection connection,
        string printCommand,
        string removeCommand,
        bool requiredMenu,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> rows;
        try
        {
            rows = await connection
                .CreateCommand(printCommand)
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!requiredMenu && IsAbsentMenuException(ex))
        {
            logger.LogInformation(
                "Optional routing-filter menu {Path} absent or unsupported; skipping removal",
                printCommand);
            return;
        }
        catch (Exception ex) when (requiredMenu)
        {
            throw new InvalidOperationException(
                $"Required routing-filter inventory '{printCommand}' failed; refusing cleanup.",
                ex);
        }

        foreach (ITikReSentence row in rows)
        {
            string? id = Field(row, ".id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            ITikCommand remove = connection.CreateCommand(removeCommand);
            remove.AddParameter(".id", id);
            await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Maps a routing-filter row to an inventory row; the name falls back through <c>chain</c>, <c>name</c>, <c>rule</c> and <c>.id</c>.</summary>
    private static OspfRoutingFilterRow MapRoutingFilterRow(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new()
        {
            Id = Field(row, ".id"),
            Name = Field(row, "chain")
                   ?? Field(row, "name")
                   ?? Field(row, "rule")
                   ?? Field(row, ".id"),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>
    /// Runs a RouterOS print command and maps each returned row.
    /// </summary>
    /// <typeparam name="T">
    /// Domain row type produced by <paramref name="map"/> for each RouterOS reply sentence
    /// (for example an OSPF instance, area or interface-template row).
    /// </typeparam>
    /// <param name="connection">Open RouterOS connection.</param>
    /// <param name="printCommand">Print command to execute.</param>
    /// <param name="map">Maps a RouterOS sentence to <typeparamref name="T"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The mapped rows in router order.</returns>
    private static async Task<List<T>> PrintMappedAsync<T>(
        ITikConnection connection,
        string printCommand,
        Func<ITikReSentence, T> map,
        CancellationToken cancellationToken)
    {
        IEnumerable<ITikReSentence> rows = await connection
            .CreateCommand(printCommand)
            .ExecuteListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(map).ToList();
    }

    /// <summary>
    /// Captures one required OSPF inventory collection, failing closed on query or parse errors
    /// so callers never treat a failed read as an empty successful inventory.
    /// </summary>
    private static async Task<List<T>> CaptureRequiredCollectionAsync<T>(
        ITikConnection connection,
        string collectionName,
        string printCommand,
        Func<ITikReSentence, T> map,
        CancellationToken cancellationToken)
    {
        try
        {
            IEnumerable<ITikReSentence> rows = await connection
                .CreateCommand(printCommand)
                .ExecuteListAsync(cancellationToken)
                .ConfigureAwait(false);
            List<T> mapped = [];
            foreach (ITikReSentence row in rows)
            {
                mapped.Add(map(row));
            }

            return mapped;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"OSPF {collectionName} inventory capture failed ({printCommand}); "
                + "incomplete inventory cannot prove OSPFv3 removal.",
                ex);
        }
    }

    /// <summary>Maps an OSPF instance row. Redistribution properties are collected when present, and the in/out filter fall back across the ROS7 chain and select property names.</summary>
    private static OspfInstanceRow MapInstance(ITikReSentence row)
    {
        var redistribute = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in new[]
                 {
                     "redistribute", "redistribute-static", "redistribute-connected", "redistribute-other",
                 })
        {
            string? value = Field(row, key);
            if (value is not null)
            {
                redistribute[key] = value;
            }
        }

        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new OspfInstanceRow
        {
            Id = Field(row, ".id"),
            Name = Field(row, "name"),
            RouterId = Field(row, "router-id"),
            Version = Field(row, "version"),
            IsDefault = IsTruthy(Field(row, "default")),
            RedistributeProperties = redistribute,
            Disabled = disabled,
            AdminState = admin,
            InFilter = NullIfWhiteSpace(Field(row, "in-filter"))
                       ?? NullIfWhiteSpace(Field(row, "in-filter-chain")),
            // ROS7 outbound filters are out-filter-chain / out-filter-select (not ambiguous "out-filter").
            OutFilter = NullIfWhiteSpace(Field(row, "out-filter-chain"))
                        ?? NullIfWhiteSpace(Field(row, "out-filter-select"))
                        ?? NullIfWhiteSpace(Field(row, "out-filter")),
        };
    }

    /// <summary>Maps a v6 OSPF network statement including admin disabled state.</summary>
    private static OspfNetworkRow MapNetwork(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new OspfNetworkRow
        {
            Id = Field(row, ".id"),
            Area = Field(row, "area"),
            Network = Field(row, "network"),
            Comment = Field(row, "comment"),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>Maps a v6 OSPF interface row including admin disabled state.</summary>
    private static OspfInterfaceRow MapInterfaceV6(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new OspfInterfaceRow
        {
            Id = Field(row, ".id"),
            Interface = Field(row, "interface"),
            NetworkType = Field(row, "network-type"),
            Cost = Field(row, "cost"),
            Passive = IsTruthy(Field(row, "passive")),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>Maps a v7 OSPF interface-template including admin disabled state.</summary>
    private static OspfInterfaceTemplateRow MapInterfaceTemplate(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new OspfInterfaceTemplateRow
        {
            Id = Field(row, ".id"),
            Area = Field(row, "area"),
            Interfaces = Field(row, "interfaces"),
            Networks = Field(row, "networks") ?? Field(row, "network"),
            Type = Field(row, "type"),
            Cost = Field(row, "cost"),
            // Match cleanup inventory mapping: ROS flag properties may print as present/empty.
            Passive = IsFlagPresent(Field(row, "passive")) || IsTruthy(Field(row, "passive")),
            Disabled = disabled,
            AdminState = admin,
            Comment = Field(row, "comment"),
            Auth = Field(row, "auth"),
            AuthId = Field(row, "auth-id"),
            AuthKey = Field(row, "auth-key"),
            AuthenticationKey = Field(row, "authentication-key"),
            Priority = Field(row, "priority"),
            UseBfd = Field(row, "use-bfd"),
            HelloInterval = Field(row, "hello-interval"),
            DeadInterval = Field(row, "dead-interval"),
            RetransmitInterval = Field(row, "retransmit-interval"),
            TransmitDelay = Field(row, "transmit-delay"),
            InstanceId = Field(row, "instance-id"),
            PrefixList = Field(row, "prefix-list"),
            VlinkNeighborId = Field(row, "vlink-neighbor-id"),
            VlinkTransitArea = Field(row, "vlink-transit-area"),
        };
    }

    /// <summary>Maps an <c>/ip/address</c> row including admin disabled state.</summary>
    private static OspfIpAddressRow MapIpAddress(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new OspfIpAddressRow
        {
            Id = Field(row, ".id"),
            Address = Field(row, "address"),
            Network = Field(row, "network"),
            Interface = Field(row, "interface"),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>Trims the value, mapping null or whitespace to null.</summary>
    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Maps a RouterOS 6 OSPF area row, including <c>inject-summary-lsas</c>.</summary>
    private static OspfAreaRow MapAreaV6(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new()
        {
            Id = Field(row, ".id"),
            Name = Field(row, "name"),
            AreaId = Field(row, "area-id"),
            Instance = Field(row, "instance"),
            Type = Field(row, "type"),
            DefaultCost = Field(row, "default-cost"),
            InjectSummaryLsas = Field(row, "inject-summary-lsas"),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>Maps a RouterOS 7 OSPF area row, including the <c>no-summaries</c> flag.</summary>
    private static OspfAreaRow MapAreaV7(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new()
        {
            Id = Field(row, ".id"),
            Name = Field(row, "name"),
            AreaId = Field(row, "area-id"),
            Instance = Field(row, "instance"),
            Type = Field(row, "type"),
            DefaultCost = Field(row, "default-cost"),
            NoSummaries = IsTruthy(Field(row, "no-summaries")),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>Maps an OSPF area-range row. <c>advertise</c> stays null when RouterOS did not report it.</summary>
    private static OspfAreaRangeRow MapRange(ITikReSentence row)
    {
        (bool disabled, OspfAdminState admin) = OspfInventoryEligibility.FromRaw(Field(row, "disabled"));
        return new()
        {
            Id = Field(row, ".id"),
            Area = Field(row, "area"),
            Range = ReadAreaRangePrefix(row),
            Comment = Field(row, "comment"),
            Advertise = Field(row, "advertise") is null ? null : IsTruthy(Field(row, "advertise")),
            Disabled = disabled,
            AdminState = admin,
        };
    }

    /// <summary>ROS7 prints <c>prefix</c>; legacy/v6 export used <c>range</c>.</summary>
    private static string? ReadAreaRangePrefix(ITikReSentence row) =>
        Field(row, "prefix") ?? Field(row, "range");

    /// <summary>
    /// Inventory mapping accepts either <c>networks</c> or legacy <c>network</c>; assert must too.
    /// </summary>
    private static string? ReadNetworksField(ITikReSentence row) =>
        Field(row, "networks") ?? Field(row, "network");

    /// <summary>Reads a field from a RouterOS sentence, returning null when the row or field is absent.</summary>
    private static string? Field(ITikReSentence? row, string name) =>
        row?.GetResponseFieldOrDefault(name, null);

    /// <summary>
    /// RouterOS yes/no and flag-style truthiness. Empty string means flag present (true) for properties
    /// such as <c>passive</c> on interface-templates.
    /// </summary>
    private static bool IsTruthy(string? value) =>
        value is not null
        && (value.Length == 0
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value == "1");

    /// <summary>Reads a value from a row dictionary, returning null when the dictionary or key is missing.</summary>
    private static string? GetDict(Dictionary<string, string>? row, string key) =>
        row is not null && row.TryGetValue(key, out string? value) ? value : null;

    /// <summary>Normalises a value to canonical CIDR form; unparseable input is returned trimmed (or empty when null).</summary>
    private static string NormalizeCidr(string? value)
    {
        if (OspfIpPrefix.TryParse(value, out OspfIpPrefix prefix))
        {
            return prefix.ToCidrString();
        }

        return value?.Trim() ?? string.Empty;
    }

    /// <summary>
    /// Positive identification of an absent/unsupported RouterOS menu or command path only.
    /// Permission, timeout, connection, and generic API failures must not match.
    /// </summary>
    private static bool IsAbsentMenuException(Exception ex)
    {
        string message = ex.Message ?? string.Empty;
        return message.Contains("no such command", StringComparison.OrdinalIgnoreCase)
               || message.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
               || message.Contains("bad command name", StringComparison.OrdinalIgnoreCase)
               || message.Contains("no such command prefix", StringComparison.OrdinalIgnoreCase);
    }
}
