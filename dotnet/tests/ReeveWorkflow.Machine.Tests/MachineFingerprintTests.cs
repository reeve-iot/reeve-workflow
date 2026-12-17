using AwesomeAssertions;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class MachineFingerprintTests
{
    private const string Digest = "digest";

    private static string Of(ChainOptions? options = null, bool extraOutput = false) =>
        Compile(Chain(options), ShapeCatalogue(extraOutput), digest: Digest).Lower().Fingerprint;

    [Fact]
    public void The_fingerprint_is_lowercase_sha256_hex()
    {
        Of().Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Mappings_and_configuration_declared_in_another_order_on_a_linear_chain_have_the_same_fingerprint()
    {
        Of(new ChainOptions { ReverseDeclarations = true }).Should().Be(Of());
    }

    [Theory]
    [InlineData("Literal")]
    [InlineData("Wire")]
    [InlineData("Expression")]
    public void A_changed_definition_changes_the_fingerprint_whatever_its_digest(string changed)
    {
        var options = changed switch
        {
            "Literal" => new ChainOptions { Literal = "y" },
            "Wire" => new ChainOptions { WireFromA = "Extra" },
            _ => new ChainOptions { Expression = "expr:${previous.a.Extra}" },
        };

        Of(options).Should().NotBe(Of());
    }

    [Fact]
    public void A_changed_block_shape_changes_the_fingerprint()
    {
        Of(extraOutput: true).Should().NotBe(Of());
    }

    [Fact]
    public void A_changed_dependency_hash_changes_the_fingerprint()
    {
        var fixture = Compile(Chain(), digest: Digest);

        var changed = MachineLowering.Lower(
            fixture.Program, new MachineProgramVersion(fixture.WorkflowId, fixture.Verdict.WorkflowVersionId, Digest, "another"));

        changed.Fingerprint.Should().NotBe(fixture.Lower().Fingerprint);
    }

    [Fact]
    public void A_changed_version_or_definition_digest_changes_the_fingerprint()
    {
        var fixture = Compile(Chain(), digest: Digest);
        var version = new MachineProgramVersion(fixture.WorkflowId, fixture.Verdict.WorkflowVersionId, Digest, fixture.Verdict.DependencyHash);

        var otherVersion = MachineLowering.Lower(fixture.Program, version with { VersionId = Guid.NewGuid() });
        var otherDigest = MachineLowering.Lower(fixture.Program, version with { DefinitionDigest = "other" });

        otherVersion.Fingerprint.Should().NotBe(fixture.Lower().Fingerprint);
        otherDigest.Fingerprint.Should().NotBe(fixture.Lower().Fingerprint);
    }

    [Fact]
    public void Liveness_alone_changes_the_fingerprint()
    {
        var program = Compile(Chain(), digest: Digest).Lower();
        var emptied = program.Liveness.Select(_ => new MachineLiveness([], [])).ToList();

        var same = new MachineProgram(program.Versions, program.Instructions, program.Liveness);
        var other = new MachineProgram(program.Versions, program.Instructions, emptied);

        same.Fingerprint.Should().Be(program.Fingerprint);
        other.Fingerprint.Should().NotBe(program.Fingerprint);
    }

    private sealed record Tag(string Name, double Rank);

    private sealed class Loop
    {
        public Loop? Self { get; set; }
    }

    private static string WithConfig(object value)
    {
        var fixture = Compile(Chain(), digest: Digest);
        var root = fixture.Program.Canvases[0];
        var tagged = root.Nodes.Single(n => n.NodeId == "b") with
        {
            Inputs = new Dictionary<string, object?> { ["Other"] = value },
        };
        var program = new ReeveWorkflow.Core.Compilation.WorkflowProgram(
            [root with { Nodes = [.. root.Nodes.Select(n => n.NodeId == "b" ? tagged : n)] }]);
        return MachineLowering.Lower(program, fixture.WorkflowId, fixture.Verdict).Fingerprint;
    }

    [Fact]
    public void A_configuration_value_of_a_host_type_is_fingerprinted_by_its_content()
    {
        WithConfig(new Tag("a", 1.5)).Should().Be(WithConfig(new Tag("a", 1.5)));
        WithConfig(new Tag("a", 1.5)).Should().NotBe(WithConfig(new Tag("a", 2.5)));
        WithConfig(7L).Should().NotBe(WithConfig(8L));
    }

    [Fact]
    public void A_host_type_value_is_fingerprinted_the_same_under_every_culture()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            var invariant = WithConfig(new Tag("a", 1.5));
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
            var polish = WithConfig(new Tag("a", 1.5));

            polish.Should().Be(invariant);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void A_value_the_serializer_refuses_is_refused_by_name()
    {
        var cyclic = new Loop();
        cyclic.Self = cyclic;

        var fingerprint = () => WithConfig(cyclic);

        fingerprint.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.ValueNotFingerprintable);
    }

    [Fact]
    public void A_version_without_a_digest_or_dependency_hash_is_refused()
    {
        var fixture = Compile(Chain());
        var version = new MachineProgramVersion(fixture.WorkflowId, fixture.Verdict.WorkflowVersionId, "d", "h");

        var noDigest = () => MachineLowering.Lower(fixture.Program, version with { DefinitionDigest = null! });
        var noHash = () => MachineLowering.Lower(fixture.Program, version with { DependencyHash = null! });

        noDigest.Should().Throw<ArgumentNullException>();
        noHash.Should().Throw<ArgumentNullException>();
    }
}
