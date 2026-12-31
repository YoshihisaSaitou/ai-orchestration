using System.Text.Json;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    public async Task<TrainingJobV1[]> TrainingJobsAsync(CancellationToken token, string? id = null,
        DateTimeOffset? ready = null, bool interrupted = false)
    {
        await using var connection = await OpenConnectionAsync(token);
        var query = id != null ? "where id=@id" :
            ready != null ? "where state='queued' and due<=@now order by due,id limit 1" :
            interrupted ? "where state in ('running','publishing')" : "order by id desc limit 100";
        await using var command = CreateCommand(connection, null, "select job_json from model_training_jobs " + query);
        if (id != null) Add(command, "@id", id);
        if (ready != null) Add(command, "@now", FormatDate(ready.Value));
        try
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            var jobs = new List<TrainingJobV1>();
            while (await reader.ReadAsync(token))
                jobs.Add(JsonSerializer.Deserialize<TrainingJobV1>(reader.GetString(0))!);
            return jobs.ToArray();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { throw Map(ex); }
    }

    public async Task<bool> StoreTrainingAsync(TrainingJobV1 job, string? expected, CancellationToken token)
    {
        var changed = false;
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            await using var command = CreateCommand(connection, transaction, expected == null
                ? "insert into model_training_jobs(id,due,state,job_json) values(@id,@due,@state,@job)"
                : "update model_training_jobs set state=@state,job_json=@job where id=@id and state=@expected");
            Add(command, "@id", job.Id);
            Add(command, "@state", job.State);
            Add(command, "@job", JsonSerializer.Serialize(job));
            if (expected == null) Add(command, "@due", FormatDate(job.Due));
            else Add(command, "@expected", expected);
            changed = await command.ExecuteNonQueryAsync(token) == 1;
        }, token);
        return changed;
    }
}
