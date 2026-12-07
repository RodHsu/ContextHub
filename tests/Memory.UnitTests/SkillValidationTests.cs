using System.Text;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;

namespace Memory.UnitTests;

public sealed class SkillValidationTests
{
    [Fact]
    public void Portable_bundle_should_be_canonical_safe_and_self_testable()
    {
        var request = ValidRequest([
            File("SKILL.md", "---\nname: Incident helper\ndescription: Reviews bounded evidence\n---\n# Instructions"),
            File("references/policy.md", "Use least privilege."),
            File(".contexthub/self-test.json", "{\"requiredFiles\":[\"SKILL.md\",\"references/policy.md\"]}")
        ]);

        var result = PortableSkillBundleValidator.Validate(request);

        result.CanImport.Should().BeTrue();
        result.Validation.SelfTestExecuted.Should().BeTrue();
        result.Validation.SelfTestPassed.Should().BeTrue();
        result.Validation.SelfTestMode.Should().Be("Declarative");
        result.Validation.SandboxSelfTestExecuted.Should().BeFalse();
        result.Validation.SandboxSelfTestPassed.Should().BeFalse();
        result.ContentHash.Should().MatchRegex("^[a-f0-9]{64}$");
        PortableSkillBundleValidator.Validate(request).ContentHash.Should().Be(result.ContentHash);
    }

    [Theory]
    [InlineData("../secret.txt", "UnsafePath")]
    [InlineData("identity.pem", "ForbiddenSecretFile")]
    public void Portable_bundle_should_fail_closed_for_unsafe_supply_chain_content(string path, string expectedCode)
    {
        var result = PortableSkillBundleValidator.Validate(ValidRequest([
            File("SKILL.md", "---\nname: Safe\ndescription: Safe description\n---\n"),
            File(path, "-----BEGIN PRIVATE KEY-----")
        ]));

        result.CanImport.Should().BeFalse();
        result.Validation.Issues.Select(x => x.Code).Should().Contain(expectedCode);
    }

    [Fact]
    public void Semantic_version_constraints_should_support_pinned_ranges()
    {
        SemanticVersion.TryParse("2.4.1", out var version).Should().BeTrue();
        SemanticVersionConstraint.IsSatisfied("2.4.1", ">=2.0.0 <3.0.0").Should().BeTrue();
        SemanticVersionConstraint.IsSatisfied("2.4.1", "^2.3.0").Should().BeTrue();
        SemanticVersionConstraint.IsSatisfied("2.4.1", "~2.3.0").Should().BeFalse();
        SemanticVersionConstraint.IsSatisfied("2.4.1", "=2.4.0").Should().BeFalse();
    }

    [Fact]
    public void Telemetry_reason_text_should_be_bounded_and_redacted()
    {
        var input = "token=abcdefghijklmnopqrstuvwxyz0123456789 " + new string('x', 2_000);
        var result = PortableSkillBundleValidator.BoundAndRedact(input);

        result.Should().NotContain("abcdefghijklmnopqrstuvwxyz0123456789");
        result.Length.Should().BeLessThanOrEqualTo(PortableSkillBundleValidator.MaximumReasonTextLength);
    }

