using System.Text.Json;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Contracts.Runs;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    // Only a terminal task failure can explain an exhausted Run. Earlier retries may have recovered.
    private const string FailureJoin = """
        left join app_task_attempts f on f.id = (
            select a.id from app_task_attempts a
            join app_tasks t on t.id = a.task_id and t.run_id = a.run_id
            where r.state = 'failed' and r.completion_reason = 'task_attempts_exhausted'
              and a.run_id = r.id and a.state = 'failed' and t.state = 'failed'
              and a.attempt_number = t.attempt_count
            order by a.finished_at desc, a.id desc limit 1
        )
        """;

    private const string FailureColumns = """
        r.completion_reason, f.error_code, f.attempt_number, json_extract(f.completion_response, '$.failed_role')
        """;

    // Null metadata means an older Worker. A present object with no name must not borrow an earlier attempt.
    private const string FailureModelColumns = """
        case when r.state = 'failed' then
            case when f.id is not null then json_extract(f.completion_response, '$.generation_model')
                 else (select json_extract(e.payload, '$.generation_model') from app_run_events e
                       where e.run_id = r.id and e.event_type = 'run.failed.v1'
                       order by e.sequence desc limit 1) end
        end,
        case when r.state = 'failed' then (
            select json_group_object(role, model) from (
                select role, min(file_name) as model from app_run_model_usage
                where run_id = r.id group by role having count(distinct file_name) = 1
            )
        ) end
        """;

    public async Task<RunFailureV1?> ReadRunFailureAsync(string runId, CancellationToken cancellationToken)
    {
        const string sql = $"""
            select {FailureColumns}, m.models_json, {FailureModelColumns}
            from app_runs r
            left join app_role_model_settings m on m.version = r.role_model_version
            {FailureJoin}
            where r.id = @run and r.state = 'failed'
            """;
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@run", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? ReadFailure(reader, 0, "failed") : null;
        }
        catch (SqliteException ex) { throw Map(ex); }
    }

    private static RunFailureV1? ReadFailure(SqliteDataReader reader, int offset, string state, RoleModelsV1? roles = null)
    {
        if (state != "failed") return null;
        string? ModelFor(string role)
        {
            string? name;
            if (!reader.IsDBNull(offset + 5))
                name = JsonSerializer.Deserialize<GenerationModelV1>(reader.GetString(offset + 5))?.FileName;
            else
            {
                using var history = JsonDocument.Parse(reader.GetString(offset + 6));
                name = history.RootElement.TryGetProperty(role, out var file) ? file.GetString() : null;
            }
            return GenerationModelV1.ValidFileName(name) ? name : null;
        }

        var reason = reader.IsDBNull(offset) ? "" : reader.GetString(offset).ToUpperInvariant();
        if (reason != "TASK_ATTEMPTS_EXHAUSTED")
        {
            return reason switch
            {
                "PLANNER_INVALID_OUTPUT" or "PLANNER_RUNTIME_FAILED" or "PLANNER_REASONING_MODE_UNSUPPORTED"
                    => new("planner", reason, ModelName: ModelFor("planner")),
                "CRITIC_CONTEXT_TOO_LARGE" or "CRITIC_INVALID_OUTPUT" or "CRITIC_RUNTIME_FAILED"
                    or "CRITIC_REJECTED" or "REVISION_LIMIT_EXHAUSTED" => new("critic", reason, ModelName: ModelFor("critic")),
                "VERIFICATION_FAILED" => new("verifier", reason),
                "JUDGE_INVALID_OUTPUT" or "JUDGE_RUNTIME_FAILED" or "JUDGE_REJECTED" => new("judge", reason, ModelName: ModelFor("judge")),
                _ => new("unknown", "RUN_FAILED")
            };
        }

        if (reader.IsDBNull(offset + 2)) return new("unknown", reason);
        var error = reader.IsDBNull(offset + 1) ? "" : reader.GetString(offset + 1);
        var code = error is "MODEL_TIMEOUT" or "MODEL_INVALID_OUTPUT" or "MODEL_NOT_AVAILABLE"
            or "MODEL_RUNTIME_NOT_READY" or "MODEL_RUNTIME_NOT_CONFIGURED" or "MODEL_RUNTIME_UNAVAILABLE"
            or "MODEL_RUNTIME_REQUEST_REJECTED" or "MODEL_RUNTIME_AUTHENTICATION_FAILED"
            or "MODEL_REASONING_MODE_UNSUPPORTED" or "MODEL_ENDPOINT_REDIRECT_REJECTED"
            or "MODEL_STRUCTURED_OUTPUT_UNSUPPORTED" ? error : reason;
        var number = reader.GetInt32(offset + 2);
        var role = reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3);
        if (roles == null && !reader.IsDBNull(offset + 4))
            roles = JsonSerializer.Deserialize<RoleModelsV1>(reader.GetString(offset + 4));
        var agents = roles?.UserAgents ?? [];
        if (role == "worker" || (role == null && !agents.Any(a => a.Enabled)))
            return new("worker", code, AttemptNumber: number, ModelName: ModelFor("worker"));
        var name = agents.FirstOrDefault(a => a.Enabled && a.Id == role)?.Name;
        return UserAgentV1.ValidName(name) ? new("user_agent", code, name, number, ModelFor(role!))
            : new("unknown", code, AttemptNumber: number);
    }
}
