// -----------------------------------------------------------------------------
// File: OspfValidationFailureCodes.cs
//
// Description:
// Maps OSPF migration-plan validation messages to short, stable failure codes
// (for example NoLoopback, NoBackbone, MultipleFullNeighbours) so operators can
// group plan failures by cause in CSV results and pre-flight reports without
// parsing free text. Unrecognised messages map to Other.
//
// -----------------------------------------------------------------------------

namespace MikrotikWorker.Upgrade.Ospf;

/// <summary>
/// Maps OSPF plan validation messages to stable failure codes.
/// </summary>
internal static class OspfValidationFailureCodes
{
    /// <summary>Code for messages that match no known rule.</summary>
    public const string Other = "Other";

    /// <summary>
    /// Ordered rules: first match wins per message. Fragments are matched case-insensitively against the
    /// planner/safety messages and must stay in step with their wording.
    /// </summary>
    private static readonly (string Code, string[] Fragments)[] Rules =
    [
        ("NoOspfInstance", ["OSPF instance is missing", "No OSPFv2 instance is present", "No live OSPFv2 instance"]),
        ("MultipleOspfInstances", ["Multiple OSPFv2 instances", "Multiple live OSPFv2 instances"]),
        ("MultipleBackbones", ["Multiple backbone areas"]),
        ("NoBackbone", ["Backbone area (area-id 0.0.0.0) is missing", "Plan has no backbone area"]),
        ("NoIdentity", ["identity name is missing"]),
        ("NoLoopback", ["Loopback interface is missing", "Loopback /32 Router ID derivation failed", "No backbone loopback /32"]),
        ("NoOspfNetworks", ["No OSPF network statements", "No OSPF interface-templates"]),
        ("MultipleFullNeighbours", ["Multiple Full-neighbour"]),
        ("NeighbourOnSiteArea", ["is claimed by an active site-area template"]),
        ("NoBackhaul", ["No valid active backbone backhaul"]),
        ("BackhaulMismatch",
        [
            "does not map to exactly one active PTP interface",
            "has no matching backbone network classification",
            "could not be correlated to a local address",
            "cannot be classified as a backhaul",
            "also covers address on unrelated interface",
            "Active backhaul",
        ]),
        ("SiteAreaMismatch", ["Site area", "site area is missing", "Site matcher"]),
        ("InvalidConfig", ["references unknown area", "is invalid", "cannot be parsed safely"]),
    ];

    /// <summary>
    /// Returns the distinct failure codes for <paramref name="errors"/>, in first-seen order.
    /// </summary>
    public static IReadOnlyList<string> Classify(IEnumerable<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        List<string> codes = [];
        foreach (string error in errors)
        {
            string code = ClassifyOne(error);
            if (!codes.Contains(code, StringComparer.Ordinal))
            {
                codes.Add(code);
            }
        }

        return codes;
    }

    /// <summary>Returns the code for a single message, or <see cref="Other"/>.</summary>
    public static string ClassifyOne(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return Other;
        }

        foreach ((string code, string[] fragments) in Rules)
        {
            if (fragments.Any(f => error.Contains(f, StringComparison.OrdinalIgnoreCase)))
            {
                return code;
            }
        }

        return Other;
    }
}
