using Microsoft.AspNetCore.Http.Features;

namespace Memory.McpServer;

internal static class ProjectWorkspaceRouteId
{
    internal static string Read(HttpContext context, string routeValue, int trailingSegments = 0)
    {
        if (!routeValue.Contains('%') ||
            context.Features.Get<IHttpRequestFeature>()?.RawTarget is not { Length: > 0 } target)
        {
            return routeValue;
        }

        // Routing can retain %2F in a segment, while %252F can become the same
        // route value. Decode the original segment once to keep the IDs distinct.
        var queryStart = target.IndexOf('?');
        var path = (queryStart < 0 ? target.AsSpan() : target.AsSpan(0, queryStart)).TrimEnd('/');
        var lastSeparator = path.LastIndexOf('/');
        for (var remaining = trailingSegments; remaining > 0 && lastSeparator >= 0; remaining--)
        {
            path = path[..lastSeparator];
            lastSeparator = path.LastIndexOf('/');
        }

        return lastSeparator >= 0 && lastSeparator + 1 < path.Length
            ? Uri.UnescapeDataString(path[(lastSeparator + 1)..].ToString())
            : routeValue;
    }
}
