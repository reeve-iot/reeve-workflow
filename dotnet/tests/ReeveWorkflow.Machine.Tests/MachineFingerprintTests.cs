using AwesomeAssertions;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class MachineFingerprintTests
{
    private const string Digest = "digest";

    private static string Of(ChainOptions? options = null, bool extraOutput = false) =>
        Compile(Chain(options), Blocks(extraOutput), digest: Digest).Lower().Fingerprint;

    [Fact]
    public void The_fingerprint_is_lowercase_sha256_hex()
    {
        Of().Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void The_same_definition_declared_in_another_order_has_the_same_fingerprint()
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

        var changed = MachineLowering.Lower(fixture.Program, new MachineProgramVersion(fixture.WorkflowId, fixture.Verdict.WorkflowVersionId, Digest), "another");

        changed.Fingerprint.Should().NotBe(fixture.Lower().Fingerprint);
    }

    [Fact]
    public void A_changed_version_or_definition_digest_changes_the_fingerprint()
    {
        var fixture = Compile(Chain(), digest: Digest);
        var hash = fixture.Verdict.DependencyHash;
        var version = new MachineProgramVersion(fixture.WorkflowId, fixture.Verdict.WorkflowVersionId, Digest);

        var otherVersion = MachineLowering.Lower(fixture.Program, version with { VersionId = Guid.NewGuid() }, hash);
        var otherDigest = MachineLowering.Lower(fixture.Program, version with { DefinitionDigest = "other" }, hash);

        otherVersion.Fingerprint.Should().NotBe(fixture.Lower().Fingerprint);
        otherDigest.Fingerprint.Should().NotBe(fixture.Lower().Fingerprint);
    }
}
