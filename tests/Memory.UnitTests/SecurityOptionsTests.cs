using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Memory.UnitTests;

public sealed class SecurityOptionsTests
{
    [Fact]
    public void ContextHub_Security_Should_Require_Authentication_By_Default()
    {
        var options = new ContextHubSecurityOptions();

        options.RequireAuthentication.Should().BeTrue();
    }

    [Fact]
    public void ActorAuthorization_Should_Reject_Missing_Scope()
    {
        var actor = new ContextHubRequestActor(
            IsAuthenticated: true,
            TenantId: Guid.NewGuid(),
            UserId: Guid.NewGuid(),
            Username: "member",
            Role: TenantUserRole.Member,
            Scopes: [SecurityScopes.MemoryRead],
            AllowedProjectIds: ["ContextHub"],
            IsServiceActor: false);

        var act = () => ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);

        act.Should().Throw<UnauthorizedAccessException>()
            .WithMessage("*memory:write*");
    }

    [Fact]
    public void ActorAuthorization_Should_Reject_Disallowed_Project()
    {
        var actor = new ContextHubRequestActor(
            IsAuthenticated: true,
            TenantId: Guid.NewGuid(),
            UserId: Guid.NewGuid(),
            Username: "member",
            Role: TenantUserRole.Member,
            Scopes: [SecurityScopes.MemoryRead],
            AllowedProjectIds: ["ContextHub"],
            IsServiceActor: false);

        var act = () => ActorAuthorization.EnsureProjectAllowed(actor, "OtherProject", write: false);

        act.Should().Throw<UnauthorizedAccessException>()
            .WithMessage("*OtherProject*not readable*");
    }

    [Fact]
    public void AesSecretProtector_Should_Require_Configured_Key_In_Production()
    {
        var configuration = new ConfigurationBuilder().Build();
        var environment = new TestHostEnvironment("Production");

        var act = () => new AesSecretProtector(configuration, environment);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*SecretKey*Production*");
    }

    [Fact]
    public void AesSecretProtector_Should_Use_Configured_Key_In_Production()
    {
        var protector = CreateUnitProtector();
        var protectedText = protector.Protect("secret");

        protector.Unprotect(protectedText).Should().Be("secret");
    }

    [Fact]
    public void AesSecretProtector_Should_Authenticate_The_Exact_Purpose_Across_Instances()
    {
        ISecretProtector writer = CreateUnitProtector();
        ISecretProtector reader = CreateUnitProtector();
        var envelope = writer.ProtectForPurpose("preview receipt", "topology-preview");

        envelope.Should().StartWith("v2:");
        reader.UnprotectForPurpose(envelope, "topology-preview").Should().Be("preview receipt");

        var otherPurpose = () => reader.UnprotectForPurpose(envelope, "topology-draft");
        otherPurpose.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void AesSecretProtector_Should_Keep_Legacy_And_Purpose_Bound_Contracts_Separate()
    {
        var protector = CreateUnitProtector();
        var legacy = protector.Protect("legacy value");
        var envelope = protector.ProtectForPurpose("preview receipt", "topology-preview");

        legacy.Should().StartWith("v1:");
        protector.Unprotect(legacy).Should().Be("legacy value");
        protector.Unprotect("legacy text").Should().Be("legacy text");
        protector.Unprotect(envelope).Should().Be(envelope);

        var legacyEnvelope = () => protector.UnprotectForPurpose(legacy, "topology-preview");
        var unprotectedText = () => protector.UnprotectForPurpose("legacy text", "topology-preview");
        legacyEnvelope.Should().Throw<CryptographicException>();
        unprotectedText.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void AesSecretProtector_Should_Reject_An_Incomplete_Or_Unreadable_Purpose_Bound_Envelope()
    {
        var protector = CreateUnitProtector();

        var incomplete = () => protector.UnprotectForPurpose("v2:", "topology-preview");
        var unreadable = () => protector.UnprotectForPurpose("v2:not base64", "topology-preview");

        incomplete.Should().Throw<CryptographicException>();
        unreadable.Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" topology-preview")]
    [InlineData("topology\npreview")]
    public void AesSecretProtector_Should_Require_A_Valid_Purpose(string purpose)
    {
        var protector = CreateUnitProtector();
        var envelope = protector.ProtectForPurpose("preview receipt", "topology-preview");

        var protect = () => protector.ProtectForPurpose("preview receipt", purpose);
        var unprotect = () => protector.UnprotectForPurpose(envelope, purpose);
        protect.Should().Throw<ArgumentException>();
        unprotect.Should().Throw<ArgumentException>();
    }

    private static AesSecretProtector CreateUnitProtector()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ContextHub:SecretKey"] = "unit-test-secret-key"
            })
            .Build();
        return new AesSecretProtector(configuration, new TestHostEnvironment("Production"));
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Memory.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
