using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pgvector;
using Memory.Application;
using Memory.Domain;

namespace Memory.Infrastructure;

public sealed class NpgsqlSearchStore(NpgsqlDataSource dataSource, ILogger<NpgsqlSearchStore> logger, IRequestActorAccessor actorAccessor) : IHybridSearchStore, IVectorStore
{
    // UNION deduplicates definition identities, so redirect cycles terminate without producing an active target.
    private const string CanonicalTagDefinitionsSql = """
        WITH RECURSIVE matching_canonical_tags AS (
            SELECT d.id, d.tenant_id, d.owner_user_id, public.project_identity_key(d.project_id) AS project_key,
                   d.status, d.redirect_to_id
            FROM canonical_tag_definitions d
            WHERE d.status IN ('Active', 'Superseded')
              AND (cardinality(@project_ids) = 0 OR public.project_identity_key(d.project_id) = ANY(@project_ids))
              AND (@unscoped_actor OR (d.tenant_id = @tenant_id AND (@service_actor OR d.owner_user_id = @owner_user_id)))
              AND (d.normalized_name = @canonical_tag OR EXISTS (
                  SELECT 1
                  FROM canonical_tag_aliases a
                  WHERE a.definition_id = d.id
                    AND a.normalized_alias = @canonical_tag
                    AND a.tenant_id = d.tenant_id
                    AND a.owner_user_id = d.owner_user_id
                    AND public.project_identity_key(a.project_id) = public.project_identity_key(d.project_id)
              ))
            UNION
            SELECT d.id, d.tenant_id, d.owner_user_id, previous.project_key, d.status, d.redirect_to_id
            FROM matching_canonical_tags previous
            JOIN canonical_tag_definitions d ON d.id = previous.redirect_to_id
                AND d.tenant_id = previous.tenant_id
                AND d.owner_user_id = previous.owner_user_id
                AND public.project_identity_key(d.project_id) = previous.project_key
            WHERE previous.status = 'Superseded'
              AND d.status IN ('Active', 'Superseded')
        )
        """;

    private const string CanonicalTagMemoryPredicateSql = """
        AND i.status = 'Active'
        AND i.version > 0
        AND i.authority_state = 'Current'
        AND NOT i.is_read_only
        AND i.scope <> 'User'
        AND i.memory_type <> 'Preference'
        AND i.external_key <> 'system:project-information'
        AND EXISTS (
            SELECT 1
            FROM matching_canonical_tags d
            JOIN canonical_tag_bindings b ON b.definition_id = d.id
                AND b.tenant_id = d.tenant_id
                AND b.owner_user_id = d.owner_user_id
                AND public.project_identity_key(b.project_id) = d.project_key
            WHERE d.status = 'Active'
              AND d.tenant_id = i.tenant_id
              AND d.owner_user_id = i.owner_user_id
              AND d.project_key = public.project_identity_key(i.project_id)
              AND b.resource_type = 'Memory'
              AND b.resource_id = i.id::text
              AND b.status = 'Active'
        )
        """;

