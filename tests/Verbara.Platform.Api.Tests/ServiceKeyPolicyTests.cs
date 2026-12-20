using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// The service key the Api accepts in Production: at least <see cref="ServiceKeyPolicy.MinimumBytes"/> bytes of
/// UTF-8, and none of the literal keys a tracked file of this repository has shipped. The empty key is refused
/// inline in <c>Program.cs</c>; the policy judges a non-empty one. No message ever carries the key's value.
/// </summary>
public sealed class ServiceKeyPolicyTests
{
    /// <summary>The Helm chart's former default service key.</summary>
    private const string HelmFormerDefault = "r55-staging-service-key-change-in-prod";

    public static TheoryData<string> ShippedKeys() => new(ServiceKeyPolicy.ShippedKeys);

    [Theory]
    [MemberData(nameof(ShippedKeys))]
    public void RefusalFor_ShouldRefuseTheKey_WhenTheRepositoryHasShippedIt(string key)
    {
        var refusal = ServiceKeyPolicy.RefusalFor(key);

        refusal.Should().NotBeNull();
        refusal.Should().Contain("Services:ServiceKey").And.Contain("shipped");
        refusal.Should().NotContain(key, "a message must never carry the key's value");
    }

    [Fact]
    public void ShippedKeys_ShouldListEveryLiteralTheRepositoryHasShipped()
    {
        ServiceKeyPolicy.ShippedKeys.Should().Contain(
        [
            "platform_internal_secret",
            HelmFormerDefault,
            "demo-service-key-2026",
            "soak-aot-service-key-0x20260520",
            "CHANGE_ME_32_CHARS_OF_BASE64_RANDOM",
            "ci-openapi-export-key",
            "ci-graceful-stop-key",
        ]);
    }

    [Fact]
    public void RefusalFor_ShouldRefuseTheKey_WhenItIs31AsciiBytes()
    {
        var key = new string('k', 31);

        var refusal = ServiceKeyPolicy.RefusalFor(key);

        refusal.Should().NotBeNull();
        refusal.Should().Contain("Services:ServiceKey").And.Contain("32 bytes");
        refusal.Should().NotContain(key);
    }

    [Fact]
    public void RefusalFor_ShouldRefuseTheKey_WhenItIs31Utf8BytesIn16Characters()
    {
        var key = new string('é', 15) + "k";
        key.Length.Should().Be(16);
        Encoding.UTF8.GetByteCount(key).Should().Be(31);

        var refusal = ServiceKeyPolicy.RefusalFor(key);

        refusal.Should().NotBeNull();
        refusal.Should().Contain("32 bytes");
        refusal.Should().NotContain(key);
    }

    [Fact]
    public void RefusalFor_ShouldAcceptTheKey_WhenItIs32Utf8BytesIn16Characters()
    {
        var key = new string('é', 16);
        key.Length.Should().Be(16);
        Encoding.UTF8.GetByteCount(key).Should().Be(32);

        ServiceKeyPolicy.RefusalFor(key).Should().BeNull("the length is counted in bytes, not characters");
    }

    [Fact]
    public void RefusalFor_ShouldAcceptTheKey_WhenItIsGeneratedLikeOpensslRandHex32()
    {
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        ServiceKeyPolicy.RefusalFor(key).Should().BeNull();
    }

    [Fact]
    public void TestValues_ShouldNotBeShippedKeys()
    {
        ServiceKeyPolicy.ShippedKeys.Should().NotContain(
            [new string('k', 31), new string('é', 15) + "k", new string('é', 16)]);
    }
}

/// <summary>
/// The real Api host in Production, over a Testcontainers PostgreSQL (the host applies its migrations before the
/// production check runs), stops at start when its service key is the Helm chart's former default.
/// </summary>
public sealed class ServiceKeyPolicyHostTests : IClassFixture<Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer>
{
    private readonly Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer _postgres;

    public ServiceKeyPolicyHostTests(Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer postgres) => _postgres = postgres;

    [Fact]
    public async Task ProductionHost_ShouldStopAtStart_WhenTheServiceKeyIsTheHelmChartsFormerDefault()
    {
        const string helmFormerDefault = "r55-staging-service-key-change-in-prod";
        var connectionString = await _postgres.CreateDatabaseAsync();
        using var baseFactory = new WebApplicationFactory<Program>();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            TestHostKeyDirectory.UseOwnKeyDirectory(builder);
            builder.UseSetting("Services:ServiceKey", helmFormerDefault);
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
        });

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Production configuration errors")
            .And.Contain("Services:ServiceKey is a key this repository has shipped")
            .And.NotContain(helmFormerDefault);
    }
}
