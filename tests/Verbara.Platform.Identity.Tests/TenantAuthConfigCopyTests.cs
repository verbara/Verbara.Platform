using System.Reflection;
using FluentAssertions;

namespace Verbara.Platform.Identity.Tests;

public sealed class TenantAuthConfigCopyTests
{
    [Fact]
    public void Copy_ShouldCarryEveryProperty_WhenAllDifferFromTheirDefaults()
    {
        var defaults = new TenantAuthConfig { TenantId = "tenant-1" };
        var original = new TenantAuthConfig { TenantId = "tenant-2" };
        var properties = typeof(TenantAuthConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var property in properties.Where(p => p.Name != nameof(TenantAuthConfig.TenantId)))
            property.SetValue(original, OtherThan(property, property.GetValue(defaults)));

        var copy = original.Copy();

        foreach (var property in properties)
        {
            property.GetValue(copy).Should().Be(property.GetValue(original), property.Name);
            property.GetValue(copy).Should().NotBe(property.GetValue(defaults), $"{property.Name} was set to another value");
        }
    }

    [Fact]
    public void Copy_ShouldLeaveTheOriginalAsItWas_WhenTheCopyChanges()
    {
        var original = new TenantAuthConfig { TenantId = "tenant-1", OidcAuthority = "https://idp-a.example" };

        var copy = original.Copy();
        copy.OidcAuthority = "https://idp-b.example";
        copy.OidcTrustEmailWithoutVerifiedClaim = true;

        copy.OidcAuthority.Should().Be("https://idp-b.example");
        original.OidcAuthority.Should().Be("https://idp-a.example");
        original.OidcTrustEmailWithoutVerifiedClaim.Should().BeFalse();
    }

    private static object OtherThan(PropertyInfo property, object? value) =>
        (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) switch
        {
            var t when t == typeof(bool) => !(bool)value!,
            var t when t == typeof(int) => ((int?)value ?? 0) + 1,
            var t when t == typeof(string) => value + "-other",
            var t when t == typeof(DateTimeOffset) => DateTimeOffset.UnixEpoch,
            var t when t == typeof(IReadOnlyList<string>) => new[] { "Admin" },
            var t => throw new NotSupportedException($"{property.Name}: give this test a value for {t}"),
        };
}
