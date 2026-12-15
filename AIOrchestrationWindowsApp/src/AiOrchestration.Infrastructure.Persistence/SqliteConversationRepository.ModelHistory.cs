using System.Text.Json;
using AiOrchestration.Application.Common;
using AiOrchestration.Contracts.Models;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    public Task RecordModelUsageAsync(string workItemId, ModelUsageReportV1 report, IClock clock, CancellationToken token) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(connection, transaction, workItemId, report.WorkerId, report.RunId, clock.UtcNow, token);
            const string sql = """
                select 1
                from app_runs r join ops_work_items w on w.run_id = r.id
                left join app_role_model_settings m on m.version = r.role_model_version
                where r.id = @run and w.id = @item and (
                    (@role = 'planner' and coalesce(json_extract(m.models_json, '$.usePlanner'), 1) = 1 and r.state = 'planning' and w.work_type = 'run.execute.v1') or
                    ((@role = 'worker' or exists (
                        select 1 from json_each(m.models_json, '$.userAgents') a
                        where json_extract(a.value, '$.enabled') = 1 and json_extract(a.value, '$.id') = @role))
                        and r.state in ('executing','simple_execution','revising') and w.work_type = 'run.execute.v1') or
                    (@role = 'critic' and r.state = 'criticizing' and w.work_type = 'run.review.v1') or
                    (@role = 'judge' and r.state = 'judging' and w.work_type = 'run.judge.v1'))
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@run", report.RunId);
            Add(command, "@item", workItemId);
            Add(command, "@role", report.Role);
            if (await command.ExecuteScalarAsync(token) == null)
                throw new WorkLeaseLostException("The work item is not executing this role.");

            command.CommandText = """
                insert into app_run_model_usage (run_id, role, file_name, repository, revision)
                values (@run, @role, @file, @repository, @revision)
                on conflict do nothing
                """;
            Add(command, "@file", report.Model.FileName);
            Add(command, "@repository", report.Model.Repository ?? "");
            Add(command, "@revision", report.Model.Revision ?? "");
            await command.ExecuteNonQueryAsync(token);
        }, token);

    public async Task<RunModelHistoryV1[]?> ReadModelHistoryAsync(string chatId, CancellationToken token)
    {
        const string sql = $"""
            select r.id, r.created_at, r.state, v.id, u.role, u.file_name, u.repository, u.revision, {FailureColumns}, m.models_json, {FailureModelColumns}
            from app_chats c
            left join app_runs r on r.chat_id = c.id and r.project_id = c.project_id
            left join app_role_model_settings m on m.version = r.role_model_version
            left join app_verification_batches v on v.run_id = r.id
            left join app_run_model_usage u on u.run_id = r.id
            {FailureJoin}
            where c.id = @chat and c.status = 'active'
            order by r.created_at desc, r.id desc,
                     case u.role when 'planner' then 1 when 'worker' then 3 when 'critic' then 4 when 'judge' then 5 else 2 end, u.role,
                     u.file_name, u.repository, u.revision
            """;
        try
        {
            await using var connection = await OpenConnectionAsync(token);
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@chat", chatId);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            if (reader.IsDBNull(0)) return [];
            var runs = new List<RunModelHistoryV1>();
            RoleModelsV1? roles = null;
            List<UsedModelV1> models = [];
            do
            {
                var id = reader.GetString(0);
                if (runs.Count == 0 || runs[^1].RunId != id)
                {
                    models = [];
                    roles = reader.IsDBNull(12) ? null : JsonSerializer.Deserialize<RoleModelsV1>(reader.GetString(12));
                    var skipped = new List<string>();
                    foreach (var agent in roles?.UserAgents ?? [])
                        if (!agent.Enabled) skipped.Add($"自作・{agent.Name}");
                    if (roles?.UsePlanner == false) skipped.Add("Planner");
                    if (roles?.UseCritic == false) skipped.Add("Critic");
                    if (roles?.UseJudge == false) skipped.Add("Judge");
                    runs.Add(new(id, ParseDate(reader.GetString(1)), reader.GetString(2), !reader.IsDBNull(3), models,
                        skipped.Count == 0 ? null : skipped.ToArray(), ReadFailure(reader, 8, reader.GetString(2), roles)));
                }
                if (!reader.IsDBNull(4))
                {
                    var installed = reader.GetString(6).Length > 0;
                    models.Add(new(reader.GetString(4), reader.GetString(5),
                        installed ? reader.GetString(6) : null, installed ? reader.GetString(7) : null,
                        roles?.UserAgents?.FirstOrDefault(a => a.Id == reader.GetString(4))?.Name));
                }
            } while (await reader.ReadAsync(token));
            return runs.ToArray();
        }
        catch (SqliteException ex) { throw Map(ex); }
    }
}
