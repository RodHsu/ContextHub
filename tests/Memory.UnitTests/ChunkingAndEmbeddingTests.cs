using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Memory.UnitTests;

public sealed class ChunkingAndEmbeddingTests
{
    [Fact]
    public void Chunking_Splits_Long_Document_Into_Multiple_Chunks()
    {
        var service = new ChunkingService();
        var content = string.Join(
            Environment.NewLine + Environment.NewLine,
            Enumerable.Range(0, 12).Select(i => $"Section {i} " + string.Join(' ', Enumerable.Repeat("token", 60))));

        var chunks = service.Chunk(MemoryType.Fact, "document", content);

        Assert.True(chunks.Count > 1);
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(x => x.Index));
    }

    [Fact]
    public void Chunking_Should_Split_Long_Cjk_Paragraph_Without_Whitespace()
    {
        var service = new ChunkingService();
        var sentence = "這是一段沒有空白但會持續延伸的中文內容，用來模擬 tokenizer 實際上會切出很多 token 的情境。";
        var content = string.Concat(Enumerable.Repeat(sentence, 40));

        var chunks = service.Chunk(MemoryType.Fact, "document", content);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.True(ChunkingService.ApproximateTokenCount(chunk.Text) <= 360));
    }

    [Fact]
    public void Chunking_Should_Split_Oversized_Code_Block_By_Line()
    {
        var service = new ChunkingService();
        var longLine = "var payload = new { Name = \"ContextHub\", Description = \"" + new string('x', 200) + "\" };";
        var content = string.Join(Environment.NewLine, Enumerable.Repeat(longLine, 60));

        var chunks = service.Chunk(MemoryType.Artifact, "code/csharp", content);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.True(ChunkingService.ApproximateTokenCount(chunk.Text) <= 180));
    }

    [Fact]
    public async Task Deterministic_Embedding_Is_Stable_For_Same_Input()
    {
        var provider = new DeterministicEmbeddingProvider(Options.Create(new EmbeddingOptions
        {
            ModelKey = "deterministic-384",
            Dimensions = 384
        }));

        var first = await provider.EmbedAsync("NullReferenceException in worker pipeline", EmbeddingPurpose.Query, CancellationToken.None);
        var second = await provider.EmbedAsync("NullReferenceException in worker pipeline", EmbeddingPurpose.Query, CancellationToken.None);

        Assert.Equal(first.Values, second.Values);
        Assert.Equal(384, first.Values.Length);
    }

    [Fact]
    public async Task Deterministic_Embedding_Changes_When_Purpose_Changes()
    {
        var provider = new DeterministicEmbeddingProvider(Options.Create(new EmbeddingOptions
        {
            ModelKey = "deterministic-384",
            Dimensions = 384
        }));

        var document = await provider.EmbedAsync("worker null reference", EmbeddingPurpose.Document, CancellationToken.None);
        var query = await provider.EmbedAsync("worker null reference", EmbeddingPurpose.Query, CancellationToken.None);

        Assert.NotEqual(document.Values, query.Values);
    }

    [Fact]
    public async Task Deterministic_Embedding_Batch_Should_Preserve_Order()
    {
        var provider = new DeterministicEmbeddingProvider(Options.Create(new EmbeddingOptions
        {
            ModelKey = "deterministic-384",
            Dimensions = 384,
            InferenceThreads = 0,
            BatchSize = 8
        }));

        var batch = await provider.EmbedBatchAsync(
        [
            new BatchEmbeddingItem("worker null reference", EmbeddingPurpose.Document),
            new BatchEmbeddingItem("status endpoint", EmbeddingPurpose.Query)
        ], CancellationToken.None);

        Assert.Equal(2, batch.Count);
        Assert.Equal(384, batch[0].Values.Length);
        Assert.Equal(384, batch[1].Values.Length);
        Assert.NotEqual(batch[0].Values, batch[1].Values);
    }

    [Fact]
    public void Embedding_Profile_Resolver_Should_Resolve_Compact_Defaults()
    {
        var resolved = EmbeddingProfileResolver.Resolve(new EmbeddingOptions
        {
            Profile = "compact"
        });

        Assert.Equal("compact", resolved.Profile);
        Assert.Equal("intfloat/multilingual-e5-small", resolved.ModelId);
        Assert.Equal(384, resolved.Dimensions);
        Assert.Equal(512, resolved.MaxTokens);
        Assert.Equal(Math.Min(Environment.ProcessorCount, 6), resolved.InferenceThreads);
        Assert.Equal(8, resolved.BatchSize);
    }

    [Fact]
    public void Embedding_Profile_Resolver_Should_Respect_Overrides()
    {
        var resolved = EmbeddingProfileResolver.Resolve(new EmbeddingOptions
        {
            Profile = "balanced",
            Dimensions = 768,
            MaxTokens = 256,
            InferenceThreads = 6,
            BatchSize = 1
        });

        Assert.Equal("balanced", resolved.Profile);
        Assert.Equal("intfloat/multilingual-e5-base", resolved.ModelId);
        Assert.Equal(768, resolved.Dimensions);
        Assert.Equal(256, resolved.MaxTokens);
        Assert.Equal(6, resolved.InferenceThreads);
        Assert.Equal(1, resolved.BatchSize);
    }

    [Fact]
    public void Embedding_Profile_Resolver_Should_Auto_Resolve_Threads_And_Clamp_Batch_Size()
    {
        var resolved = EmbeddingProfileResolver.Resolve(new EmbeddingOptions
        {
            Profile = "balanced",
            InferenceThreads = 0,
            BatchSize = 64
        });

        Assert.Equal(Math.Min(Environment.ProcessorCount, 6), resolved.InferenceThreads);
        Assert.Equal(16, resolved.BatchSize);
    }

    [Fact]
    public async Task Http_Embedding_Provider_Should_Map_Batch_Response_In_Order()
    {
        var firstVector = new float[384];
        var secondVector = new float[384];
        firstVector[0] = secondVector[1] = 1f;
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/embed/batch", request.RequestUri!.AbsolutePath);
            var requestBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("\"purpose\":\"Document\"", requestBody);

            var payload = JsonSerializer.Serialize(new BatchEmbeddingServiceEmbedResponse(
                "intfloat/multilingual-e5-small",
                384,
                512,
                [
                    new BatchEmbeddingResult(5, false, firstVector),
                    new BatchEmbeddingResult(7, false, secondVector)
                ]));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
        });

        var factory = new StubHttpClientFactory(new HttpClient(handler)
        {
            BaseAddress = new Uri("http://embedding-service")
        });
        var telemetry = new RecordingEmbeddingUsageTelemetry();
        var provider = new HttpEmbeddingProvider(factory, Options.Create(new EmbeddingOptions
        {
            Provider = "Http",
            BaseUrl = "http://embedding-service",
            Profile = "compact",
            ModelKey = "intfloat/multilingual-e5-small",
            Dimensions = 384,
            MaxTokens = 512,
            BatchSize = 8,
            InferenceThreads = 4
        }), telemetry, NullLogger<HttpEmbeddingProvider>.Instance);

        var results = await provider.EmbedBatchAsync(
        [
            new BatchEmbeddingItem("first", EmbeddingPurpose.Document),
            new BatchEmbeddingItem("second", EmbeddingPurpose.Document)
        ], CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(firstVector, results[0].Values);
        Assert.Equal(secondVector, results[1].Values);
        Assert.Equal(2, telemetry.Items.Count);
        Assert.All(telemetry.Items, item =>
        {
            Assert.Equal("Http", item.Provider);
            Assert.Equal("compact", item.Profile);
            Assert.Equal(EmbeddingPurpose.Document, item.Purpose);
            Assert.Equal("unknown", item.SourceKind);
            Assert.Equal(512, item.MaxTokens);
            Assert.False(item.Truncated);
        });
    }

    [Theory]
    [InlineData("model", false)]
    [InlineData("dimensions", false)]
    [InlineData("tokens", false)]
    [InlineData("shape", false)]
    [InlineData("null", false)]
    [InlineData("model", true)]
    [InlineData("dimensions", true)]
    [InlineData("tokens", true)]
    [InlineData("shape", true)]
    [InlineData("null", true)]
    public async Task Http_embedding_rejects_mismatched_contract_before_usage_or_vectors_escape(string mismatch, bool batch)
    {
        var key = mismatch == "model" ? "model-v2" : "model-v1";
        var dimensions = mismatch == "dimensions" ? 383 : 384;
        var tokens = mismatch == "tokens" ? 256 : 512;
        var values = mismatch == "null" ? null : new float[mismatch == "shape" ? 383 : dimensions];
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(batch
                ? JsonSerializer.Serialize(new BatchEmbeddingServiceEmbedResponse(key, dimensions, tokens,
                    [new(4, false, new float[dimensions]), new(4, false, values!)]))
                : JsonSerializer.Serialize(new EmbeddingServiceEmbedResponse(key, dimensions, tokens, 4, false, values!)),
                System.Text.Encoding.UTF8, "application/json")
        });
        var telemetry = new RecordingEmbeddingUsageTelemetry();
        var provider = new HttpEmbeddingProvider(new StubHttpClientFactory(new HttpClient(handler)
        {
            BaseAddress = new Uri("http://embedding-service")
        }), Options.Create(new EmbeddingOptions { BaseUrl = "http://embedding-service", ModelKey = "model-v1", Dimensions = 384, MaxTokens = 512 }),
            telemetry, NullLogger<HttpEmbeddingProvider>.Instance);
        var embed = () => provider.EmbedBatchAsync(batch ? [new("first", EmbeddingPurpose.Query), new("second", EmbeddingPurpose.Query)]
            : [new("first", EmbeddingPurpose.Query)], default);
        await Assert.ThrowsAsync<InvalidOperationException>(embed);
        Assert.Empty(telemetry.Items);
    }

    [Fact]
    public async Task JobWorker_Should_Wait_For_Redis_Signal_When_No_Job_Is_Available()
    {
        var processor = new StubBackgroundJobProcessor();
        var cacheStore = new RecordingCacheVersionStore();
        using var worker = new JobWorker(processor, cacheStore, NullLogger<JobWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await cacheStore.WaitCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.True(cacheStore.WaitCallCount >= 1);
    }

    [Fact]
    public async Task JobWorker_Bounds_Idle_Polling_And_Resets_After_Signal_Or_Work()
    {
        // After the capped waits, a signal resets the delay. A job found on a fallback check resets it again.
        var processor = new StubBackgroundJobProcessor(jobFoundOnCall: 9);
        var cacheStore = new RecordingCacheVersionStore([false, false, false, false, false, true, false, false]);
        using var worker = new JobWorker(processor, cacheStore, NullLogger<JobWorker>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.StartAsync(deadline.Token);
        await cacheStore.WaitCalled.Task.WaitAsync(deadline.Token);
        await worker.StopAsync(deadline.Token);

        Assert.Equal([2d, 4d, 8d, 16d, 30d, 30d, 2d, 4d, 2d], cacheStore.Waits.Select(x => x.TotalSeconds));
        Assert.Equal(10, processor.CallCount);
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RecordingEmbeddingUsageTelemetry : IEmbeddingUsageTelemetry
    {
        public List<EmbeddingUsageTelemetryItem> Items { get; } = [];

        public Task RecordAsync(IReadOnlyList<EmbeddingUsageTelemetryItem> items, CancellationToken cancellationToken)
        {
            Items.AddRange(items);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<EmbeddingUsageWindowResult>> GetWindowsAsync(DateTimeOffset observedAtUtc, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<EmbeddingUsageWindowResult>>([]);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class StubBackgroundJobProcessor(int? jobFoundOnCall = null) : IBackgroundJobProcessor
    {
        public int CallCount { get; private set; }

        public Task<JobResult?> ProcessNextAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<JobResult?>(CallCount == jobFoundOnCall
                ? new(Guid.NewGuid(), MemoryJobType.Reindex, MemoryJobStatus.Completed, "{}", "", DateTimeOffset.UtcNow, null, null)
                : null);
        }
    }

    private sealed class RecordingCacheVersionStore(bool[]? immediateResults = null) : ICacheVersionStore
    {
        public TaskCompletionSource<bool> WaitCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<TimeSpan> Waits { get; } = [];
        public int WaitCallCount => Waits.Count;

        public Task<long> GetVersionAsync(CancellationToken cancellationToken) => Task.FromResult(1L);

        public Task<CacheVersionStamp> GetVersionStampAsync(
            IReadOnlyList<string> projectIds,
            ContextHubRequestActor actor,
            bool includeShared,
            CancellationToken cancellationToken)
            => Task.FromResult(new CacheVersionStamp("test", 1, 1, includeShared ? 1 : 0, 1, new Dictionary<string, long>()));

        public Task<long> IncrementAsync(CancellationToken cancellationToken) => Task.FromResult(2L);

        public Task<long> IncrementProjectAsync(string projectId, CancellationToken cancellationToken) => Task.FromResult(2L);

        public Task<long> IncrementUserAsync(ContextHubRequestActor actor, CancellationToken cancellationToken) => Task.FromResult(2L);

        public Task<long> IncrementSharedAsync(CancellationToken cancellationToken) => Task.FromResult(2L);

        public Task<long> IncrementSecurityAsync(CancellationToken cancellationToken) => Task.FromResult(2L);

        public Task<long> GetJobVersionAsync(CancellationToken cancellationToken) => Task.FromResult(1L);

        public Task<long> IncrementJobsAsync(CancellationToken cancellationToken) => Task.FromResult(2L);

        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken) => Task.FromResult<T?>(default);

        public Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PublishJobSignalAsync(Guid jobId, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<bool> WaitForJobSignalAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            Waits.Add(timeout);
            if (immediateResults is not null && WaitCallCount <= immediateResults.Length)
                return immediateResults[WaitCallCount - 1];

            WaitCalled.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return false;
        }
    }
}
