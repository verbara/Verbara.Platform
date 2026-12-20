using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// <see cref="TestHostKeyDirectory"/>: each Api test host signs with a key from a directory of its own (Platform
/// issue #448), and a factory that sets <c>Auth:KeyDirectory</c> keeps it.
/// </summary>
public sealed class TestHostKeyDirectoryTests
{
    private const string KeyFileName = "jwt-signing-key.xml";

    [Fact]
    public void UseOwnKeyDirectory_ShouldGiveEachHostItsOwnKey_WhenTwoHostsComeFromTheDefaultFactory()
    {
        using var first = new PlatformApiFactory();
        using var second = new PlatformApiFactory();

        var (firstDir, firstKid) = KeyOf(first.Services);
        var (secondDir, secondKid) = KeyOf(second.Services);

        firstDir.Should().NotBe(secondDir);
        firstDir.Should().StartWith(Path.GetTempPath());
        secondDir.Should().StartWith(Path.GetTempPath());
        // Program.cs read the per-host directory (not only the configuration shows it): the key file is there,
        // and the two hosts sign with different keys.
        File.Exists(Path.Join(firstDir, KeyFileName)).Should().BeTrue();
        File.Exists(Path.Join(secondDir, KeyFileName)).Should().BeTrue();
        firstKid.Should().NotBe(secondKid);
    }

    [Fact]
    public void UseOwnKeyDirectory_ShouldKeepTheFactorysDirectory_WhenTheFactorySetsOne()
    {
        var own = Path.Join(Path.GetTempPath(), $"own-key-dir-{Guid.NewGuid():N}");
        try
        {
            using var factory = new OwnKeyDirectoryFactory(own);

            var (dir, kid) = KeyOf(factory.Services);

            dir.Should().Be(own);
            File.Exists(Path.Join(own, KeyFileName)).Should().BeTrue();
            kid.Should().NotBeNullOrEmpty();
        }
        finally
        {
            if (Directory.Exists(own))
                Directory.Delete(own, recursive: true);
        }
    }

    private static (string Directory, string? Kid) KeyOf(IServiceProvider services) =>
        (services.GetRequiredService<IConfiguration>()[TestHostKeyDirectory.SettingKey]!,
         services.GetRequiredService<JwtTokenService>().KeyId);

    private sealed class OwnKeyDirectoryFactory(string keyDirectory) : AccountStatusApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting(TestHostKeyDirectory.SettingKey, keyDirectory);
        }
    }
}
