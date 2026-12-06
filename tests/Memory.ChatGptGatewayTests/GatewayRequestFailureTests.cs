using System.Data.Common;
using System.Net.Sockets;
using System.Text.Json;
using Memory.ChatGptGateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Memory.ChatGptGatewayTests;

public sealed class GatewayRequestFailureTests
{
    [Theory]
    [InlineData("direct-timeout", StatusCodes.Status503ServiceUnavailable, "timeout")]
    [InlineData("wrapped-timeout", StatusCodes.Status503ServiceUnavailable, "timeout")]
    [InlineData("socket-timeout", StatusCodes.Status503ServiceUnavailable, "timeout")]
    [InlineData("socket-disconnect", StatusCodes.Status503ServiceUnavailable, "socket-io")]
    [InlineData("server-state", StatusCodes.Status503ServiceUnavailable, "server-state")]
    [InlineData("other", StatusCodes.Status503ServiceUnavailable, "other")]
    [InlineData("logger-failed", StatusCodes.Status503ServiceUnavailable, "timeout")]
    [InlineData("permanent", StatusCodes.Status400BadRequest, null)]
    [InlineData("invalid", StatusCodes.Status400BadRequest, null)]
    [InlineData("forbidden", StatusCodes.Status403Forbidden, null)]
    public async Task Request_failure_preserves_status_and_hides_dependency_details(
        string kind, int expectedStatus, string? expectedFailureClass)
    {
        const string DiagnosticDetail = "fixture-only diagnostic detail";
        var transient = new NpgsqlException(DiagnosticDetail, new TimeoutException(DiagnosticDetail));
        Exception failure = kind switch
        {
            "direct-timeout" or "logger-failed" => transient,
            "wrapped-timeout" => new InvalidOperationException(DiagnosticDetail, transient),
            "socket-timeout" => new NpgsqlException(DiagnosticDetail,
                new IOException(DiagnosticDetail, new SocketException((int)SocketError.TimedOut))),
            "socket-disconnect" => new NpgsqlException(DiagnosticDetail,
                new IOException(DiagnosticDetail, new SocketException((int)SocketError.ConnectionReset))),
            "server-state" => new PostgresException(DiagnosticDetail, "ERROR", "ERROR", PostgresErrorCodes.TooManyConnections),
            "other" => new OtherTransientDatabaseException(DiagnosticDetail),
            "permanent" => new InvalidOperationException(DiagnosticDetail, new NpgsqlException(DiagnosticDetail)),
            "invalid" => new InvalidOperationException(DiagnosticDetail),
            "forbidden" => new UnauthorizedAccessException(DiagnosticDetail, transient),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var logs = new GatewayDiagnosticLog(kind == "logger-failed");
        using var services = new ServiceCollection().AddLogging(logging => logging.AddProvider(logs)).BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseMiddleware(typeof(ChatGptGatewayTools).Assembly.GetType(
            "Memory.ChatGptGateway.GatewayRequestFailureMiddleware", throwOnError: true)!);
        var calls = 0;
        app.Run(_ =>
        {
            calls++;
            return Task.FromException(failure);
        });
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "opaque-trace-fixture" };
        context.Request.Path = "/mcp";
        context.Request.Method = HttpMethods.Post;
        context.Request.QueryString = new QueryString("?test=fixture-request-data");
        context.Response.Body = body;

        await app.Build()(context);

        Assert.Equal(1, calls);
        Assert.Equal(expectedStatus, context.Response.StatusCode);
        if (expectedStatus == StatusCodes.Status503ServiceUnavailable)
        {
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.StartsWith("application/problem+json", context.Response.ContentType);
            body.Position = 0;
            using var problem = await JsonDocument.ParseAsync(body);
            Assert.Equal(expectedStatus, problem.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("Service temporarily unavailable", problem.RootElement.GetProperty("title").GetString());
            Assert.DoesNotContain(DiagnosticDetail, problem.RootElement.GetRawText());

            var entry = Assert.Single(logs.Entries);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Null(entry.Exception);
            var fields = entry.Fields.Where(field => field.Key != "{OriginalFormat}")
                .ToDictionary(field => field.Key, field => field.Value);
            Assert.Equal(2, fields.Count);
            Assert.Equal(expectedFailureClass, fields["FailureClass"]);
            Assert.Equal(context.TraceIdentifier, fields["TraceIdentifier"]);
            Assert.DoesNotContain(DiagnosticDetail, entry.Message);
            Assert.DoesNotContain("fixture-request-data", entry.Message);
        }
        else
        {
            Assert.Empty(logs.Entries);
        }
    }

    private sealed class OtherTransientDatabaseException(string message) : DbException(message)
    {
        public override bool IsTransient => true;
    }

    private sealed class GatewayDiagnosticLog(bool fail) : ILoggerProvider
    {
        private readonly bool _fail = fail;

        public List<(LogLevel Level, Exception? Exception, IReadOnlyList<KeyValuePair<string, object?>> Fields, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this,
            categoryName == "Memory.ChatGptGateway.GatewayRequestFailureMiddleware");

        public void Dispose() { }

        private sealed class Sink(GatewayDiagnosticLog provider, bool enabled) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => enabled;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!enabled || state is not IReadOnlyList<KeyValuePair<string, object?>> fields)
                    return;

                provider.Entries.Add((logLevel, exception, fields, formatter(state, exception)));
                if (provider._fail)
                    throw new InvalidOperationException("Fixture logger failure.");
            }
        }
    }
}