    public async Task<IReadOnlyList<ChunkSearchHit>> SearchKeywordChunksAsync(string query, int limit, MemorySearchScope scope, CancellationToken cancellationToken)
    {
        var tagged = scope.CanonicalTag is not null;
        var sql = $"""
            {(tagged ? CanonicalTagDefinitionsSql : string.Empty)}
            SELECT c.memory_item_id,
                   c.id,
                   ts_rank_cd(c.content_tsv, websearch_to_tsquery('simple', @query))::numeric AS score,
                   LEFT(c.chunk_text, 240) AS excerpt
            FROM memory_item_chunks c
            JOIN memory_items i ON i.id = c.memory_item_id
            WHERE c.content_tsv @@ websearch_to_tsquery('simple', @query)
              AND (cardinality(@project_ids) = 0 OR public.project_identity_key(i.project_id) = ANY(@project_ids))
              AND (@unscoped_actor OR (i.tenant_id = @tenant_id AND (@service_actor OR i.owner_user_id = @owner_user_id)))
            {(tagged ? CanonicalTagMemoryPredicateSql : string.Empty)}
            ORDER BY score DESC
            LIMIT @limit;
            """;

        var results = new List<ChunkSearchHit>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<string>("query", query));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", limit));
        command.Parameters.Add(new NpgsqlParameter<string[]>("project_ids", ProjectContext.IdentityKeys(scope.NormalizedProjectIds)));
        AddActorScope(command, actorAccessor.Current);
        AddCanonicalTag(command, scope.CanonicalTag);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new ChunkSearchHit(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetDecimal(2),
                reader.GetString(3)));
        }

        return results;
    }

    public async Task<IReadOnlyList<ChunkSearchHit>> SearchVectorChunksAsync(EmbeddingVector vector, int limit, MemorySearchScope scope, CancellationToken cancellationToken)
    {
        var tagged = scope.CanonicalTag is not null;
        // The arithmetic expression forces an exact distance sort over eligible rows instead of an HNSW shortlist.
        var distanceOrder = tagged ? "(v.embedding <=> @embedding) + 0.0, c.id" : "v.embedding <=> @embedding";
        var sql = $"""
            {(tagged ? CanonicalTagDefinitionsSql : string.Empty)}
            SELECT c.memory_item_id,
                   c.id,
                   (1 - (v.embedding <=> @embedding))::numeric AS score,
                   LEFT(c.chunk_text, 240) AS excerpt
            FROM memory_chunk_vectors v
            JOIN memory_item_chunks c ON c.id = v.chunk_id
            JOIN memory_items i ON i.id = c.memory_item_id
            WHERE v.model_key = @model_key
              AND v.status = 'Active'
              AND (cardinality(@project_ids) = 0 OR public.project_identity_key(i.project_id) = ANY(@project_ids))
              AND (@unscoped_actor OR (i.tenant_id = @tenant_id AND (@service_actor OR i.owner_user_id = @owner_user_id)))
            {(tagged ? CanonicalTagMemoryPredicateSql : string.Empty)}
            ORDER BY {distanceOrder}
            LIMIT @limit;
            """;

        var results = new List<ChunkSearchHit>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<Vector>("embedding", new Vector(vector.Values))
        {
            DataTypeName = "vector"
        });
        command.Parameters.Add(new NpgsqlParameter<string>("model_key", vector.ModelKey));
        command.Parameters.Add(new NpgsqlParameter<int>("limit", limit));
        command.Parameters.Add(new NpgsqlParameter<string[]>("project_ids", ProjectContext.IdentityKeys(scope.NormalizedProjectIds)));
        AddActorScope(command, actorAccessor.Current);
        AddCanonicalTag(command, scope.CanonicalTag);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new ChunkSearchHit(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetDecimal(2),
                    reader.GetString(3)));
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            logger.LogWarning(ex, "Vector search skipped because database tables are not ready.");
        }

        return results;
    }

    private static void AddCanonicalTag(NpgsqlCommand command, string? canonicalTag)
    {
        if (canonicalTag is not null)
        {
            command.Parameters.Add(new NpgsqlParameter<string>("canonical_tag", canonicalTag));
        }
    }

    private static void AddActorScope(NpgsqlCommand command, ContextHubRequestActor actor)
    {
        if (actor.IsAuthenticated && !actor.HasUser && !actor.IsServiceActor)
        {
            throw new UnauthorizedAccessException("Authenticated requests must resolve to a tenant user.");
        }

        // Snapshot the current actor per read: graph refresh temporarily enters a service scope.
        // Filter before LIMIT so higher scoring foreign chunks cannot consume eligible candidates.
        command.Parameters.Add(new NpgsqlParameter<bool>("unscoped_actor", !actor.HasUser));
        command.Parameters.Add(new NpgsqlParameter<bool>("service_actor", actor.IsServiceActor));
        command.Parameters.Add(new NpgsqlParameter<Guid>("tenant_id", actor.TenantId ?? Guid.Empty));
        command.Parameters.Add(new NpgsqlParameter<Guid>("owner_user_id", actor.UserId ?? Guid.Empty));
    }

    public async Task ReplaceChunkVectorAsync(Guid chunkId, EmbeddingVector vector, CancellationToken cancellationToken)
    {
        const string supersedeSql = """
            UPDATE memory_chunk_vectors
            SET status = 'Superseded'
            WHERE chunk_id = @chunk_id
              AND model_key = @model_key
              AND status = 'Active';
            """;

        const string insertSql = """
            INSERT INTO memory_chunk_vectors (id, chunk_id, model_key, dimension, status, embedding, created_at)
            VALUES (@id, @chunk_id, @model_key, @dimension, @status, @embedding, @created_at);
            """;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var supersede = connection.CreateCommand())
        {
            supersede.CommandText = supersedeSql;
            supersede.Transaction = transaction;
            supersede.Parameters.Add(new NpgsqlParameter<Guid>("chunk_id", chunkId));
            supersede.Parameters.Add(new NpgsqlParameter<string>("model_key", vector.ModelKey));
            await supersede.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = insertSql;
            insert.Transaction = transaction;
            insert.Parameters.Add(new NpgsqlParameter<Guid>("id", Guid.NewGuid()));
            insert.Parameters.Add(new NpgsqlParameter<Guid>("chunk_id", chunkId));
            insert.Parameters.Add(new NpgsqlParameter<string>("model_key", vector.ModelKey));
            insert.Parameters.Add(new NpgsqlParameter<int>("dimension", vector.Dimensions));
            insert.Parameters.Add(new NpgsqlParameter<string>("status", VectorStatus.Active.ToString()));
            insert.Parameters.Add(new NpgsqlParameter<Vector>("embedding", new Vector(vector.Values))
            {
                DataTypeName = "vector"
            });
            insert.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("created_at", DateTimeOffset.UtcNow));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
