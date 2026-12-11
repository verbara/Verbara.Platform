using System.Net;
using System.Text.Json;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>Readers for the bodies of the audit, GDPR and sign-in-event routes, by member name, case-insensitive.</summary>
internal static class AuditBodies
{
    /// <summary>The <c>items</c> array of a paged body, each item as a cloned element.</summary>
    public static async Task<IReadOnlyList<JsonElement>> ItemsAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: $"the read must succeed ({text})");
        using var doc = JsonDocument.Parse(text);
        return [.. Member(doc.RootElement, "items").EnumerateArray().Select(e => e.Clone())];
    }

    /// <summary>The elements of a JSON array body.</summary>
    public static IReadOnlyList<JsonElement> ArrayOf(string text)
    {
        using var doc = JsonDocument.Parse(text);
        doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        return [.. doc.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    /// <summary>The string value of member <paramref name="name"/> (a nested <c>value</c> when it is an object).</summary>
    public static string? StringOf(JsonElement element, string name)
    {
        if (!TryMember(element, name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object when TryMember(value, "value", out var inner) => inner.GetString(),
            JsonValueKind.Null => null,
            _ => value.ToString(),
        };
    }

    public static JsonElement Member(JsonElement element, string name) =>
        TryMember(element, name, out var value)
            ? value
            : throw new InvalidOperationException($"The body carries no '{name}' member: {element}");

    public static bool TryMember(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    /// <summary>The data rows of a CSV export body (the header line dropped).</summary>
    public static IReadOnlyList<string> CsvDataRows(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Skip(1)];

    /// <summary>The first column (<c>entryId</c>) of each CSV data row.</summary>
    public static IReadOnlyList<string> CsvEntryIds(string text) =>
        [.. CsvDataRows(text).Select(r => r.Split(',')[0])];
}
