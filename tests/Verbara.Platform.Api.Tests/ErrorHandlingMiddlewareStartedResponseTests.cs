using System.Collections.Concurrent;
using System.Net;
using Verbara.Platform.Api.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// error-handler-leaves-a-started-response: a route that has started its response (an SSE stream, a large JSON
/// result) and then throws. The status line and headers are already on the wire, so the middleware must log the
/// fault once and abort the connection — never set the status or write a problem body, which throws a second
/// exception out of the middleware and logs the fault twice.
/// </summary>
public sealed class ErrorHandlingMiddlewareStartedResponseTests
{
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task InvokeAsync_ShouldLogOnceAndAbort_WhenResponseHasStartedBeforeTheThrow()
    {
        var logger = new CapturingLogger();
        Exception? escaped = null;
        var abortedWhenMiddlewareReturned = false;
        var hasStartedAtThrow = false;

        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .Configure(app =>
                {
                    // The probe sits outside the middleware: it sees anything the middleware lets escape and
                    // whether the connection was aborted by the time the middleware returned.
                    app.Use(async (ctx, next) =>
                    {
                        try
                        {
                            await next(ctx);
                        }
                        catch (Exception ex)
                        {
                            escaped = ex;
                            throw;
                        }
                        finally
                        {
                            abortedWhenMiddlewareReturned = ctx.RequestAborted.IsCancellationRequested;
                        }
                    });
                    app.Use(next => new ErrorHandlingMiddleware(next, logger).InvokeAsync);
                    app.Run(async ctx =>
                    {
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync("[{\"id\":1},", ctx.RequestAborted);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        hasStartedAtThrow = ctx.Response.HasStarted;
                        throw new NotSupportedException("fault after the response started");
                    });
                }))
            .StartAsync();

        using var client = host.GetTestClient();
        using var timeout = new CancellationTokenSource(GuardTimeout);
        using var response = await client.GetAsync(
            new Uri("/audit", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        // The status line went out before the fault: the client keeps the 200 and the JSON content type.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        // The body is cut, not completed with a problem document: reading it to the end fails.
        var read = async () => await response.Content.ReadAsStringAsync(timeout.Token);
        await read.Should().ThrowAsync<Exception>();

        hasStartedAtThrow.Should().BeTrue();
        escaped.Should().BeNull("the middleware must not throw a second exception over a started response");
        abortedWhenMiddlewareReturned.Should().BeTrue("the middleware aborts the connection itself");

        logger.Entries.Should().ContainSingle("one fault, one log entry");
        var entry = logger.Entries.Single();
        entry.Level.Should().Be(LogLevel.Error);
        entry.Exception.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().Be("fault after the response started");
    }

    private sealed class CapturingLogger : ILogger<ErrorHandlingMiddleware>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            _entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }
}
