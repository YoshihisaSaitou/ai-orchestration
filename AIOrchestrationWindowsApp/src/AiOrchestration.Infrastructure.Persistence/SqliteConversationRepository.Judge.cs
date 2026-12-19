using System.Text.Json;
using AiOrchestration.Application.Common;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    private const string PublishAnswerSql = """
                insert into app_messages(id,chat_id,branch_id,parent_message_id,role,public_content,classification,created_at)
                select @message,r.chat_id,r.chat_branch_id,r.request_message_id,'assistant',@body,m.classification,@now
                from app_runs r join app_messages m on m.id=r.request_message_id where r.id=@run and @message is not null;
                update app_chats set version=version+1,updated_at=@now
                where id=(select chat_id from app_runs where id=@run) and @message is not null;
                """;

    private const string JudgeContextSql = """
        select m.public_content, a.public_output,
               (select json_group_array(json_object('objective',objective,'criteria',acceptance_criteria))
                from app_tasks where run_id=r.id),
               coalesce(cr.findings_json, '{"review":"skipped"}'), v.status, v.observed
        from app_runs r
        join ops_work_items w on w.run_id=r.id
        join app_verification_batches b on b.run_id=r.id and b.next_work_item_id=w.id
        join app_answer_candidates c on c.id=b.answer_candidate_id and c.run_id=r.id
        join app_task_attempts a on a.id=c.source_attempt_id
        left join app_critic_reviews cr on cr.id=b.source_critic_review_id and cr.answer_candidate_id=c.id and cr.decision='accepted'
        join app_verifications v on v.verification_batch_id=b.id
        join app_messages m on m.id=r.request_message_id
        where w.id=@work and w.work_type='run.judge.v1' and w.state='running'
          and (cr.id is not null or b.source_critic_review_id is null)
          and w.lease_owner=@worker and w.lease_expires_at>@now
          and r.id=@run and r.state='judging' and r.version=@version
        """;

    public async Task<JudgeContextV1> ReadJudgeContextAsync(string work, WorkerRoutingRequestV1 request, CancellationToken ct)
    {
        await using var connection = await OpenConnectionAsync(ct);
        return await ReadJudgeContextAsync(connection, null, work, request, DateTimeOffset.UtcNow, ct);
    }

    private static async Task<JudgeContextV1> ReadJudgeContextAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string work, WorkerRoutingRequestV1 request, DateTimeOffset now, CancellationToken ct)
    {
        using var cmd = CreateCommand(connection, transaction, JudgeContextSql);
        Add(cmd, "@work", work);
        Add(cmd, "@worker", request.WorkerId);
        Add(cmd, "@run", request.RunId);
        Add(cmd, "@version", request.ExpectedRunVersion);
        Add(cmd, "@now", FormatDate(now));
        using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
            throw new WorkLeaseLostException("Judge work or its active verification context is unavailable.");
        return new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
            row.IsDBNull(5) ? null : row.GetString(5));
    }

    public async Task<JudgeOutcomeV1> CommitJudgeAsync(string work, JudgeResultV1 result, CancellationToken ct)
    {
        result.GenerationModel?.Validate();
        if (result.Scores is { } scores
            ? result.ErrorCode is not null || scores.Coverage is < 0 or > 1 || scores.Support is < 0 or > 1 || scores.Consistency is < 0 or > 1
            : result.ErrorCode is not ("JUDGE_INVALID_OUTPUT" or "JUDGE_RUNTIME_FAILED"))
            throw new ArgumentException("Invalid Judge scores or failure code.");

        var requestJson = JsonSerializer.Serialize(result);
        string state = string.Empty;
        await ExecuteWriteAsync(async (connection, tx) =>
        {
            using (var replay = CreateCommand(connection, tx, "select result_json,state from app_judge_results where run_id=@run and work_item_id=@work"))
            {
                Add(replay, "@run", result.RunId);
                Add(replay, "@work", work);
                using var row = await replay.ExecuteReaderAsync(ct);
                if (await row.ReadAsync(ct))
                {
                    if (row.GetString(0) != requestJson)
                        throw new RunTransitionConflictException("Judge replay differs from the committed result.");
                    state = row.GetString(1);
                    return;
                }
            }

            var now = DateTimeOffset.UtcNow;
            var context = await ReadJudgeContextAsync(connection, tx, work,
                new(result.WorkerId, result.RunId, result.ExpectedRunVersion), now, ct);
            bool accepted = result.Scores is { Coverage: >= 0.90m, Support: >= 0.85m, Consistency: >= 0.85m, Format: true, Safety: true }
                && context.Verification is "verified" or "not_run";
            state = accepted ? "completed" : "failed";
            string? message = accepted ? $"msg_{Guid.CreateVersion7():N}" : null;
            using var cmd = CreateCommand(connection, tx, PublishAnswerSql + """
                update app_runs set state=@state,completion_reason=@reason,completed_at=@now,updated_at=@now,version=version+1 where id=@run;
                update ops_work_items set state='completed',lease_owner=null,lease_expires_at=null,updated_at=@now where id=@work;
                insert into app_judge_results(run_id,work_item_id,result_json,state,message_id,created_at)
                values(@run,@work,@result,@state,@message,@now);
                """);
            Add(cmd, "@run", result.RunId);
            Add(cmd, "@work", work);
            Add(cmd, "@state", state);
            Add(cmd, "@message", message);
            Add(cmd, "@body", message == null ? context.Candidate :
                await PreparePublicationAsync(connection, tx, result.RunId, message, context.Candidate, ct));
            Add(cmd, "@result", requestJson);
            Add(cmd, "@reason", accepted ? "judge_accepted" : result.ErrorCode ?? "judge_rejected");
            Add(cmd, "@now", FormatDate(now));
            await cmd.ExecuteNonQueryAsync(ct);
            var type = $"run.{state}.v1";
            var payload = !accepted && result.GenerationModel != null
                ? JsonSerializer.Serialize(new { run_id = result.RunId, phase = state, generation_model = result.GenerationModel, occurred_at = now })
                : JsonSerializer.Serialize(new { run_id = result.RunId, phase = state, occurred_at = now });
            await InsertMatchingEventsAsync(connection, tx, result.RunId,
                [new($"evt_{Guid.CreateVersion7():N}", result.RunId, 0, type, 1, payload, "public", now)],
                [new($"obx_{Guid.CreateVersion7():N}", "run", result.RunId, type, 1, payload, now, now)], ct);
        }, ct);
        return new(state);
    }
}
