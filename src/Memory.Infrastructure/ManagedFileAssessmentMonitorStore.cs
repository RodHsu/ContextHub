using Memory.Application;
using Memory.Domain;
using Npgsql;

namespace Memory.Infrastructure;

internal sealed class NpgsqlManagedFileAssessmentMonitorStore(NpgsqlDataSource dataSource) : IManagedFileAssessmentMonitorStore
{
    public async Task<ManagedFileAssessmentMonitorResult> ReadAsync(
        Guid tenantId, string projectKey, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT count(*) FILTER (WHERE reason_code = @applied),
                   count(*) FILTER (WHERE reason_code = @scanner_unavailable),
                   count(*) FILTER (WHERE reason_code = @parser_unsupported)
            FROM file_access_events
            WHERE tenant_id = @tenant
              AND public.project_identity_key(project_id) = @project
              AND created_at >= @from AND created_at < @to
              AND operation = @operation AND purpose = @purpose AND allowed
              AND reason_code IN (@applied, @scanner_unavailable, @parser_unsupported)
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = 5;
        command.Parameters.Add(new NpgsqlParameter<Guid>("tenant", tenantId));
        command.Parameters.Add(new NpgsqlParameter<string>("project", projectKey));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("from", CeilingToMicrosecond(fromUtc)));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("to", CeilingToMicrosecond(toUtc)));
        command.Parameters.Add(new NpgsqlParameter<string>("operation", FileOperation.SecurityRescan.ToString()));
        command.Parameters.Add(new NpgsqlParameter<string>("purpose", ManagedFileAssessmentEventCodes.Purpose));
        command.Parameters.Add(new NpgsqlParameter<string>("applied", ManagedFileAssessmentEventCodes.Applied));
        command.Parameters.Add(new NpgsqlParameter<string>("scanner_unavailable", ManagedFileAssessmentEventCodes.ScannerUnavailable));
        command.Parameters.Add(new NpgsqlParameter<string>("parser_unsupported", ManagedFileAssessmentEventCodes.ParserUnsupported));
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        if (!await rows.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The assessment aggregation did not return counts.");

        return new(fromUtc, toUtc, rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2));
    }

    // PostgreSQL stores whole microseconds. Ceiling each boundary preserves both half-open comparisons.
    private static DateTimeOffset CeilingToMicrosecond(DateTimeOffset boundary)
    {
        var partial = boundary.UtcTicks % TimeSpan.TicksPerMicrosecond;
        return partial == 0 ? boundary : boundary.AddTicks(TimeSpan.TicksPerMicrosecond - partial);
    }
}
