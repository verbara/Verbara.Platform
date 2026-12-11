using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Verbara.Platform.Api.Endpoints.Audit;
using Verbara.Platform.Core;
using Xunit;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.2 (design D10): an export that fails never looks like a
/// complete file. A failure before the first row is an ordinary error response with no attachment; a failure after
/// rows were sent aborts the connection, never closes the JSON array, and is logged once (spec
/// <c>tenant-audit-access</c> "The audit export SHALL fail visibly"). The query service is replaced by a stub whose
/// stream fails on a chosen row with an exception that is not an <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class AuditExportFailureTests : IClassFixture<PlatformAdminApiFactory>
{
    private readonly PlatformAdminApiFactory _factory;

    public AuditExportFailureTests(PlatformAdminApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task Export_ShouldAnswerAnErrorWithoutAttachment_WhenTheFirstRowFails(string format)
    {
        await using var host = Host(failAtRow: 1, out _);
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(host);

        using var response = await client.GetAsync($"/api/v1/admin/audit/export?format={format}");

        var body = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500, because: body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        response.Content.Headers.ContentDisposition.Should().BeNull(
            because: "a failure before the first row must not be offered as a download");
    }

    [Theory]
    [InlineData("json")]
    [InlineData("csv")]
    public async Task Export_ShouldAbortAndLeaveTheArrayOpen_WhenTheStoreFailsAfterRowsWereSent(string format)
    {
        await using var host = Host(failAtRow: 3, out var logs);
        using var client = PlatformAdminApiFactory.CreatePlatformAdminClient(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/admin/audit/export?format={format}");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.OK, because: "the rows already sent carried the 200");
        var (received, failed) = await ReadToFailureAsync(response);
        failed.Should().BeTrue(because: "a failure after rows were sent aborts the connection rather than end the response");
        received.Should().Contain(FailingAuditQueryService.EntryId(2), because: "rows were sent before the failure");
        received.TrimEnd().Should().NotEndWith("]", because: "the JSON array is closed only on success");
        logs.ErrorCount.Should().Be(1, because: "the failure is logged once");
    }

    private WebApplicationFactory<Program> Host(int failAtRow, out ErrorLogCounter logs)
    {
        var counter = new ErrorLogCounter();
        logs = counter;
        return _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(counter));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuditQueryService>();
                services.AddSingleton<IAuditQueryService>(new FailingAuditQueryService(failAtRow));
            });
        });
    }

    private static async Task<(string Received, bool Failed)> ReadToFailureAsync(HttpResponseMessage response)
    {
        using var buffer = new MemoryStream();
        var failed = false;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk)) > 0)
                buffer.Write(chunk, 0, read);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            failed = true;
        }

        return (Encoding.UTF8.GetString(buffer.ToArray()), failed);
    }

    /// <summary>Streams rows of ~32 KiB each (so each one reaches the wire) and fails on row <c>failAtRow</c>.</summary>
    private sealed class FailingAuditQueryService(int failAtRow) : IAuditQueryService
    {
        private static readonly string s_padding = new('x', 32 * 1024);

        public static string EntryId(int row) => $"failing-export-row-{row}";

        public Task<PagedResult<AuditEventDto>> QueryAsync(TenantId tenantId, AuditQueryFilter filter, CancellationToken ct) =>
            Task.FromResult(new PagedResult<AuditEventDto>([], 0, 1, 50));

        public async IAsyncEnumerable<AuditEventDto> StreamAsync(
            TenantId tenantId, AuditQueryFilter filter, [EnumeratorCancellation] CancellationToken ct)
        {
            for (var row = 1; ; row++)
            {
                await Task.Yield();
                if (row == failAtRow)
                    throw new StoreUnavailableException($"the audit store failed on row {row}");

                yield return new AuditEventDto
                {
                    EntryId = EntryId(row),
                    TenantId = tenantId.Value,
                    Action = $"failing.export.{s_padding}",
                    Category = "admin",
                    Severity = "info",
                    ActorId = "failing-actor",
                    ActorType = "user",
                    OccurredAt = DateTimeOffset.UtcNow,
                    Status = "info",
                };
            }
        }
    }

    private sealed class StoreUnavailableException(string message) : Exception(message);

    /// <summary>Counts the error-level records every logger of the host writes.</summary>
    private sealed class ErrorLogCounter : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _errors = new();

        public int ErrorCount => _errors.Count;

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _errors);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                    errors.Enqueue($"{category}: {formatter(state, exception)}");
            }
        }
    }
}
