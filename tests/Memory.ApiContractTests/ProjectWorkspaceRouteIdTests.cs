using Memory.McpServer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Memory.ApiContractTests;

public sealed class ProjectWorkspaceRouteIdTests
{
    [Theory]
    [InlineData("/api/projects/information/Team%2FOne", "Team%2FOne", 0, "Team/One")]
    [InlineData("/api/projects/information/Team%252FOne", "Team%2FOne", 0, "Team%2FOne")]
    [InlineData("/api/projects/information/Team%2FOne/canonical-tags/?offset=1", "Team%2FOne", 1, "Team/One")]
    [InlineData("/api/projects/information/Team%252FOne/canonical-tags/candidates?search=x%2Fy", "Team%2FOne", 2, "Team%2FOne")]
    [InlineData("/base/api/canonical-tags/Workspace%2BTeam%2FOne/merge/confirm", "Workspace+Team%2FOne", 2, "Workspace+Team/One")]
    [InlineData("/api/projects/hierarchy/Team%25252FOne/effective-rights?resourceId=One", "Team%252FOne", 1, "Team%252FOne")]
    [InlineData("/api/projects/hierarchy/Team-One/effective-rights?resourceId=Team%2FOne", "Team-One", 1, "Team-One")]
    public void Decodes_only_the_project_segment_from_the_original_request(string target, string routeValue, int suffixes, string expected)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestFeature>(new HttpRequestFeature { RawTarget = target });

        Assert.Equal(expected, ProjectWorkspaceRouteId.Read(context, routeValue, suffixes));
    }
}
