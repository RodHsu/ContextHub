using System.Net;
using System.Text.Json;
using Memory.Application;

namespace Memory.Dashboard.Services;

public enum PersonalAiOperation { Read, Test, Preview, Save, Run, Pause, Revoke, Approve, Reject, Restore }

public sealed partial class ContextHubApiClient
{
    public async Task<PersonalAiState> PersonalAiAsync(PersonalAiOperation operation, DashboardExportAccount account,
        CancellationToken cancellationToken, PersonalAiSave? save = null, PersonalAiCommand? command = null, Guid? proposalId = null)
    {
        if (account?.SessionId is null)
            throw new UnauthorizedAccessException();

        const string root = "/api/personal-ai";
        var suffix = operation switch
        {
            PersonalAiOperation.Read => "",
            PersonalAiOperation.Test or PersonalAiOperation.Save or PersonalAiOperation.Preview when save is not null
                => "/" + operation.ToString().ToLowerInvariant(),
            PersonalAiOperation.Run or PersonalAiOperation.Pause or PersonalAiOperation.Revoke when command is not null
                => "/" + operation.ToString().ToLowerInvariant(),
            PersonalAiOperation.Approve or PersonalAiOperation.Reject or PersonalAiOperation.Restore
                when command is not null && proposalId is { } id && id != Guid.Empty
                => $"/proposals/{id:D}/{operation.ToString().ToLowerInvariant()}",
            _ => throw new ArgumentException("Incomplete personal AI operation.", nameof(operation))
        };
        using var message = new HttpRequestMessage(suffix.Length == 0 ? HttpMethod.Get : HttpMethod.Post, root + suffix);
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        message.Options.Set(DashboardExportAccount.RequireCookieSessionOption, true);
        message.Content = operation switch
        {
            PersonalAiOperation.Read => null,
            PersonalAiOperation.Preview => JsonContent.Create(save! with { ApiKey = null }),
            PersonalAiOperation.Save or PersonalAiOperation.Test => JsonContent.Create(save),
            _ => JsonContent.Create(command)
        };
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException();
        if (!response.IsSuccessStatusCode)
        {
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var failure = await response.Content.ReadFromJsonAsync<Failure>(cancellationToken);
                if (failure?.Error is "invalid_settings" or "version_conflict" or "invalid_connection" or "budget_exceeded"
                    or "stale_proposal" or "already_running" or "unavailable" or "invalid_model" or "model_rejected"
                    or "missing_key" or "invalid_key" or "key_rejected" or "endpoint_denied" or "provider_unreachable"
                    or "invalid_reply" or "rate_limited" or "provider_timeout" or "provider_error")
                    throw new PersonalAiException(failure.Error);
            }
            throw new HttpRequestException("Personal AI request failed.", null, response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<PersonalAiState>(cancellationToken) ?? throw new JsonException();
    }

    private sealed record Failure(string? Error);
}
