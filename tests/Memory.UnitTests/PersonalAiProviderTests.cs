using System.Net;
using System.Text.Json;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Memory.UnitTests;

public sealed class PersonalAiProviderTests
{
    private const string Origin = "https://assistant.example.test:9443";
    private const string TestKey = "synthetic-test-key";
    private static readonly PersonalAiSource Source = new(Guid.NewGuid(), "Memory", "PrivateProject", "Example", "Sample", "PrivateVersion");

    [Theory]
    [InlineData("OpenAI", "https://api.openai.com/v1/chat/completions", "Authorization", "max_completion_tokens")]
    [InlineData("LocalOpenAI", Origin + "/v1/chat/completions", "Authorization", "max_tokens")]
    [InlineData("Claude", "https://api.anthropic.com/v1/messages", "x-api-key", "max_tokens")]
    [InlineData("Gemini", "https://generativelanguage.googleapis.com/v1beta/models/test:generateContent", "x-goog-api-key", "maxOutputTokens")]
    [InlineData("Ollama", Origin + "/api/chat", "Authorization", "num_predict")]
    public async Task Sends_only_selected_content_and_reconciles_usage(string provider, string url, string header, string limit)
    {
        var settings = Settings(provider);
        using var client = new HttpClient(new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(url, request.RequestUri!.AbsoluteUri);
            Assert.Equal(header == "Authorization" ? "Bearer " + TestKey : TestKey, request.Headers.GetValues(header).Single());
            var body = await request.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(TestKey, body);
            Assert.DoesNotContain(Source.Version, body);
            Assert.DoesNotContain(Source.Project, body);
            Assert.Contains(Source.Content, body);
            Assert.Contains($"\"{limit}\":1024", body);
            var suggestion = new PersonalAiSuggestion(Source.Id, "Summary", "Sample summary", "More concise");
            return Reply(provider, JsonSerializer.Serialize(new { suggestions = new[] { suggestion } }, JsonSerializerOptions.Web));
        }));
        var adapter = Create(client, $"{provider}/test=1,3");
        var estimate = adapter.Estimate(settings, [Source]);
        var result = await adapter.AnalyzeAsync(settings, TestKey, [Source], default);

        Assert.True(estimate.Tokens > result.Tokens);
        Assert.True(estimate.Usd > result.Usd);
        Assert.Equal(15, result.Tokens);
        Assert.Equal(0.000025m, result.Usd);
        Assert.Equal("Sample summary", Assert.Single(result.Suggestions).Value);
    }

    [Fact]
    public async Task Test_probe_uses_fixed_content_and_can_omit_local_key()
    {
        using var client = new HttpClient(new Handler(async request =>
        {
            Assert.Null(request.Headers.Authorization);
            var payload = await request.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(Source.Content, payload);
            Assert.DoesNotContain("PrivateProject", payload);
            Assert.Contains("Return exactly", payload);
            return Reply("Ollama", """{"suggestions":[]}""");
        }));
        var settings = Settings("Ollama") with { Projects = [Source.Project] };
        var result = await Create(client).AnalyzeAsync(settings, null, [], default);
        Assert.Empty(result.Suggestions);
        Assert.Null(result.Usd);
    }

    [Theory]
    [InlineData("https://assistant.example.test:9443/path")]
    [InlineData("https://assistant.example.test:9444")]
    [InlineData("https://assistant.example.test.attacker.test:9443")]
    [InlineData("http://assistant.example.test:9443")]
    [InlineData("https://user@assistant.example.test:9443")]
    [InlineData("https://assistant.example.test:9443?x=value")]
    [InlineData("")]
    public void Rejects_destinations_outside_approved_origins(string endpoint)
    {
        using var client = new HttpClient();
        var provider = Create(client);
        var settings = Settings("LocalOpenAI") with { Endpoint = endpoint };
        Assert.Equal("endpoint_denied", Assert.Throws<PersonalAiException>(() => provider.Estimate(settings, [])).Message);
    }

    [Fact]
    public async Task Refuses_invalid_key_provider_model_and_mixed_projects_before_sending()
    {
        using var client = new HttpClient(new Handler(_ => throw new InvalidOperationException()));
        var provider = Create(client);
        var settings = Settings("OpenAI");
        Assert.Throws<PersonalAiException>(() => provider.Estimate(settings with { Model = "../test" }, []));
        Assert.Throws<PersonalAiException>(() => provider.Estimate(settings with { Provider = "Unknown" }, []));
        Assert.Throws<PersonalAiException>(() => provider.Estimate(settings with { Endpoint = Origin }, []));
        Assert.Throws<PersonalAiException>(() => provider.Estimate(settings, [Source, Source with { Id = Guid.NewGuid(), Project = "Other" }]));
        var error = await Assert.ThrowsAsync<PersonalAiException>(() => provider.AnalyzeAsync(settings, null, [], default));
        Assert.Equal("missing_key", error.Message);
        Assert.False(error.Uncertain);
    }

    [Theory]
    [InlineData("OpenAI/test=invalid,2")]
    [InlineData("OpenAI/test=1,2;OpenAI/test=3,4")]
    [InlineData("OpenAI/test=-1,2")]
    [InlineData("Claude/test=1,2")]
    public void Unknown_or_ambiguous_rates_are_not_free(string rates)
    {
        using var client = new HttpClient();
        Assert.Null(Create(client, rates).Estimate(Settings("OpenAI"), [Source]).Usd);
    }

    [Theory]
    [InlineData(429, "rate_limited", false)]
    [InlineData(401, "key_rejected", false)]
    [InlineData(503, "provider_error", true)]
    [InlineData(302, "provider_error", true)]
    public async Task Never_returns_response_details_or_implicitly_retries(int status, string code, bool uncertain)
    {
        int count = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            count++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(TestKey) });
        }));
        var error = await Assert.ThrowsAsync<PersonalAiException>(() =>
            Create(client).AnalyzeAsync(Settings("Claude"), TestKey, [Source], default));
        Assert.Equal(code, error.Message);
        Assert.Equal(uncertain, error.Uncertain);
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("Delete", true)]
    [InlineData("Preference", true)]
    [InlineData("Merge", true)]
    [InlineData("Summary", false)]
    public async Task Rejects_untrusted_actions_and_unrelated_identifiers(string action, bool own)
    {
        var item = new { id = own ? Source.Id : Guid.NewGuid(), action, value = "Text", reason = "Sample" };
        var json = JsonSerializer.Serialize(new { suggestions = new[] { item } });
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Reply("OpenAI", json))));
        var error = await Assert.ThrowsAsync<PersonalAiException>(() =>
            Create(client).AnalyzeAsync(Settings("OpenAI"), TestKey, [Source], default));
        Assert.Equal("invalid_reply", error.Message);
        Assert.True(error.Uncertain);
    }

    private static PersonalAiSettings Settings(string provider) => new()
    {
        Provider = provider,
        Model = "test",
        Endpoint = provider is "Ollama" or "LocalOpenAI" ? Origin : ""
    };

    private static PersonalAiProvider Create(HttpClient client, string? rates = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PersonalAi:LocalOrigins"] = Origin,
            ["PersonalAi:Rates"] = rates
        }).Build();
        return new(config, client);
    }

    private static HttpResponseMessage Reply(string provider, string text)
    {
        var message = new { content = text };
        object body = provider switch
        {
            "Ollama" => new { message, prompt_eval_count = 10, eval_count = 5 },
            "Claude" => new { content = new[] { new { text } }, usage = new { input_tokens = 10, output_tokens = 5 } },
            "Gemini" => new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text } } } } },
                usageMetadata = new { promptTokenCount = 10, totalTokenCount = 15 }
            },
            _ => new { choices = new[] { new { message } }, usage = new { prompt_tokens = 10, completion_tokens = 5 } }
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => reply(request);
    }
}
