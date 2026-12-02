using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memory.Application;
using Npgsql;
using NpgsqlTypes;

namespace Memory.Infrastructure;

public sealed class ManagedCiphertextAuditStateStore(NpgsqlDataSource dataSource) : IManagedCiphertextAuditStateStore
{
    private const short FormatVersion = 1;
    private static readonly TimeSpan MaximumLeaseDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumNextDelay = TimeSpan.FromDays(1);

    public async Task<ManagedCiphertextAuditLease?> TryAcquireAsync(TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        if (leaseDuration <= TimeSpan.Zero || leaseDuration > MaximumLeaseDuration)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        var token = Guid.NewGuid();
        // The migration creates the singleton, so every claimant competes for the same row.
        await using var command = dataSource.CreateCommand("""
            UPDATE authority.managed_ciphertext_audit_state
            SET lease_token = @token, lease_expires_at = clock_timestamp() + @lease_duration
            WHERE scope = 1 AND format_version = @format_version
                AND eligible_at <= clock_timestamp()
                AND (lease_token IS NULL OR lease_expires_at <= clock_timestamp())
            RETURNING progress::text
            """);
        command.Parameters.AddWithValue("token", NpgsqlDbType.Uuid, token);
        command.Parameters.AddWithValue("lease_duration", NpgsqlDbType.Interval, leaseDuration);
        command.Parameters.AddWithValue("format_version", NpgsqlDbType.Smallint, FormatVersion);

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;

        var progress = reader.IsDBNull(0) ? null : JsonSerializer.Deserialize(
            reader.GetString(0), ManagedCiphertextAuditStateJsonContext.Default.ManagedCiphertextAuditProgress)
            ?? throw new JsonException("Stored managed ciphertext audit progress is invalid.");
        ValidateProgress(progress);
        return new ManagedCiphertextAuditLease(token, progress);
    }

    public async Task<bool> SaveAsync(
        ManagedCiphertextAuditLease lease,
        ManagedCiphertextAuditProgress? progress,
        ManagedCiphertextAuditCompletion? completion,
        TimeSpan nextDelay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if ((progress is null) == (completion is null))
            throw new ArgumentException("Exactly one of progress and completion is required.");
        if (nextDelay < TimeSpan.Zero || nextDelay > MaximumNextDelay)
            throw new ArgumentOutOfRangeException(nameof(nextDelay));
        ValidateProgress(progress);

        await using var command = dataSource.CreateCommand("""
            UPDATE authority.managed_ciphertext_audit_state
            SET progress = @progress,
                last_completion = COALESCE(@completion, last_completion),
                last_completed_at = CASE WHEN @completion IS NOT NULL THEN clock_timestamp() ELSE last_completed_at END,
                eligible_at = clock_timestamp() + @next_delay,
                lease_token = NULL,
                lease_expires_at = NULL
            WHERE scope = 1 AND format_version = @format_version
                AND lease_token = @token AND lease_expires_at > clock_timestamp()
            """);
        var json = ManagedCiphertextAuditStateJsonContext.Default;
        command.Parameters.AddWithValue("progress", NpgsqlDbType.Jsonb,
            progress is null ? DBNull.Value : JsonSerializer.Serialize(progress, json.ManagedCiphertextAuditProgress));
        command.Parameters.AddWithValue("completion", NpgsqlDbType.Jsonb,
            completion is null ? DBNull.Value : JsonSerializer.Serialize(completion, json.ManagedCiphertextAuditCompletion));
        command.Parameters.AddWithValue("next_delay", NpgsqlDbType.Interval, nextDelay);
        command.Parameters.AddWithValue("token", NpgsqlDbType.Uuid, lease.Token);
        command.Parameters.AddWithValue("format_version", NpgsqlDbType.Smallint, FormatVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void ValidateProgress(ManagedCiphertextAuditProgress? progress)
    {
        if (progress is null) return;
        var position = progress.Position;
        if (position.NextChunkIndex < 0 ||
            ((position.CurrentObjectId is null) != (position.LayoutWitness is null)) ||
            (position.CurrentObjectId is null && position.NextChunkIndex != 0) ||
            (position.UpperObjectId is null && (position.AfterObjectId is not null || position.CurrentObjectId is not null)) ||
            (position.LayoutWitness is { } witness && (witness.Length != 64 || !witness.All(char.IsAsciiHexDigitLower))))
            throw new ArgumentException("Managed ciphertext audit progress does not contain a valid continuation.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ManagedCiphertextAuditProgress))]
[JsonSerializable(typeof(ManagedCiphertextAuditCompletion))]
internal sealed partial class ManagedCiphertextAuditStateJsonContext : JsonSerializerContext;
