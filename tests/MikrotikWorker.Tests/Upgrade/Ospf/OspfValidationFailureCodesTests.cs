// -----------------------------------------------------------------------------
// File: OspfValidationFailureCodesTests.cs
//
// Description:
// Tests mapping of OSPF plan validation messages to stable failure codes.
//
// -----------------------------------------------------------------------------

using MikrotikWorker.Upgrade.Ospf;

namespace MikrotikWorker.Tests.Upgrade.Ospf;

/// <summary>
/// Tests for <see cref="OspfValidationFailureCodes"/>.
/// </summary>
public sealed class OspfValidationFailureCodesTests
{
    /// <summary>
    /// Scenario: real planner/safety messages observed in production logs.
    /// Expected: each maps to its stable code.
    /// </summary>
    [Theory]
    [InlineData("OSPF instance is missing; empty OSPF configuration is a serious configuration error.", "NoOspfInstance")]
    [InlineData("Backbone area (area-id 0.0.0.0) is missing.", "NoBackbone")]
    [InlineData("Plan has no backbone area; active backhaul cannot be validated.", "NoBackbone")]
    [InlineData("Loopback interface is missing: no IPv4 address is assigned to a supported Loopback interface ('lo', 'Loopback', or 'Loopback-OSPF').", "NoLoopback")]
    [InlineData("No backbone loopback /32 advertisement could be classified.", "NoLoopback")]
    [InlineData("No OSPF network statements (or v7 templates) were found; configuration is incomplete.", "NoOspfNetworks")]
    [InlineData("No OSPF interface-templates were found on RouterOS 7; cannot establish topology.", "NoOspfNetworks")]
    [InlineData("No valid active backbone backhaul could be classified from PTP templates/interfaces or Full neighbour evidence.", "NoBackhaul")]
    [InlineData("Backbone network '10.9.0.0/30' does not map to exactly one active PTP interface (matches=0).", "BackhaulMismatch")]
    [InlineData("Active PTP OSPF interface 'ether2' has no matching backbone network classification.", "BackhaulMismatch")]
    [InlineData("Multiple Full-neighbour backbone adjacency candidates were observed (ether1, ether2).", "MultipleFullNeighbours")]
    [InlineData("Multiple OSPFv2 instances present; cannot select the owning instance unambiguously.", "MultipleOspfInstances")]
    [InlineData("OSPF network '10.0.0.0/33' references unknown area 'x'.", "InvalidConfig")]
    [InlineData("Something entirely new.", "Other")]
    public void ClassifyOne_MapsKnownMessages(string message, string expected)
    {
        Assert.Equal(expected, OspfValidationFailureCodes.ClassifyOne(message));
    }

    /// <summary>
    /// Scenario: several messages, two sharing a code.
    /// Expected: distinct codes in first-seen order.
    /// </summary>
    [Fact]
    public void Classify_ReturnsDistinctCodesInOrder()
    {
        IReadOnlyList<string> codes = OspfValidationFailureCodes.Classify(
        [
            "Backbone area (area-id 0.0.0.0) is missing.",
            "Loopback interface is missing: no IPv4 address.",
            "Plan has no backbone area; active backhaul cannot be validated.",
        ]);

        Assert.Equal(["NoBackbone", "NoLoopback"], codes);
    }
}
