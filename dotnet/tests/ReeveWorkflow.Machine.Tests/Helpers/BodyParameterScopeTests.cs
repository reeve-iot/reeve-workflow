using ReeveWorkflow.Machine;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class BodyParameterScopeTests
{
    private static readonly CanvasSignature NoInputs = new([], []);

    [Fact]
    public void A_name_the_container_forwards_by_passthrough_but_did_not_receive_reads_null_in_the_body()
    {
        var read = Read(new Dictionary<string, object?>(), BodySignatures.WithPassthrough(NoInputs, ["Mode"]));

        read.Should().ContainKey("Mode").WhoseValue.Should().BeNull();
    }

    [Fact]
    public void A_name_the_body_was_handed_reads_as_handed()
    {
        var read = Read(
            new Dictionary<string, object?> { ["Mode"] = "away" }, BodySignatures.WithPassthrough(NoInputs, ["Mode"]));

        read!["Mode"].Should().Be("away");
    }

    [Fact]
    public void A_name_the_container_does_not_forward_stays_absent()
    {
        var read = Read(new Dictionary<string, object?>(), BodySignatures.WithPassthrough(NoInputs, []));

        read.Should().NotContainKey("Mode");
    }

    [Fact]
    public void An_unsupplied_optional_declared_body_input_reads_null_and_a_required_one_stays_absent()
    {
        var declared = new CanvasSignature(
            [new PortShape("Mode", PortValueType.String, false), new PortShape("Must", PortValueType.String, true)], []);

        var read = Read(new Dictionary<string, object?>(), declared);

        read.Should().ContainKey("Mode").WhoseValue.Should().BeNull();
        read.Should().NotContainKey("Must");
    }

    private static IReadOnlyDictionary<string, object?>? Read(Dictionary<string, object?> handed, CanvasSignature signature) =>
        MachineRunValues.ParameterScope(handed, signature);
}
