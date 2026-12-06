using System.Collections;
using System.Data;
using System.Diagnostics.Metrics;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Query;

namespace Memory.UnitTests;

public sealed class ManagedStorageSecurityTests
{
    [Fact]
    public void Key_authority_should_authenticate_context_and_rewrap_without_changing_the_dek()
    {
        var settings = new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "kek-2026-01",
            Keys =
            {
                ["kek-2026-01"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["kek-2026-02"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        };
        var authority = new AesGcmManagedFileKeyAuthority(Options.Create(settings));
        var objectId = Guid.NewGuid();
        var dek = RandomNumberGenerator.GetBytes(32);

        var wrapped = authority.Wrap(objectId, 1, dek);
        authority.Unwrap(objectId, 1, wrapped).Should().Equal(dek);
        var wrongObject = () => authority.Unwrap(Guid.NewGuid(), 1, wrapped);
        wrongObject.Should().Throw<CryptographicException>();
        var wrongGeneration = () => authority.Unwrap(objectId, 2, wrapped);
        wrongGeneration.Should().Throw<CryptographicException>();
        var missingKeyAuthority = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
        {
            CurrentKeyId = "future",
            Keys = { ["future"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        var missingHistoricalKey = () => missingKeyAuthority.Unwrap(objectId, 1, wrapped);
        missingHistoricalKey.Should().Throw<CryptographicException>();

        settings.CurrentKeyId = "kek-2026-02";
        var rewrapped = authority.Rewrap(objectId, 1, wrapped);
        rewrapped.KeyId.Should().Be("kek-2026-02");
        rewrapped.Ciphertext.Should().NotEqual(wrapped.Ciphertext);
        authority.Unwrap(objectId, 1, rewrapped).Should().Equal(dek);
    }

    [Fact]
    public async Task Object_store_should_persist_only_caller_supplied_opaque_bytes_and_reject_path_injection()
    {
        var root = Path.Combine(Path.GetTempPath(), "contexthub-managed-store-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root }));
            var storageId = new string('a', 64);
            var opaque = RandomNumberGenerator.GetBytes(1024);
            await store.PutChunkAsync(storageId, 0, opaque, CancellationToken.None);
            var destination = new byte[opaque.Length];
            (await store.ReadChunkAsync(storageId, 0, destination, CancellationToken.None)).Should().Be(opaque.Length);
            destination.Should().Equal(opaque);
            (await store.ChunkExistsAsync(storageId, 0, CancellationToken.None)).Should().BeTrue();

            var traversal = () => store.PutChunkAsync("../provider-bucket", 0, opaque, CancellationToken.None);
            await traversal.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Object_store_should_distinguish_missing_chunks_unavailable_roots_and_integrity_failures()
    {
        var root = Directory.CreateTempSubdirectory("contexthub-managed-store-tests-");
        try
        {
            var store = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions { Enabled = true, RootPath = root.FullName }));
            var unavailableStore = new FileSystemManagedObjectStore(Options.Create(new ManagedObjectStorageOptions
            {
                Enabled = true,
                RootPath = Path.Combine(root.FullName, "unavailable-root")
            }));
            var storageId = new string('b', 64);
            var destination = new byte[1];

            var missing = () => store.ReadChunkAsync(storageId, 0, destination, CancellationToken.None);
            var missingFailure = await missing.Should().ThrowExactlyAsync<FileNotFoundException>();
            missingFailure.Which.Message.Should().Be("Managed object content is unavailable.");

            var unavailable = () => unavailableStore.ReadChunkAsync(storageId, 0, destination, CancellationToken.None);
            var unavailableFailure = await unavailable.Should().ThrowExactlyAsync<IOException>();
            unavailableFailure.Which.Message.Should().Be("Managed object storage is unavailable.");
            unavailableFailure.Which.InnerException.Should().BeNull();

            await store.PutChunkAsync(storageId, 0, new byte[2], CancellationToken.None);
            var oversized = () => store.ReadChunkAsync(storageId, 0, destination, CancellationToken.None);
            await oversized.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();

            var token = new CancellationToken(canceled: true);
            var canceled = () => unavailableStore.ReadChunkAsync(storageId, 0, destination, token);
            var cancellation = await canceled.Should().ThrowAsync<OperationCanceledException>();
            cancellation.Which.CancellationToken.Should().Be(token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void External_transfer_contracts_should_be_provider_opaque_and_agent_neutral()
    {
        var externalTypes = new[]
        {
            typeof(ManagedObjectRef),
            typeof(ManagedTransferSessionResult),
            typeof(CreateManagedUploadRequest),
            typeof(CreateManagedDownloadRequest),
            typeof(ManagedTransferMutationResult)
        };
        var forbidden = new[] { "provider", "vendor", "endpoint", "bucket", "container", "objectkey", "presigned", "directurl", "uri" };
        var names = externalTypes.SelectMany(type => type.GetProperties()).Select(property => property.Name.ToLowerInvariant()).ToArray();
        names.Should().NotContain(name => forbidden.Any(name.Contains));
        string.Join('|', names).Should().NotContain("chatgpt").And.NotContain("codex").And.NotContain("gemini");
    }

    [Fact]
    public void Multi_gib_layout_should_remain_chunk_bounded()
    {
        var options = new ManagedTransferOptions { ChunkBytes = 4 * 1024 * 1024, MaxObjectBytes = 5L * 1024 * 1024 * 1024 };
        var length = 4L * 1024 * 1024 * 1024 + 123;
        var chunkCount = checked((int)((length + options.NormalizedChunkBytes - 1) / options.NormalizedChunkBytes));
        chunkCount.Should().Be(1025);
        options.NormalizedChunkBytes.Should().Be(4 * 1024 * 1024);
        ((long)options.NormalizedMaxRangeBytes).Should().BeLessThan(length);
        options.NormalizedMaxBytesPerSecond.Should().Be(32L * 1024 * 1024);
    }

    [Fact]
    public async Task Non_file_domain_is_unavailable_to_an_existing_download_session()
    {
        var fixture = new RangeFixture();
        fixture.Object.SecurityDomain = ManagedObjectSecurityDomain.Secret;
        using var output = new MemoryStream();
        Func<Task> operation = () => fixture.CopyAsync(0, 1, output);

        await operation.Should().ThrowAsync<KeyNotFoundException>()
            .WithMessage("Managed object was not found.");
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        output.Length.Should().Be(0);
        fixture.Proxy.OperationReads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
    }

    [Theory]
    [InlineData(long.MaxValue, 1)]
    [InlineData(long.MaxValue - 5, 10)]
    [InlineData(long.MaxValue - 1, 2)]
    [InlineData(-1L, 1)]
    [InlineData(long.MinValue, 1)]
    [InlineData(0L, 0)]
    [InlineData(0L, -1)]
    [InlineData(0L, 65537)]
    [InlineData(100L, 1)]
    [InlineData(99L, 2)]
    [InlineData(101L, 1)]
    public async Task Invalid_range_is_rejected_before_key_content_stream_or_accounting_access(long offset, int length)
    {
        var fixture = new RangeFixture();
        using var output = new MemoryStream();
        Func<Task> operation = () => fixture.CopyAsync(offset, length, output);

        await operation.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Requested range is outside the authorized managed object boundary.");
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        output.Length.Should().Be(0);
        fixture.Proxy.OperationReads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
        fixture.Object.State.Should().Be(ManagedObjectState.Ready);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public async Task Invalid_stored_length_is_rejected_before_subtraction_or_content_access(long total)
    {
        var fixture = new RangeFixture();
        fixture.Object.PlaintextLength = total;
        using var output = new MemoryStream();

        await FluentActions.Awaiting(() => fixture.CopyAsync(0, 1, output))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Requested range is outside the authorized managed object boundary.");
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        output.Length.Should().Be(0);
        fixture.Proxy.OperationReads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
    }

    [Theory]
    [InlineData(0L, 100)]
    [InlineData(20L, 30)]
    [InlineData(99L, 1)]
    [InlineData(0L, 1)]
    public async Task Valid_range_including_exact_end_retains_plaintext_and_accounting(long offset, int length)
    {
        var fixture = new RangeFixture();
        using var output = new MemoryStream();

        (await fixture.CopyAsync(offset, length, output)).Should().Be(length);
        output.ToArray().Should().Equal(fixture.Content.Skip((int)offset).Take(length));
        fixture.Keys.Unwraps.Should().Be(1);
        fixture.Store.Reads.Should().Be(1);
        fixture.Proxy.Saves.Should().Be(1);
        fixture.Session.UsedBytes.Should().Be(length);
        fixture.Session.Revision.Should().Be(2);
        fixture.Operations.Should().ContainSingle().Which.BytesTransferred.Should().Be(length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\r\n")]
    public Task Invalid_range_request_identity_is_rejected_before_content_or_accounting(string? requestId)
        => AssertInvalidRangeRequestIdentityAsync(requestId!);

    [Fact]
    public Task Oversized_range_request_identity_is_rejected_before_content_or_accounting()
        => AssertInvalidRangeRequestIdentityAsync(new string('r', 201));

    private static async Task AssertInvalidRangeRequestIdentityAsync(string requestId)
    {
        var fixture = new RangeFixture();
        using var output = new MemoryStream();

        await FluentActions.Awaiting(() => fixture.CopyAsync(0, 1, output, requestId))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Transfer request identity is required and must not exceed 200 characters.");
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        output.Length.Should().Be(0);
        fixture.Proxy.OperationReads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
        fixture.Object.State.Should().Be(ManagedObjectState.Ready);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public async Task Valid_range_request_identity_boundaries_preserve_delivery_and_accounting(int identityLength)
    {
        var fixture = new RangeFixture();
        using var output = new MemoryStream();
        var requestId = new string('r', identityLength);

        (await fixture.CopyAsync(0, 1, output, requestId)).Should().Be(1);
        output.ToArray().Should().Equal(fixture.Content.Take(1));
        fixture.Keys.Unwraps.Should().Be(1);
        fixture.Store.Reads.Should().Be(1);
        fixture.Proxy.Saves.Should().Be(1);
        fixture.Session.UsedBytes.Should().Be(1);
        fixture.Session.Revision.Should().Be(2);
        fixture.Operations.Should().ContainSingle().Which.RequestId.Should().Be(requestId);
    }

    [Fact]
    public async Task Admitted_range_completes_accounting_when_capability_expires_during_delivery()
    {
        var fixture = new RangeFixture();
        using var output = new RangeOutput(() => fixture.Clock.UtcNow = fixture.Session.ExpiresAt);

        (await fixture.CopyAsync(0, fixture.Content.Length, output)).Should().Be(fixture.Content.Length);

        output.ToArray().Should().Equal(fixture.Content);
        fixture.Clock.UtcNow.Should().Be(fixture.Session.ExpiresAt);
        fixture.Session.UsedBytes.Should().Be(fixture.Content.Length);
        fixture.Session.Revision.Should().Be(2);
        fixture.Operations.Should().ContainSingle().Which.BytesTransferred.Should().Be(fixture.Content.Length);
    }

    [Fact]
    public async Task Range_identity_keeps_existing_trimmed_length_and_stored_identity_rules()
    {
        var fixture = new RangeFixture();
        using var output = new MemoryStream();
        var trimmedId = new string('r', 200);

        (await fixture.CopyAsync(0, 1, output, " " + trimmedId + " ")).Should().Be(1);
        output.ToArray().Should().Equal(fixture.Content.Take(1));
        fixture.Operations.Should().ContainSingle().Which.RequestId.Should().Be(trimmedId);
        fixture.Proxy.Saves.Should().Be(1);
        fixture.Session.UsedBytes.Should().Be(1);
        fixture.Session.Revision.Should().Be(2);
    }

    [Theory]
    [InlineData("consumed-range")]
    [InlineData(" consumed-range ")]
    [InlineData("\tconsumed-range\r\n")]
    public async Task Same_session_consumed_range_identity_is_rejected_before_content_or_accounting(string requestId)
    {
        var fixture = new RangeFixture();
        var original = new ManagedTransferOperationRecord
        {
            SessionId = fixture.Session.Id,
            RequestId = "consumed-range",
            RequestHash = "synthetic-prior-range-hash",
            BytesTransferred = 7,
            CreatedAt = DateTimeOffset.UnixEpoch
        };
        fixture.Operations.Add(original);
        using var output = new MemoryStream();

        await FluentActions.Awaiting(() => fixture.CopyAsync(0, 1, output, requestId))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Download request identity has already been consumed.");
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        output.Length.Should().Be(0);
        fixture.Proxy.OperationReads.Should().Be(1);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
        fixture.Object.State.Should().Be(ManagedObjectState.Ready);
        fixture.Operations.Should().ContainSingle().Which.Should().BeSameAs(original);
        original.RequestId.Should().Be("consumed-range");
        original.RequestHash.Should().Be("synthetic-prior-range-hash");
        original.BytesTransferred.Should().Be(7);
    }

    [Fact]
    public async Task Range_identity_does_not_gain_case_folding()
    {
        var fixture = new RangeFixture();
        fixture.Operations.Add(new ManagedTransferOperationRecord
        {
            SessionId = fixture.Session.Id,
            RequestId = "consumed-range"
        });
        using var output = new MemoryStream();

        (await fixture.CopyAsync(0, 1, output, "CONSUMED-RANGE")).Should().Be(1);
        output.ToArray().Should().Equal(fixture.Content.Take(1));
        fixture.Keys.Unwraps.Should().Be(1);
        fixture.Store.Reads.Should().Be(1);
        fixture.Proxy.Saves.Should().Be(1);
        fixture.Session.UsedBytes.Should().Be(1);
        fixture.Session.Revision.Should().Be(2);
        fixture.Operations.Should().HaveCount(2);
        fixture.Operations[1].SessionId.Should().Be(fixture.Session.Id);
        fixture.Operations[1].RequestId.Should().Be("CONSUMED-RANGE");
    }

    [Fact]
    public async Task Consumed_range_identity_in_other_session_does_not_block_current_session()
    {
        var fixture = new RangeFixture();
        fixture.Operations.Add(new ManagedTransferOperationRecord
        {
            SessionId = Guid.NewGuid(),
            RequestId = "consumed-range"
        });
        using var output = new MemoryStream();

        (await fixture.CopyAsync(0, 1, output, " consumed-range ")).Should().Be(1);
        output.ToArray().Should().Equal(fixture.Content.Take(1));
        fixture.Keys.Unwraps.Should().Be(1);
        fixture.Store.Reads.Should().Be(1);
        fixture.Proxy.Saves.Should().Be(1);
        fixture.Session.UsedBytes.Should().Be(1);
        fixture.Session.Revision.Should().Be(2);
        fixture.Operations.Should().HaveCount(2);
        fixture.Operations[1].SessionId.Should().Be(fixture.Session.Id);
        fixture.Operations[1].RequestId.Should().Be("consumed-range");
    }

    // Seed a receipt to exercise lookup and guards. The integration suite establishes
    // commit and replay with persistent state.
    [Theory]
    [InlineData(false, "lookup-id")]
    [InlineData(false, " \tlookup-id\r\n ")]
    [InlineData(true, "lookup-id")]
    [InlineData(true, " \tlookup-id\r\n ")]
    public async Task Upload_and_complete_lookup_uses_existing_trimmed_storage_identity(bool complete, string requestId)
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        var original = fixture.AddUploadLookupRecord(complete, matchingHash: true);

        var result = await fixture.UploadAsync(complete, requestId);

        result.Should().Be(new ManagedTransferMutationResult(fixture.Session.Id, 2, original.BytesTransferred, true));
        AssertUploadLookupHasNoWrites(fixture, original);
        fixture.Proxy.OperationReads.Should().Be(1);
    }

    [Theory]
    [InlineData(false, "lookup-id")]
    [InlineData(false, " lookup-id ")]
    [InlineData(true, "lookup-id")]
    [InlineData(true, " lookup-id ")]
    public async Task Upload_and_complete_identity_lookup_keeps_original_hash_mismatch_rejection(bool complete, string requestId)
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        var original = fixture.AddUploadLookupRecord(complete, matchingHash: false);

        await FluentActions.Awaiting(() => fixture.UploadAsync(complete, requestId))
            .Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("Transfer request identity replay does not match the original operation.");
        AssertUploadLookupHasNoWrites(fixture, original);
        fixture.Proxy.OperationReads.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unrecorded_upload_identity_does_not_bypass_expected_revision_gate(bool complete)
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        var original = fixture.AddUploadLookupRecord(complete, matchingHash: true);

        await FluentActions.Awaiting(() => fixture.UploadAsync(complete, "unrecorded", fixture.Session.Revision + 1))
            .Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("Transfer capability revision is stale.");
        AssertUploadLookupHasNoWrites(fixture, original);
        fixture.Proxy.OperationReads.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completed_upload_session_replays_only_a_recorded_identity(bool complete)
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        var original = fixture.AddUploadLookupRecord(complete, matchingHash: true);
        fixture.Session.State = ManagedTransferSessionState.Completed;

        var replay = await fixture.UploadAsync(complete, " lookup-id ");
        replay.Should().Be(new ManagedTransferMutationResult(fixture.Session.Id, 2, original.BytesTransferred, true));

        await FluentActions.Awaiting(() => fixture.UploadAsync(complete, "unrecorded"))
            .Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("Transfer capability is not active.");
        AssertUploadLookupHasNoWrites(fixture, original);
        fixture.Session.State.Should().Be(ManagedTransferSessionState.Completed);
        fixture.Proxy.OperationReads.Should().Be(2);
    }

    private static void AssertUploadLookupHasNoWrites(RangeFixture fixture, ManagedTransferOperationRecord original)
    {
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().ContainSingle().Which.Should().BeSameAs(original);
        original.RequestId.Should().Be("lookup-id");
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
        fixture.Object.State.Should().Be(ManagedObjectState.Ready);
    }


    [Theory]
    [InlineData(" export ", " export ")]
    [InlineData("export", "\texport\r\n")]
    [InlineData("\texport\r\n", "export")]
    public async Task Upload_initialization_rejects_consumed_key_with_the_stored_trimmed_purpose(string firstPurpose, string repeatedPurpose)
    {
        var fixture = new UploadInitFixture();
        var first = await fixture.CreateAsync(firstPurpose, " init-id ");

        await FluentActions.Awaiting(() => fixture.CreateAsync(repeatedPurpose, " init-id "))
            .Should().ThrowAsync<ManagedUploadInitializationConsumedException>()
            .WithMessage("The upload idempotency identity has already been consumed.");

        fixture.Proxy.Sessions.Should().ContainSingle().Which.Id.Should().Be(first.SessionId);
        fixture.Proxy.Objects.Should().ContainSingle().Which.Id.Should().Be(first.Object.ObjectId);
        fixture.Proxy.Sessions.Single().Purpose.Should().Be("export");
        fixture.Proxy.Records.Should().ContainSingle().Which.RequestId.Should().Be(" init-id ");
        fixture.Proxy.Records.Single().RequestHash.Should().Be(Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('|', "create-upload", "ContextHub", "100", firstPurpose)))).ToLowerInvariant());
        fixture.Keys.Wraps.Should().Be(1);
        fixture.Proxy.Saves.Should().Be(1);
    }

    [Theory]
    [InlineData("export", "different-key")]
    [InlineData("export", "INIT-ID")]
    [InlineData("export", " init-id ")]
    [InlineData("Export", "init-id")]
    [InlineData("review", "init-id")]
    public async Task Upload_initialization_preserves_distinct_keys_and_case_sensitive_purposes(string nextPurpose, string nextKey)
    {
        var fixture = new UploadInitFixture();
        var first = await fixture.CreateAsync(" export ", "init-id");
        var next = await fixture.CreateAsync(nextPurpose, nextKey);

        next.SessionId.Should().NotBe(first.SessionId);
        next.Object.ObjectId.Should().NotBe(first.Object.ObjectId);
        fixture.Proxy.Sessions.Should().HaveCount(2);
        fixture.Proxy.Objects.Should().HaveCount(2);
        fixture.Proxy.Records.Should().HaveCount(2);
        fixture.Proxy.Sessions.Last().Purpose.Should().Be(nextPurpose.Trim());
        fixture.Keys.Wraps.Should().Be(2);
        fixture.Proxy.Saves.Should().Be(2);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("owner")]
    [InlineData("project")]
    public async Task Upload_initialization_keeps_consumed_identity_scoped_to_actor_and_project(string changedScope)
    {
        var fixture = new UploadInitFixture();
        var first = await fixture.CreateAsync(" export ", "init-id");
        if (changedScope == "tenant") fixture.Actor.Current = fixture.Actor.Current with { TenantId = Guid.NewGuid() };
        if (changedScope == "owner") fixture.Actor.Current = fixture.Actor.Current with { UserId = Guid.NewGuid() };
        var next = await fixture.CreateAsync(" export ", "init-id", changedScope == "project" ? "Other" : "ContextHub");

        next.SessionId.Should().NotBe(first.SessionId);
        fixture.Proxy.Sessions.Should().HaveCount(2);
        fixture.Proxy.Objects.Should().HaveCount(2);
        fixture.Proxy.Records.Should().HaveCount(2);
        fixture.Keys.Wraps.Should().Be(2);
        fixture.Proxy.Saves.Should().Be(2);
    }

    [Theory]
    [InlineData("missing-scope")]
    [InlineData("denied-project")]
    [InlineData("whitespace-purpose")]
    [InlineData("long-purpose")]
    [InlineData("whitespace-key")]
    [InlineData("invalid-length")]
    public async Task Upload_initialization_keeps_authorization_and_validation_before_lookup(string invalid)
    {
        var fixture = new UploadInitFixture();
        if (invalid == "missing-scope") fixture.Actor.Current = fixture.Actor.Current with { Scopes = [SecurityScopes.MemoryRead] };
        var purpose = invalid switch { "whitespace-purpose" => " \t ", "long-purpose" => new string('x', 201), _ => " export " };
        var key = invalid == "whitespace-key" ? " \t " : "init-id";
        var project = invalid == "denied-project" ? "Outside" : "ContextHub";
        Func<Task> operation = () => fixture.CreateAsync(purpose, key, project, invalid == "invalid-length" ? 0 : 100);

        if (invalid is "missing-scope" or "denied-project")
            await operation.Should().ThrowAsync<UnauthorizedAccessException>();
        else
            await operation.Should().ThrowAsync<InvalidOperationException>();

        fixture.Proxy.SessionReads.Should().Be(0);
        fixture.Proxy.Sessions.Should().BeEmpty();
        fixture.Proxy.Objects.Should().BeEmpty();
        fixture.Proxy.Records.Should().BeEmpty();
        fixture.Keys.Wraps.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
    }

    [Fact]
    public async Task Revocation_requires_write_scope_before_opening_a_transaction()
    {
        var fixture = new UploadInitFixture();
        fixture.Actor.Current = fixture.Actor.Current with { Scopes = [SecurityScopes.MemoryRead] };
        Func<Task> operation = () => fixture.RevokeAsync(Guid.NewGuid());

        await operation.Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("Scope 'memory:write' is required.");
        fixture.Proxy.Transactions.Should().Be(0);
        fixture.Proxy.SessionReads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
    }

    // Calls the real upload initializer and key authority. Persistence only links the
    // service-produced navigation records; it does not implement purpose/key matching.
    // These sources do not establish SQL translation, unique constraints or concurrency.
    private sealed class UploadInitFixture
    {
        public RequestActorAccessor Actor { get; } = new()
        {
            Current = new(Guid.NewGuid(), Guid.NewGuid(), "synthetic-upload-owner", TenantUserRole.Member,
                [SecurityScopes.MemoryWrite], ["ContextHub", "Other"], true)
        };
        public UploadInitDbProxy Proxy { get; }
        public UploadInitKeys Keys { get; }
        private readonly ManagedTransferService service;

        public UploadInitFixture()
        {
            var db = DispatchProxy.Create<IApplicationDbContext, UploadInitDbProxy>();
            Proxy = (UploadInitDbProxy)(object)db;
            Keys = new UploadInitKeys(new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
            {
                CurrentKeyId = "synthetic-upload-key",
                Keys = { ["synthetic-upload-key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
            })));
            service = new ManagedTransferService(db, Actor, new RangeClock(), new RangeStore([]), Keys, null!,
                Options.Create(new ManagedTransferOptions()));
        }

        public Task<ManagedTransferSessionResult> CreateAsync(string purpose, string key, string project = "ContextHub", long length = 100)
            => service.CreateUploadAsync(new(project, length, purpose, key), CancellationToken.None);

        public Task RevokeAsync(Guid sessionId) => service.RevokeAsync(sessionId, CancellationToken.None);
    }

    public class UploadInitDbProxy : DispatchProxy
    {
        public List<ManagedObject> Objects { get; } = [];
        public List<ManagedTransferSession> Sessions { get; } = [];
        public List<ManagedTransferOperationRecord> Records { get; } = [];
        public int SessionReads { get; private set; }
        public int Transactions { get; private set; }
        public int Saves { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_ManagedObjects": return new RangeSet<ManagedObject>(Objects);
                case "get_ManagedTransferSessions": SessionReads++; return new RangeSet<ManagedTransferSession>(Sessions);
                case "get_ManagedTransferOperationRecords": return new RangeSet<ManagedTransferOperationRecord>(Records);
                case "AcquireTransactionLockAsync": return Task.CompletedTask;
                case "ExecuteInTransactionAsync":
                    Transactions++;
                    return ((Func<CancellationToken, Task<ManagedTransferSessionResult>>)args![0]!)((CancellationToken)args[1]!);
                case "SaveChangesAsync":
                    ((CancellationToken)args![0]!).ThrowIfCancellationRequested();
                    foreach (var session in Sessions)
                    {
                        foreach (var operation in session.Operations)
                        {
                            operation.SessionId = session.Id;
                            if (!Records.Contains(operation)) Records.Add(operation);
                        }
                    }
                    Saves++;
                    return Task.FromResult(1);
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class UploadInitKeys(IManagedFileKeyAuthority inner) : IManagedFileKeyAuthority
    {
        public int Wraps { get; private set; }
        public WrappedManagedKey Wrap(Guid id, int generation, ReadOnlySpan<byte> key)
        {
            Wraps++;
            return inner.Wrap(id, generation, key);
        }
        public byte[] Unwrap(Guid id, int generation, WrappedManagedKey key) => throw new NotSupportedException();
        public WrappedManagedKey Rewrap(Guid id, int generation, WrappedManagedKey key) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task Provider_read_failures_are_opaque_and_never_consume_the_range(int faultIndex, bool permissionFault)
    {
        const string internalDetail = "synthetic-provider-location";
        var fixture = new RangeFixture(twoChunks: true);
        fixture.Store.FaultIndex = faultIndex;
        fixture.Store.Fault = permissionFault
            ? new UnauthorizedAccessException(internalDetail)
            : new IOException(internalDetail);
        var revision = fixture.Session.Revision;

        using var output = new MemoryStream();
        var action = () => fixture.CopyAsync(0, fixture.Content.Length, output);
        var failure = await action.Should().ThrowExactlyAsync<ManagedObjectReadUnavailableException>();
        failure.Which.Message.Should().Be("Managed object storage is unavailable for reading.");
        failure.Which.InnerException.Should().BeNull();
        output.ToArray().Should().Equal(fixture.Content.Take(faultIndex * fixture.Object.ChunkSize));
        fixture.Session.Revision.Should().Be(revision);
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
        fixture.Proxy.Saves.Should().Be(0);

        fixture.Store.Fault = null;
        using var retry = new MemoryStream();
        (await fixture.CopyAsync(0, fixture.Content.Length, retry)).Should().Be(fixture.Content.Length);
        retry.ToArray().Should().Equal(fixture.Content);
        fixture.Operations.Should().ContainSingle();
    }

    [Fact]
    public async Task Missing_integrity_and_cancellation_remain_distinct_without_accounting()
    {
        var fixture = new RangeFixture();
        fixture.Store.FaultIndex = 0;
        using var output = new MemoryStream();
        var action = () => fixture.CopyAsync(0, fixture.Content.Length, output);

        fixture.Store.Fault = new FileNotFoundException("synthetic-provider-location");
        var missing = await action.Should().ThrowExactlyAsync<ManagedObjectContentMissingException>();
        missing.Which.Message.Should().Be("Managed object content is unavailable.");
        missing.Which.InnerException.Should().BeNull();

        fixture.Store.Fault = null;
        var chunk = fixture.Object.Chunks.Single();
        var expectedHash = chunk.CiphertextSha256;
        chunk.CiphertextSha256 = new string('0', 64);
        var integrityFailure = await action.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();
        integrityFailure.Which.InnerException.Should().BeNull();
        chunk.CiphertextSha256 = expectedHash;

        chunk.AuthenticationTag[0] ^= 1;
        await action.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();
        chunk.AuthenticationTag[0] ^= 1;

        var readsBeforeInvalidKey = fixture.Store.Reads;
        fixture.Object.WrapTag[0] ^= 1;
        await action.Should().ThrowExactlyAsync<CryptographicException>();
        fixture.Object.WrapTag[0] ^= 1;
        fixture.Store.Reads.Should().Be(readsBeforeInvalidKey);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        fixture.Store.Fault = new OperationCanceledException(cancellation.Token);
        var cancelled = await action.Should().ThrowAsync<OperationCanceledException>();
        cancelled.Which.CancellationToken.Should().Be(cancellation.Token);
        output.Length.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
    }

    [Fact]
    public async Task The_issuing_account_can_read_upload_progress_and_retry_an_accepted_chunk()
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        fixture.Object.State = ManagedObjectState.Staged;
        fixture.Object.Chunks.Clear();
        fixture.Proxy.ChunkSet = new RangeSet<ManagedObjectChunk>([]);
        var revision = fixture.Session.Revision;

        var initial = await fixture.ReadStatusAsync();
        initial.Revision.Should().Be(revision);
        initial.CommittedChunkIndexes.Should().BeEmpty();

        var first = await fixture.UploadAsync(complete: false, "synthetic-owner-chunk", initial.Revision);
        var resumed = await fixture.ReadStatusAsync();
        resumed.Revision.Should().Be(first.Revision);
        resumed.UsedBytes.Should().Be(fixture.Content.Length);
        resumed.CommittedChunkIndexes.Should().Equal(0);

        var replay = await fixture.UploadAsync(complete: false, "synthetic-owner-chunk", initial.Revision);
        replay.Should().Be(first with { Replayed = true });
        fixture.Proxy.Saves.Should().Be(1);
        fixture.Store.Writes.Should().Be(1);
        fixture.Operations.Should().ContainSingle();
    }

    [Theory]
    [InlineData("other-owner")]
    [InlineData("other-admin")]
    [InlineData("other-service")]
    [InlineData("other-tenant")]
    public async Task Upload_capability_operations_require_the_issuing_tenant_and_user(string actorChange)
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        fixture.Object.State = ManagedObjectState.Staged;
        var issuer = fixture.Actor.Current;
        fixture.Actor.Current = actorChange switch
        {
            "other-owner" => issuer with { UserId = Guid.NewGuid(), Role = TenantUserRole.Owner },
            "other-admin" => issuer with { UserId = Guid.NewGuid(), Role = TenantUserRole.Admin },
            "other-service" => issuer with { UserId = Guid.NewGuid(), IsServiceActor = true },
            "other-tenant" => issuer with { TenantId = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(actorChange))
        };
        var revision = fixture.Session.Revision;
        const string unavailable = "Transfer capability is invalid.";

        await FluentActions.Awaiting(() => fixture.ReadStatusAsync())
            .Should().ThrowExactlyAsync<UnauthorizedAccessException>().WithMessage(unavailable);
        await FluentActions.Awaiting(() => fixture.UploadAsync(complete: false, "synthetic-denied-write", revision))
            .Should().ThrowExactlyAsync<UnauthorizedAccessException>().WithMessage(unavailable);
        await FluentActions.Awaiting(() => fixture.UploadAsync(complete: true, "synthetic-denied-complete", revision))
            .Should().ThrowExactlyAsync<UnauthorizedAccessException>().WithMessage(unavailable);

        fixture.Session.State.Should().Be(ManagedTransferSessionState.Active);
        fixture.Session.Revision.Should().Be(revision);
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Object.State.Should().Be(ManagedObjectState.Staged);
        fixture.Object.PlaintextSha256.Should().BeNull();
        fixture.Operations.Should().BeEmpty();
        fixture.Proxy.OperationReads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        fixture.Store.Writes.Should().Be(0);
    }

    [Fact]
    public async Task Transfer_metrics_count_new_upload_bytes_once_and_record_the_replay()
    {
        var fixture = new RangeFixture(ManagedTransferOperation.Upload);
        fixture.Object.State = ManagedObjectState.Staged;
        fixture.Object.Chunks.Clear();
        var revision = fixture.Session.Revision;
        using var metrics = new TransferMeasurements();

        var first = await fixture.UploadAsync(complete: false, "synthetic-upload", revision);
        var replay = await fixture.UploadAsync(complete: false, "synthetic-upload", revision);

        first.Replayed.Should().BeFalse();
        replay.Should().Be(first with { Replayed = true });
        fixture.Store.Writes.Should().Be(1);
        metrics.AssertAttempts("operation=upload_chunk,outcome=succeeded", "operation=upload_chunk,outcome=replayed");
        metrics.Committed.Should().Equal(new TransferMeasurement("committed.bytes", fixture.Content.Length, "operation=upload_chunk"));
    }

    [Fact]
    public async Task Transfer_metrics_omit_partial_and_cancelled_download_bytes()
    {
        var fixture = new RangeFixture(twoChunks: true);
        using var metrics = new TransferMeasurements();
        using var partialResult = new MemoryStream();
        fixture.Store.FaultIndex = 1;
        fixture.Store.Fault = new IOException("synthetic-private-provider-location");
        await FluentActions.Awaiting(() => fixture.CopyAsync(0, fixture.Content.Length, partialResult))
            .Should().ThrowExactlyAsync<ManagedObjectReadUnavailableException>();
        partialResult.Length.Should().Be(fixture.Object.ChunkSize);

        fixture.Store.Fault = null;
        using var cancellation = new CancellationTokenSource();
        using var cancelledResult = new RangeOutput(cancellation.Cancel);
        await FluentActions.Awaiting(() => fixture.CopyAsync(0, fixture.Content.Length, cancelledResult, cancellationToken: cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        cancelledResult.Length.Should().Be(fixture.Object.ChunkSize);

        using var timedOutResult = new RangeOutput(() => throw new TimeoutException());
        await FluentActions.Awaiting(() => fixture.CopyAsync(0, fixture.Content.Length, timedOutResult))
            .Should().ThrowExactlyAsync<TimeoutException>();
        timedOutResult.Length.Should().Be(fixture.Object.ChunkSize);
        fixture.Proxy.Saves.Should().Be(0);
        metrics.Committed.Should().BeEmpty();

        using var successfulResult = new MemoryStream();
        (await fixture.CopyAsync(0, fixture.Content.Length, successfulResult)).Should().Be(fixture.Content.Length);
        successfulResult.ToArray().Should().Equal(fixture.Content);
        metrics.AssertAttempts("operation=download_range,outcome=failed", "operation=download_range,outcome=cancelled",
            "operation=download_range,outcome=timeout", "operation=download_range,outcome=succeeded");
        metrics.Committed.Should().Equal(new TransferMeasurement("committed.bytes", fixture.Content.Length, "operation=download_range"));
    }

    [Fact]
    public async Task Transfer_metrics_do_not_assume_a_caller_owned_transaction_committed()
    {
        var fixture = new RangeFixture();
        fixture.Proxy.TransactionIsolationLevel = IsolationLevel.ReadCommitted;
        using var metrics = new TransferMeasurements();
        using var destination = new MemoryStream();

        (await fixture.CopyAsync(0, fixture.Content.Length, destination)).Should().Be(fixture.Content.Length);

        metrics.AssertAttempts("operation=download_range,outcome=succeeded");
        metrics.Committed.Should().BeEmpty();
    }

    [Theory]
    [InlineData(51, 33, 33)]
    [InlineData(50, 32, 32)]
    [InlineData(50, 33, 32)]
    public async Task Noncanonical_chunk_layout_rejects_the_whole_range_before_content_or_accounting(
        long plaintextOffset, int plaintextLength, int ciphertextLength)
    {
        var fixture = new RangeFixture(twoChunks: true, contentLength: 83);
        var chunk = fixture.Object.Chunks.Single(item => item.ChunkIndex == 1);
        chunk.PlaintextOffset = plaintextOffset;
        chunk.PlaintextLength = plaintextLength;
        chunk.CiphertextLength = ciphertextLength;
        var updatedAt = fixture.Session.UpdatedAt;
        using var metrics = new TransferMeasurements();
        using var destination = new MemoryStream();

        var read = () => fixture.CopyAsync(0, fixture.Content.Length, destination);
        await read.Should().ThrowExactlyAsync<ManagedObjectContentIntegrityException>();

        destination.Length.Should().Be(0);
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
        fixture.Session.UpdatedAt.Should().Be(updatedAt);
        metrics.AssertAttempts("operation=download_range,outcome=failed");
        metrics.Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_chunk_metadata_retains_its_failure_type_before_any_part_of_the_range_is_read()
    {
        var fixture = new RangeFixture(twoChunks: true);
        fixture.Proxy.ChunkSet = new RangeSet<ManagedObjectChunk>([fixture.Object.Chunks.Single(item => item.ChunkIndex == 0)]);
        using var destination = new MemoryStream();

        var read = () => fixture.CopyAsync(0, fixture.Content.Length, destination);
        await read.Should().ThrowExactlyAsync<CryptographicException>()
            .WithMessage("Managed object chunk metadata is incomplete.");

        destination.Length.Should().Be(0);
        fixture.Keys.Unwraps.Should().Be(0);
        fixture.Store.Reads.Should().Be(0);
        fixture.Proxy.Saves.Should().Be(0);
        fixture.Operations.Should().BeEmpty();
        fixture.Session.UsedBytes.Should().Be(0);
        fixture.Session.Revision.Should().Be(1);
    }

    [Theory]
    [InlineData(43, 40, 2)]
    [InlineData(50, 33, 1)]
    [InlineData(82, 1, 1)]
    public async Task Complete_range_can_include_the_partial_last_chunk_and_exact_object_end(int offset, int length, int expectedReads)
    {
        var fixture = new RangeFixture(twoChunks: true, contentLength: 83);
        using var destination = new MemoryStream();

        (await fixture.CopyAsync(offset, length, destination)).Should().Be(length);
        destination.ToArray().Should().Equal(fixture.Content.Skip(offset).Take(length));
        fixture.Store.Reads.Should().Be(expectedReads);
        fixture.Session.UsedBytes.Should().Be(length);
        fixture.Session.Revision.Should().Be(2);
        fixture.Operations.Should().ContainSingle().Which.BytesTransferred.Should().Be(length);
    }

    [Fact]
    public async Task Complete_range_does_not_read_or_validate_chunk_layout_outside_its_boundary()
    {
        var fixture = new RangeFixture(twoChunks: true, contentLength: 83);
        fixture.Object.Chunks.Single(item => item.ChunkIndex == 1).PlaintextOffset++;
        using var destination = new MemoryStream();

        (await fixture.CopyAsync(0, fixture.Object.ChunkSize, destination)).Should().Be(fixture.Object.ChunkSize);
        destination.ToArray().Should().Equal(fixture.Content.Take(fixture.Object.ChunkSize));
        fixture.Store.Reads.Should().Be(1);
        fixture.Operations.Should().ContainSingle().Which.BytesTransferred.Should().Be(fixture.Object.ChunkSize);
    }

    [Fact]
    public async Task Transfer_metrics_listener_failure_does_not_change_a_successful_transfer()
    {
        var fixture = new RangeFixture();
        using var metrics = new TransferMeasurements(() => throw new InvalidOperationException("synthetic telemetry error"));
        using var destination = new MemoryStream();

        (await fixture.CopyAsync(0, fixture.Content.Length, destination)).Should().Be(fixture.Content.Length);

        destination.ToArray().Should().Equal(fixture.Content);
        fixture.Operations.Should().ContainSingle();
        metrics.Attempts.Should().ContainSingle();
    }

    private sealed record TransferMeasurement(string Name, double Value, string Tags);

    private sealed class TransferMeasurements : IDisposable
    {
        private static readonly AsyncLocal<TransferMeasurements?> Current = new();
        private readonly TransferMeasurements? previous;
        private readonly MeterListener listener = new();
        private readonly List<TransferMeasurement> samples = [];
        private readonly Action? afterMeasurement;

        public TransferMeasurements(Action? afterMeasurement = null)
        {
            this.afterMeasurement = afterMeasurement;
            previous = Current.Value;
            Current.Value = this;
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == ManagedTransferMetrics.MeterName &&
                    instrument.Name.StartsWith(ManagedTransferMetrics.InstrumentPrefix, StringComparison.Ordinal))
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.Start();
        }

        public IReadOnlyList<TransferMeasurement> Attempts => samples.Where(sample => sample.Name == "attempts").ToArray();
        public IReadOnlyList<TransferMeasurement> Committed => samples.Where(sample => sample.Name == "committed.bytes").ToArray();

        public void AssertAttempts(params string[] expectedTags)
        {
            Attempts.Select(sample => sample.Tags).Should().Equal(expectedTags);
            Attempts.Should().OnlyContain(sample => sample.Value == 1);
            var durations = samples.Where(sample => sample.Name == "attempt.duration").ToArray();
            durations.Select(sample => sample.Tags).Should().Equal(expectedTags);
            durations.Should().OnlyContain(sample => sample.Value >= 0 && double.IsFinite(sample.Value));
            samples.Should().HaveCount(Attempts.Count + durations.Length + Committed.Count);
        }

        public void Dispose()
        {
            listener.Dispose();
            Current.Value = previous;
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (Current.Value != this)
                return;

            var dimensions = string.Join(',', tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"));
            samples.Add(new(instrument.Name[ManagedTransferMetrics.InstrumentPrefix.Length..], value, dimensions));
            afterMeasurement?.Invoke();
        }
    }

    // Exercises the production service with a valid capability and actual AES-GCM content.
    // Only persistence/transaction boundaries are in memory; no database or host service is used.
    private sealed class RangeFixture
    {
        private const string Bearer = "synthetic-range-capability";
        public byte[] Content { get; }
        public ManagedObject Object { get; }
        public ManagedTransferSession Session { get; }
        public List<ManagedTransferOperationRecord> Operations { get; } = [];
        public RangeDbProxy Proxy { get; }
        public RangeKeys Keys { get; }
        public RangeStore Store { get; }
        public RangeClock Clock { get; } = new();
        public RequestActorAccessor Actor { get; } = new();
        private readonly ManagedTransferService service;

        public RangeFixture(ManagedTransferOperation operation = ManagedTransferOperation.Download, bool twoChunks = false, int contentLength = 100)
        {
            Content = Enumerable.Range(0, contentLength).Select(value => (byte)value).ToArray();
            Actor.Current = new(Guid.NewGuid(), Guid.NewGuid(), "synthetic-range-reader", TenantUserRole.Member,
                [operation == ManagedTransferOperation.Upload ? SecurityScopes.MemoryWrite : SecurityScopes.MemoryRead], ["ContextHub"], true);
            var authority = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions
            {
                CurrentKeyId = "synthetic-range-key",
                Keys = { ["synthetic-range-key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
            }));
            Keys = new RangeKeys(authority);
            Object = new ManagedObject
            {
                TenantId = Actor.Current.TenantId,
                OwnerUserId = Actor.Current.UserId,
                ProjectId = "ContextHub",
                State = ManagedObjectState.Ready,
                PlaintextLength = Content.Length,
                ChunkSize = twoChunks ? 50 : 65536,
                ChunkCount = twoChunks ? 2 : 1,
                StorageId = "synthetic-range-object"
            };
            var dek = RandomNumberGenerator.GetBytes(32);
            var wrapped = authority.Wrap(Object.Id, Object.EncryptionGeneration, dek);
            Object.KeyId = wrapped.KeyId;
            Object.WrappedDek = wrapped.Ciphertext;
            Object.WrapNonce = wrapped.Nonce;
            Object.WrapTag = wrapped.Tag;
            var ciphertextChunks = new List<byte[]>();
            try
            {
                using var aes = new AesGcm(dek, 16);
                for (var index = 0; index < Object.ChunkCount; index++)
                {
                    var offset = index * Object.ChunkSize;
                    var length = Math.Min(Object.ChunkSize, Content.Length - offset);
                    var nonce = RandomNumberGenerator.GetBytes(12);
                    var tag = new byte[16];
                    var ciphertext = new byte[length];
                    var aad = Encoding.UTF8.GetBytes(string.Join('|', "ContextHub.ManagedFile", Object.EncryptionSchemaVersion,
                        Object.TenantId, Object.ProjectId, Object.Id, Object.EncryptionGeneration, index, length));
                    aes.Encrypt(nonce, Content.AsSpan(offset, length), ciphertext, tag, aad);
                    ciphertextChunks.Add(ciphertext);
                    Object.Chunks.Add(new ManagedObjectChunk
                    {
                        ManagedObjectId = Object.Id,
                        ChunkIndex = index,
                        PlaintextOffset = offset,
                        PlaintextLength = length,
                        CiphertextLength = ciphertext.Length,
                        Nonce = nonce,
                        AuthenticationTag = tag,
                        CiphertextSha256 = Convert.ToHexString(SHA256.HashData(ciphertext)).ToLowerInvariant()
                    });
                }
            }
            finally { CryptographicOperations.ZeroMemory(dek); }
            Store = new RangeStore(ciphertextChunks);
            Session = new ManagedTransferSession
            {
                ManagedObjectId = Object.Id,
                ManagedObject = Object,
                TenantId = Actor.Current.TenantId,
                OwnerUserId = Actor.Current.UserId,
                ProjectId = "ContextHub",
                Operation = operation,
                CapabilityHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Bearer))).ToLowerInvariant(),
                EncryptionGeneration = Object.EncryptionGeneration,
                MaxBytes = Content.Length,
                MaxBytesPerSecond = 65536,
                ExpiresAt = DateTimeOffset.UnixEpoch.AddMinutes(1),
                CreatedAt = DateTimeOffset.UnixEpoch
            };
            var db = DispatchProxy.Create<IApplicationDbContext, RangeDbProxy>();
            Proxy = (RangeDbProxy)(object)db;
            Proxy.ObjectSet = new RangeSet<ManagedObject>([Object]);
            Proxy.ChunkSet = new RangeSet<ManagedObjectChunk>(Object.Chunks.ToList());
            Proxy.SessionSet = new RangeSet<ManagedTransferSession>([Session]);
            Proxy.OperationSet = new RangeSet<ManagedTransferOperationRecord>(Operations);
            service = new ManagedTransferService(db, Actor, Clock, Store, Keys, null!,
                Options.Create(new ManagedTransferOptions { MaxRangeBytes = 65536 }));
        }

        public ManagedTransferOperationRecord AddUploadLookupRecord(bool complete, bool matchingHash)
        {
            var contentHash = Convert.ToHexString(SHA256.HashData(Content)).ToLowerInvariant();
            var values = complete
                ? new[] { "complete", Session.Id.ToString("D"), Session.Revision.ToString() }
                : new[] { "upload", Session.Id.ToString("D"), Session.Revision.ToString(), "0", contentHash };
            var operation = new ManagedTransferOperationRecord
            {
                SessionId = Session.Id,
                RequestId = "lookup-id",
                RequestHash = matchingHash
                    ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', values)))).ToLowerInvariant()
                    : new string('0', 64),
                BytesTransferred = complete ? 0 : Content.Length,
                CreatedAt = DateTimeOffset.UnixEpoch
            };
            Operations.Add(operation);
            return operation;
        }

        public Task<ManagedUploadStatusResult> ReadStatusAsync()
            => service.GetUploadStatusAsync(new(Session.Id, Bearer), default);

        public Task<ManagedTransferMutationResult> UploadAsync(bool complete, string requestId, long? expectedRevision = null)
            => complete
                ? service.CompleteUploadAsync(Session.Id, Bearer, expectedRevision ?? Session.Revision, requestId, default)
                : service.UploadChunkAsync(new(Session.Id, Bearer, expectedRevision ?? Session.Revision, requestId, 0,
                    Content.ToArray(), Convert.ToHexString(SHA256.HashData(Content)).ToLowerInvariant()), default);

        public Task<long> CopyAsync(long offset, int length, Stream output, string requestId = "synthetic-range-request",
            CancellationToken cancellationToken = default)
            => service.CopyRangeAsync(new(Session.Id, Bearer, Session.Revision, requestId, offset, length), output, cancellationToken);
    }

    public class RangeDbProxy : DispatchProxy
    {
        public DbSet<ManagedObject> ObjectSet { get; set; } = null!;
        public DbSet<ManagedObjectChunk> ChunkSet { get; set; } = null!;
        public DbSet<ManagedTransferSession> SessionSet { get; set; } = null!;
        public DbSet<ManagedTransferOperationRecord> OperationSet { get; set; } = null!;
        public int OperationReads { get; private set; }
        public int Saves { get; private set; }
        public IsolationLevel? TransactionIsolationLevel { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_ManagedObjects": return ObjectSet;
                case "get_ManagedObjectChunks": return ChunkSet;
                case "get_ManagedObjectReclaimClaims": return new RangeSet<ManagedObjectReclaimClaim>([]);
                case "get_FileVersions": return new RangeSet<FileVersion>([]);
                case "get_ManagedTransferSessions": return SessionSet;
                case "get_ManagedTransferOperationRecords": OperationReads++; return OperationSet;
                case "get_CurrentTransactionIsolationLevel": return TransactionIsolationLevel;
                case "AcquireTransactionLockAsync":
                case "AcquireSharedTransactionLockAsync": return Task.CompletedTask;
                case "TryAcquireTransactionLockAsync": return Task.FromResult(true);
                case "BeginTransactionAsync": return Task.FromResult<IApplicationTransaction>(new RangeTransaction());
                case "ExecuteInTransactionAsync":
                    return args![0] switch
                    {
                        Func<CancellationToken, Task<long>> range => range((CancellationToken)args[1]!),
                        Func<CancellationToken, Task<ManagedTransferMutationResult>> mutation => mutation((CancellationToken)args[1]!),
                        Func<CancellationToken, Task<ManagedUploadStatusResult>> status => status((CancellationToken)args[1]!),
                        _ => throw new NotSupportedException("Unexpected synthetic transaction result type.")
                    };
                case "SaveChangesAsync": Saves++; return Task.FromResult(1);
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class RangeTransaction : IApplicationTransaction
    {
        public bool OwnsTransaction => true;
        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RangeKeys(IManagedFileKeyAuthority inner) : IManagedFileKeyAuthority
    {
        public int Unwraps { get; private set; }
        public byte[] Unwrap(Guid id, int generation, WrappedManagedKey key) { Unwraps++; return inner.Unwrap(id, generation, key); }
        public WrappedManagedKey Wrap(Guid id, int generation, ReadOnlySpan<byte> key) => throw new NotSupportedException();
        public WrappedManagedKey Rewrap(Guid id, int generation, WrappedManagedKey key) => throw new NotSupportedException();
    }

    private sealed class RangeStore(IReadOnlyList<byte[]> ciphertext) : IManagedObjectStore
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public int FaultIndex { get; set; } = -1;
        public Exception? Fault { get; set; }
        public Task<int> ReadChunkAsync(string id, int index, Memory<byte> destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            if (index == FaultIndex && Fault is not null)
                return Task.FromException<int>(Fault);
            ciphertext[index].AsMemory().CopyTo(destination);
            return Task.FromResult(ciphertext[index].Length);
        }
        public Task PutChunkAsync(string id, int index, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes++;
            return Task.CompletedTask;
        }
        public Task PutChunkAsync(ManagedChunkAddress address, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
            => PutChunkAsync(address.StorageId, address.ChunkIndex, value, cancellationToken);
        public Task<bool> ChunkExistsAsync(string id, int index, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteObjectAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RangeClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;
    }

    private sealed class RangeOutput(Action afterWrite) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            afterWrite();
        }
    }

    private sealed class RangeSet<T>(List<T> values) : DbSet<T>, IQueryable<T>, IAsyncEnumerable<T> where T : class
    {
        private readonly RangeQuery<T> query = new(values);
        public override Microsoft.EntityFrameworkCore.Metadata.IEntityType EntityType => throw new NotSupportedException();
        Type IQueryable.ElementType => typeof(T);
        Expression IQueryable.Expression => ((IQueryable<T>)query).Expression;
        IQueryProvider IQueryable.Provider => new RangeProvider(query);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => values.GetEnumerator();
        public override IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken ct = default) => new RangeEnumerator<T>(values.GetEnumerator(), ct);
        public override ValueTask<EntityEntry<T>> AddAsync(T entity, CancellationToken ct = default)
        { ct.ThrowIfCancellationRequested(); values.Add(entity); return ValueTask.FromResult<EntityEntry<T>>(null!); }
    }

    private sealed class RangeQuery<T> : EnumerableQuery<T>, IAsyncEnumerable<T>, IQueryable<T>
    {
        public RangeQuery(IEnumerable<T> values) : base(values) { }
        public RangeQuery(Expression expression) : base(expression) { }
        IQueryProvider IQueryable.Provider => new RangeProvider(this);
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken ct = default) => new RangeEnumerator<T>(this.AsEnumerable().GetEnumerator(), ct);
    }

    private sealed class RangeProperties : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType != typeof(EF) || node.Method.Name != nameof(EF.Property)) return base.VisitMethodCall(node);
            var target = Visit(node.Arguments[0]);
            while (target is UnaryExpression { NodeType: ExpressionType.Convert } conversion) target = conversion.Operand;
            return Expression.Property(target, (string)((ConstantExpression)node.Arguments[1]).Value!);
        }
    }

    private sealed class RangeProvider(IQueryProvider inner) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression) => (IQueryable)Activator.CreateInstance(typeof(RangeQuery<>).MakeGenericType(expression.Type.GetGenericArguments()[0]), new RangeProperties().Visit(expression))!;
        public IQueryable<T> CreateQuery<T>(Expression expression) => new RangeQuery<T>(new RangeProperties().Visit(expression));
        public object? Execute(Expression expression) => inner.Execute(new RangeProperties().Visit(expression));
        public TResult Execute<TResult>(Expression expression) => inner.Execute<TResult>(new RangeProperties().Visit(expression));
        public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var resultType = typeof(TResult).GetGenericArguments()[0];
            var execute = typeof(IQueryProvider).GetMethods().Single(method => method.Name == nameof(Execute) && method.IsGenericMethod);
            var result = execute.MakeGenericMethod(resultType).Invoke(inner, [new RangeProperties().Visit(expression)]);
            return (TResult)typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType).Invoke(null, [result])!;
        }
    }

    private sealed class RangeEnumerator<T>(IEnumerator<T> inner, CancellationToken ct) : IAsyncEnumerator<T>
    {
        public T Current => inner.Current;
        public ValueTask DisposeAsync() { inner.Dispose(); return ValueTask.CompletedTask; }
        public ValueTask<bool> MoveNextAsync() { ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(inner.MoveNext()); }
    }
}
