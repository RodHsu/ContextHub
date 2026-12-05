using System.Text.Json;
using Memory.ChatGptGateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.ChatGptGatewayTests;

public sealed class GatewayRequestFailureTests
{
    [Theory]
    [InlineData("direct-timeout", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("wrapped-timeout", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("permanent", StatusCodes.Status400BadRequest)]
    [InlineData("invalid", StatusCodes.Status400BadRequest)]
    [InlineData("forbidden", StatusCodes.Status403Forbidden)]
    public async Task Request_failure_preserves_status_and_hides_dependency_details(string kind, int expectedStatus)
    {
        const string DiagnosticDetail = "fixture-only diagnostic detail";
        var transient = new NpgsqlException(DiagnosticDetail, new TimeoutException(DiagnosticDetail));
        Exception failure = kind switch
        {
            "direct-timeout" => transient,
            "wrapped-timeout" => new InvalidOperationException(DiagnosticDetail, transient),
            "permanent" => new InvalidOperationException(DiagnosticDetail, new NpgsqlException(DiagnosticDetail)),
            "invalid" => new InvalidOperationException(DiagnosticDetail),
            "forbidden" => new UnauthorizedAccessException(DiagnosticDetail, transient),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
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
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/mcp";
        context.Request.Method = HttpMethods.Post;
        context.Response.Body = body;

        await app.Build()(context);

        Assert.Equal(1, calls);
        Assert.Equal(expectedStatus, context.Response.StatusCode);
        if (expectedStatus == StatusCodes.Status503ServiceUnavailable)
        {
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            body.Position = 0;
            using var problem = await JsonDocument.ParseAsync(body);
            Assert.Equal(expectedStatus, problem.RootElement.GetProperty("status").GetInt32());
            Assert.DoesNotContain(DiagnosticDetail, problem.RootElement.GetRawText());
        }
    }
}
