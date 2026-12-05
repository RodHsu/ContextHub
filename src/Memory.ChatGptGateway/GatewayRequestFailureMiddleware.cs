using System.Data.Common;

namespace Memory.ChatGptGateway;

internal sealed class GatewayRequestFailureMiddleware(RequestDelegate next)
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
        catch (Exception ex) when (!context.Response.HasStarted && IsTransientDatabaseFailure(ex))
        {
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

    private static bool IsTransientDatabaseFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { IsTransient: true })
                return true;
        }

        return false;
    }
}
