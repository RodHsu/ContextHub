using System.Data.Common;
using System.Net.Sockets;
using Npgsql;

namespace Memory.ChatGptGateway;

internal sealed class GatewayRequestFailureMiddleware(RequestDelegate next, ILogger<GatewayRequestFailureMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (UnauthorizedAccessException ex) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await Results.Problem("Forbidden", ex.Message, StatusCodes.Status403Forbidden).ExecuteAsync(context);
        }
        catch (Exception ex) when (!context.Response.HasStarted && FindTransientDatabaseFailure(ex) is { } databaseFailure)
        {
            try
            {
                logger.LogWarning(
                    "Gateway transient database failure. FailureClass={FailureClass} TraceIdentifier={TraceIdentifier}",
                    ClassifyDatabaseFailure(databaseFailure), context.TraceIdentifier);
            }
            catch (Exception)
            {
                // Diagnostics must not replace the existing response when a logger is unavailable.
            }

            context.Response.Clear();
            context.Response.Headers.CacheControl = "no-store";
            await Results.Problem(
                title: "Service temporarily unavailable",
                statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context);
        }
        catch (InvalidOperationException ex) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await Results.Problem("Invalid request", ex.Message, StatusCodes.Status400BadRequest).ExecuteAsync(context);
        }
    }

    private static DbException? FindTransientDatabaseFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { IsTransient: true } failure)
                return failure;
        }

        return null;
    }

    private static string ClassifyDatabaseFailure(DbException exception)
    {
        var hasTransportError = false;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException)
                return "server-state";
            if (current is TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut })
                return "timeout";
            if (current is IOException or SocketException)
                hasTransportError = true;
        }

        return hasTransportError ? "socket-io" : "other";
    }
}
