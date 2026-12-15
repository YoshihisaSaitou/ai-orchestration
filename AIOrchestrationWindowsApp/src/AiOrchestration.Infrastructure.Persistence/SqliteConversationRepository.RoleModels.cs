using System.Text.Json;
using AiOrchestration.Application.Common;
using AiOrchestration.Contracts.Models;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    // A reset keeps a revision for conflict detection but resolves to the latest shared values.
    private const string EffectiveRolesSql = """
        select max(g.version, coalesce(c.version, 0)) as revision,
               e.models_json, g.models_json as global_json, e.version = g.version as inherited,
               case when e.has_overrides = 1 then e.version end as run_version
        from app_role_model_settings g
        left join app_role_model_settings c on c.version =
            (select max(version) from app_role_model_settings where chat_id = @chat_id)
        join app_role_model_settings e on e.version =
            case when c.inherit_global = 0 then c.version else g.version end
        where g.version = (select max(version) from app_role_model_settings where chat_id is null)
          and (@chat_id is null or exists (select 1 from app_chats where id = @chat_id and status = 'active'))
        """;

    public async Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token, string? chatId = null)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(token);
            return await ReadRolesAsync(connection, null, chatId, token);
        }
        catch (SqliteException ex) { throw Map(ex); }
    }

    private static async Task<RoleModelSettingsV1> ReadRolesAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string? chatId, CancellationToken token)
    {
        await using var command = CreateCommand(connection, transaction, EffectiveRolesSql);
        Add(command, "@chat_id", chatId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new ResourceNotFoundException("CHAT_NOT_FOUND", "チャットが見つかりません。");
        return new(reader.GetInt64(0), JsonSerializer.Deserialize<RoleModelsV1>(reader.GetString(1))!,
            InheritsGlobal: chatId != null && reader.GetBoolean(3),
            GlobalModels: chatId == null ? null : JsonSerializer.Deserialize<RoleModelsV1>(reader.GetString(2)));
    }

    public async Task<RoleModelSettingsV1> SaveRoleModelsAsync(long expected, RoleModelsV1 models,
        CancellationToken token, string? chatId = null, bool inheritGlobal = false)
    {
        RoleModelSettingsV1? result = null;
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            var current = await ReadRolesAsync(connection, transaction, chatId, token);
            if (current.Version != expected)
                throw new PreconditionFailedException("設定が変更されました。再読み込みしてください。");
            await using var command = CreateCommand(connection, transaction, """
                insert into app_role_model_settings(models_json, has_overrides, created_at, chat_id, inherit_global)
                values (@models, @active, @now, @chat_id, @inherit)
                """);
            Add(command, "@chat_id", chatId);
            Add(command, "@inherit", inheritGlobal ? 1 : 0);
            Add(command, "@models", JsonSerializer.Serialize(models));
            Add(command, "@active", models.RequiresSnapshot() ? 1 : 0);
            Add(command, "@now", FormatDate(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(token);
            result = await ReadRolesAsync(connection, transaction, chatId, token);
        }, token);
        return result!;
    }
}
