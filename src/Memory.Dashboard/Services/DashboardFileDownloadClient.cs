using System.Net.Http.Headers;
using Memory.Application;

namespace Memory.Dashboard.Services;

public interface IDashboardFileDownloadClient
{
    Task<HttpResponseMessage> OpenManagedFileDownloadAsync(string projectId, Guid fileId, Guid versionId, string purpose,
        DashboardExportAccount account, CancellationToken cancellationToken);
}

public sealed class DashboardFileDownloadClient(HttpClient httpClient) : IDashboardFileDownloadClient
{
    public async Task<HttpResponseMessage> OpenManagedFileDownloadAsync(string projectId, Guid fileId, Guid versionId, string purpose,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/files/{fileId:D}/versions/{versionId:D}/download-content");
        request.Options.Set(DashboardExportAccount.RequestOption, account);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        request.Content = JsonContent.Create(new CreateLogicalFileDownloadRequest(projectId, purpose, $"dashboard-{Guid.NewGuid():N}"));
        return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }
}