    [Theory]
    [InlineData("1.0.0-rc.2", "1.0.0-rc.10")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.-a")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.99999999999999999999", "1.0.0-alpha.100000000000000000000")]
    [InlineData("1.0.0-rc.10", "1.0.0")]
    public void Semantic_version_should_compare_prerelease_identifiers_by_precedence(string lower, string higher)
    {
        SemanticVersion.TryParse(lower, out var first).Should().BeTrue();
        SemanticVersion.TryParse(higher, out var second).Should().BeTrue();

        first.CompareTo(second).Should().BeNegative();
        second.CompareTo(first).Should().BePositive();
    }

    [Fact]
    public void Semantic_version_constraints_should_use_prerelease_precedence_and_ignore_build_metadata()
    {
        SemanticVersionConstraint.IsSatisfied("1.0.0-rc.10", ">=1.0.0-rc.2 <1.0.0").Should().BeTrue();
        SemanticVersionConstraint.IsSatisfied("1.0.0-rc.2", ">=1.0.0-rc.10 <1.0.0").Should().BeFalse();
        SemanticVersionConstraint.IsSatisfied("1.0.0-rc.10+build.2", "=1.0.0-rc.10+build.1").Should().BeTrue();
        SemanticVersionConstraint.IsSatisfied("1.0.0-rc.01", "=1.0.0-rc.01").Should().BeTrue();
        SemanticVersionConstraint.IsSatisfied("1.0.0-rc.01", "=1.0.0-rc.1").Should().BeFalse();
    }

    [Fact]
    public void Portable_bundle_should_verify_hash_attestation_and_detect_signed_source_drift()
    {
        var request = ValidRequest([
            File("SKILL.md", "---\nname: Signed\ndescription: Signed source\n---\n# Signed")
        ]);
        var hash = PortableSkillBundleValidator.Validate(request).ContentHash;
        var signed = request with { TrustLevel = SkillTrustLevel.Signed, SignatureAlgorithm = "sha256", SignatureValue = hash };

        var verified = PortableSkillBundleValidator.Validate(signed);
        var drifted = PortableSkillBundleValidator.Validate(signed with
        {
            Bundle = new PortableSkillBundle([
                File("SKILL.md", "---\nname: Signed\ndescription: Changed source\n---\n# Signed")
            ])
        });

        verified.Validation.SignatureVerified.Should().BeTrue();
        verified.CanImport.Should().BeTrue();
        drifted.Validation.SignatureVerified.Should().BeFalse();
        drifted.CanImport.Should().BeFalse();
        drifted.Validation.Issues.Should().Contain(item => item.Code == "SignatureInvalid");
    }

    [Fact]
    public void Executable_script_should_require_publish_approval_without_claiming_an_executed_self_test()
    {
        var result = PortableSkillBundleValidator.Validate(ValidRequest([
            File("SKILL.md", "---\nname: Scripted\ndescription: Scripted source\n---\n# Scripted"),
            File("scripts/check.ps1", "Write-Output 'bounded fixture'", executable: true)
        ]));

        result.CanImport.Should().BeTrue();
        result.RequiresPublishApproval.Should().BeTrue();
        result.Validation.StaticValidationPassed.Should().BeTrue();
        result.Validation.SelfTestExecuted.Should().BeFalse();
        result.Validation.SelfTestPassed.Should().BeFalse();
        result.Validation.SelfTestMode.Should().Be("NotExecuted");
        result.Validation.SandboxSelfTestExecuted.Should().BeFalse();
        result.Validation.SandboxSelfTestPassed.Should().BeFalse();
    }

    [Fact]
    public void Sandbox_manifest_should_bind_a_bounded_executable_shell_entrypoint()
    {
        var bundle = new PortableSkillBundle([
            File("SKILL.md", "---\nname: Scripted\ndescription: Scripted source\n---\n# Scripted"),
            File("scripts/check.sh", "#!/bin/sh\nexit 0", executable: true),
            File(".contexthub/self-test.json", "{\"requiredFiles\":[\"SKILL.md\"],\"sandbox\":{\"entrypoint\":\"scripts/check.sh\",\"arguments\":[\"--verify\"],\"timeoutSeconds\":7}}")
        ]);

        var result = PortableSkillBundleValidator.Validate(ValidRequest(bundle.Files));
        var definition = PortableSkillBundleValidator.GetSandboxSelfTestDefinition(bundle);

        result.CanImport.Should().BeTrue();
        result.Validation.Checks.Should().Contain("sandbox-self-test-declaration");
        result.Validation.SelfTestMode.Should().Be("SandboxDeclared");
        definition.Should().BeEquivalentTo(new SkillSandboxSelfTestDefinition("scripts/check.sh", ["--verify"], 7));
    }

    [Theory]
    [InlineData("scripts/check.ps1", 5, "Sandbox self-tests must use the container's explicit shell allowlist.")]
    [InlineData("../check.sh", 5, "Sandbox paths must not traverse.")]
    [InlineData("scripts/check.sh", 31, "Sandbox deadlines must remain bounded.")]
    public void Sandbox_manifest_should_fail_closed_for_unsupported_execution(string entrypoint, int timeout, string because)
    {
        var result = PortableSkillBundleValidator.Validate(ValidRequest([
            File("SKILL.md", "---\nname: Scripted\ndescription: Scripted source\n---\n"),
            File("scripts/check.sh", "exit 0", executable: true),
            File(".contexthub/self-test.json", $"{{\"sandbox\":{{\"entrypoint\":\"{entrypoint}\",\"timeoutSeconds\":{timeout}}}}}")
        ]));

        result.CanImport.Should().BeFalse(because);
        result.Validation.Issues.Should().Contain(item => item.Code == "SandboxSelfTestInvalid");
    }

    private static SkillImportPreviewRequest ValidRequest(IReadOnlyList<PortableSkillFile> files) => new(
        "incident-helper", "Incident helper", "Reviews bounded evidence", "Use for incident review", "1.2.3",
        new PortableSkillBundle(files), SkillSourceKind.LocalUpload, "https://example.test/skills/incident-helper", "abc123", "MIT",
        ["incident", "review"], ["triage-helper"], ["security-team"], ["filesystem:read"], ["rg"], ["read"],
        RiskLevel: SkillRiskLevel.Low, TrustLevel: SkillTrustLevel.SourceVerified);

    private static PortableSkillFile File(string path, string content, bool executable = false)
        => new(path, Convert.ToBase64String(Encoding.UTF8.GetBytes(content)), executable);
}
