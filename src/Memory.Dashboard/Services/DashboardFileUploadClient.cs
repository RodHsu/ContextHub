using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Memory.Application;

namespace Memory.Dashboard.Services;

public interface IDashboardFileUploadClient
{
    Task<ManagedFileUploadAdmissionResult> AdmitAsync(AdmitManagedFileUploadRequest request, DashboardExportAccount account, CancellationToken ct);

    Task<ManagedTransferMutationResult> WriteChunkAsync(Guid sessionId, string capability, long revision, string requestId, int index,
        string sha256, Stream content, int length, DashboardExportAccount account, CancellationToken ct);

    Task<ManagedUploadStatusResult> ReadStatusAsync(Guid sessionId, string capability, DashboardExportAccount account, CancellationToken ct);

    Task CancelAsync(Guid sessionId, string capability, DashboardExportAccount account, CancellationToken ct);

    Task<ManagedTransferMutationResult> CompleteAsync(Guid sessionId, string capability, long revision, string requestId,
        DashboardExportAccount account, CancellationToken ct);

    Task<ManagedFileCreateResult> RegisterAsync(CreateManagedFileRequest request, DashboardExportAccount account, CancellationToken ct);
}

public sealed class DashboardFileUploadClient(HttpClient httpClient) : IDashboardFileUploadClient
{
    private static readonly JsonSerializerOptions UploadReplyJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static contract =>
                {
                    if (contract.Type == typeof(ManagedFileCreateResult) || contract.Type == typeof(ManagedFileUploadAdmissionResult))
                        contract.Properties.Single(property => property.Name == "outcome").IsRequired = true;
                    else if (contract.Type == typeof(ManagedTransferSessionResult))
                        contract.Properties.Single(property => property.Name == "operation").IsRequired = true;
                }
            }
        }
    };

    public async Task<ManagedFileUploadAdmissionResult> AdmitAsync(AdmitManagedFileUploadRequest request, DashboardExportAccount account,
        CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/files/uploads/admission") { Content = JsonContent.Create(request) };
        return await SendAsync<ManagedFileUploadAdmissionResult>(message, account, ct, UploadReplyJson);
    }

    public async Task<ManagedTransferMutationResult> WriteChunkAsync(Guid sessionId, string capability, long revision, string requestId, int index,
        string sha256, Stream content, int length, DashboardExportAccount account, CancellationToken ct)
    {
        using var message = CreateTransferRequest(HttpMethod.Put, sessionId, FormattableString.Invariant($"chunks/{index}"), capability, revision, requestId);
        message.Headers.Add("X-Content-SHA256", sha256);
        message.Content = new StreamContent(content);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        message.Content.Headers.ContentLength = length;
        return await SendAsync<ManagedTransferMutationResult>(message, account, ct);
    }

    public async Task<ManagedUploadStatusResult> ReadStatusAsync(Guid sessionId, string capability, DashboardExportAccount account,
        CancellationToken ct)
    {
        using var message = CreateTransferRequest(HttpMethod.Get, sessionId, "status?limit=1", capability);
        return await SendAsync<ManagedUploadStatusResult>(message, account, ct);
    }

    public async Task CancelAsync(Guid sessionId, string capability, DashboardExportAccount account, CancellationToken ct)
    {
        using var message = CreateTransferRequest(HttpMethod.Post, sessionId, "cancel", capability);
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new HttpRequestException("Managed file upload cancellation was not confirmed.", inner: null, response.StatusCode);
    }

    public async Task<ManagedTransferMutationResult> CompleteAsync(Guid sessionId, string capability, long revision, string requestId,
        DashboardExportAccount account, CancellationToken ct)
    {
        using var message = CreateTransferRequest(HttpMethod.Post, sessionId, "complete", capability, revision, requestId);
        return await SendAsync<ManagedTransferMutationResult>(message, account, ct);
    }

    public async Task<ManagedFileCreateResult> RegisterAsync(CreateManagedFileRequest request, DashboardExportAccount account, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/files") { Content = JsonContent.Create(request) };
        return await SendAsync<ManagedFileCreateResult>(message, account, ct, UploadReplyJson);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage message, DashboardExportAccount account, CancellationToken ct,
        JsonSerializerOptions? responseJson = null)
        where T : class
    {
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Managed file upload was not accepted.", inner: null, response.StatusCode);

        T? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<T>(responseJson, ct);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            result = null;
        }
        return result ?? throw new HttpRequestException("Managed file upload returned no usable result.");
    }

    private static HttpRequestMessage CreateTransferRequest(HttpMethod method, Guid sessionId, string action, string capability,
        long? revision = null, string? requestId = null)
    {
        var message = new HttpRequestMessage(method, $"/api/transfers/{sessionId:D}/{action}");
        message.Headers.Add("X-ContextHub-Capability", capability);
        if (revision.HasValue) message.Headers.Add("X-Transfer-Revision", revision.Value.ToString(CultureInfo.InvariantCulture));
        if (requestId is not null) message.Headers.Add("X-Request-Id", requestId);
        return message;
    }
}
