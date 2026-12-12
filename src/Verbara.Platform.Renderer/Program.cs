using Verbara.Platform.Core.Reports;
using Verbara.Platform.Renderer;
using QuestPDF.Infrastructure;
using Verbara.Platform.Core.Hosting;

// Everything up to the end of app.StartAsync() runs inside this try, left unindented so the diff and blame stay on what
// changed: a failure before the host serves exits 1 (HostStartupExit, hosts-refused-start-exit-cleanly).
WebApplication app;
try
{
// ── QuestPDF license ──
QuestPDF.Settings.License = LicenseType.Community;

var builder = WebApplication.CreateSlimBuilder(args);

// ── JSON serialization (AOT-safe) ──
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, RendererJsonContext.Default);
});

// ── Renderers (keyed singletons) ──
builder.Services.AddKeyedSingleton<IReportRenderer, PdfReportRenderer>("pdf");
builder.Services.AddKeyedSingleton<IReportRenderer, CsvReportRenderer>("csv");

// ── Service key validation ──
var serviceKey = builder.Configuration["Services:ServiceKey"];

app = builder.Build();

// ── Service key middleware ──
if (!string.IsNullOrEmpty(serviceKey))
{
    app.Use(async (context, next) =>
    {
        // Skip health endpoint
        if (context.Request.Path.StartsWithSegments("/health"))
        {
            await next();
            return;
        }

        var requestKey = context.Request.Headers["X-Service-Key"].FirstOrDefault();
        if (!string.Equals(requestKey, serviceKey, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("Invalid or missing service key");
            return;
        }

        await next();
    });
}

// ── Endpoints ──
app.MapRenderEndpoint();

app.MapGet("/health", () =>
    Results.Json(
        new HealthResponse("healthy", RenderEndpoint.ActiveConcurrency, RenderEndpoint.MaxConcurrency),
        RendererJsonContext.Default.HealthResponse));

await app.StartAsync(); // the host serves from here on
}
catch (Exception startupFailure) when (HostStartupExit.IsProcessEntry(typeof(Program).Assembly))
{
    return HostStartupExit.Report("Verbara.Platform.Renderer", startupFailure, Console.Error);
}
await app.WaitForShutdownAsync();
await app.DisposeAsync();
return Environment.ExitCode;
