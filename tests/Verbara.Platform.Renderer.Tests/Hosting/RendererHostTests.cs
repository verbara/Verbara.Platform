using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Verbara.Platform.Renderer.Tests.Hosting;

/// <summary>
/// The renderer's <c>Program.cs</c> under a test host: its start-failure catch lets the test host through (the filter
/// is false here), and the host it composes serves health, rejects a request without the service key, and renders.
/// </summary>
public sealed class RendererHostTests
{
    private const string ServiceKey = "renderer-host-tests-service-key";

    private const string Report = """
        {
          "reportName": "Queue volume",
          "tenantName": "Tenant, One",
          "reportType": "queue-volume",
          "from": "2026-12-01T00:00:00+00:00",
          "to": "2026-12-07T00:00:00+00:00",
          "generatedAt": "2026-12-08T00:00:00+00:00",
          "rows": [
            { "label": "Sales", "columns": { "calls": 12, "note": "peak, \"Monday\"" } },
            { "label": "Support", "columns": { "calls": 7 } }
          ],
          "summary": { "total": 19 },
          "primaryColor": "#1E40AF"
        }
        """;

    [Fact]
    public async Task Health_ShouldAnswerWithoutTheServiceKey_WhenTheHostRequiresOne()
    {
        using var factory = NewFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"status\":\"healthy\"");
    }

    [Fact]
    public async Task Render_ShouldReturnUnauthorized_WhenTheServiceKeyIsMissing()
    {
        using var factory = NewFactory();
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(new Uri("/api/v1/render?format=csv", UriKind.Relative), Json(Report));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Render_ShouldReturnTheCsvFile_WhenTheFormatIsCsv()
    {
        using var factory = NewFactory();
        using var client = AuthorizedClient(factory);

        using var response = await client.PostAsync(new Uri("/api/v1/render?format=csv", UriKind.Relative), Json(Report));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        response.Content.Headers.ContentDisposition!.FileName.Should().Contain("queue-volume_20261201_20261207.csv");
        var csv = await response.Content.ReadAsStringAsync();
        csv.Should().Contain("# Tenant: Tenant, One")
            .And.Contain("Label,calls,note")
            .And.Contain("Sales,12,\"peak, \"\"Monday\"\"\"")
            .And.Contain("total,19");
    }

    [Fact]
    public async Task Render_ShouldSayThereIsNoData_WhenTheCsvReportHasNoRows()
    {
        using var factory = NewFactory();
        using var client = AuthorizedClient(factory);
        const string empty = """
            { "reportName": "Empty", "tenantName": "T", "reportType": "empty",
              "from": "2026-12-01T00:00:00+00:00", "to": "2026-12-02T00:00:00+00:00",
              "generatedAt": "2026-12-02T00:00:00+00:00" }
            """;

        using var response = await client.PostAsync(new Uri("/api/v1/render?format=csv", UriKind.Relative), Json(empty));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("# No data available for this report period.");
    }

    [Fact]
    public async Task Render_ShouldReturnAPdf_WhenNoFormatIsGiven()
    {
        using var factory = NewFactory();
        using var client = AuthorizedClient(factory);

        using var response = await client.PostAsync(new Uri("/api/v1/render", UriKind.Relative), Json(Report));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        var pdf = await response.Content.ReadAsByteArrayAsync();
        Encoding.ASCII.GetString(pdf, 0, 5).Should().Be("%PDF-");
    }

    private static RendererFactory NewFactory() => new();

    private static HttpClient AuthorizedClient(RendererFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Service-Key", ServiceKey);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    /// <summary>The renderer's own <c>Program</c>, started with a service key so its key check is on.</summary>
    private sealed class RendererFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseSetting("Services:ServiceKey", ServiceKey);
    }
}
