using System.Globalization;
using System.Text.Json;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Domain.Conversations;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Projects;
using AiOrchestration.Domain.Routing;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository(string connectionString) : Application.Rag.IRagStorage, IConversationRepository, IIdempotencyStore, IRunRepository, IRoutingDecisionRepository, IPlanRepository, ITaskAttemptRepository, IRunTaskOutcomeRepository, ICriticReviewRepository, IVerificationRepository, IJudgeRepository, IOutboxRepository, IDisposable
{
    private const string AttemptSelectSql = """
        select id, work_item_id, task_id, run_id, project_id, attempt_number,
               state, lease_owner, lease_expires_at, completion_schema_version,
               completion_hash, completion_response, result_code, error_code,
               started_at, finished_at, created_at, updated_at, version,
               runtime_model_id, prompt_template_version, public_output,
               public_output_hash, usage_json, finish_reason
        from app_task_attempts
        """;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task AddProjectAsync(Project project, CancellationToken cancellationToken)
    {
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string sql = """
                insert into app_projects(id, name, status, created_at, updated_at, version)
                values (@id, @name, 'active', @created_at, @created_at, 0)
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@id", project.Id);
            Add(command, "@name", project.Name);
            Add(command, "@created_at", FormatDate(project.CreatedAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<ChatWorkspaceV1> ReadWorkspaceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = CreateCommand(connection, null, """
                select p.id, p.name, p.created_at, s.project_id
                from app_projects p
                left join app_standalone_scope s on s.project_id = p.id
                where p.status = 'active'
                order by p.id desc
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            string? standalone = null;
            var projects = new List<ProjectResponseV1>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(3))
                    projects.Add(new(reader.GetString(0), reader.GetString(1), ParseDate(reader.GetString(2))));
                else
                    standalone = reader.GetString(0);
            }
            return new(standalone ?? throw new InvalidOperationException("Missing standalone scope."), projects);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<Project?> GetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select id, name, created_at
                from app_projects
                where id = @id and status = 'active'
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@id", projectId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? Project.Create(reader.GetString(0), reader.GetString(1), ParseDate(reader.GetString(2)))
                : null;
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<IReadOnlyList<ChatHistoryItemV1>> ReadHistoryAsync(string? beforeId, int limit, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select c.id, c.title, p.name, f.name, p.id, c.chat_folder_id, fp.path, c.version
                from app_chats c join app_projects p on p.id = c.project_id
                left join app_chat_folders f on f.id = c.chat_folder_id and f.project_id = c.project_id
                left join app_chat_folder_paths fp on fp.id = c.chat_folder_id
                where c.status = 'active' and p.status = 'active' and c.id < @before
                order by c.id desc limit @limit
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@before", beforeId ?? "~");
            Add(command, "@limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var items = new List<ChatHistoryItemV1>();
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7)));
            }
            return items;
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<ChatRunContextV1?> ReadChatRunContextAsync(string chatId, CancellationToken cancellationToken)
    {
        // Read the phase and its event cursor in the same SQLite snapshot.
        const string sql = $"""
            select r.id, r.state, coalesce((select max(e.sequence) from app_run_events e where e.run_id = r.id), 0),
                   {FailureColumns}, case when f.id is not null then m.models_json end, {FailureModelColumns}
            from app_chats c
            left join app_runs r on r.id = (
                select candidate.id from app_runs candidate
                where candidate.chat_id = c.id and candidate.project_id = c.project_id
                order by (candidate.state in ('completed', 'failed', 'cancelled')),
                         candidate.created_at desc, candidate.id desc
                limit 1
            )
            left join app_role_model_settings m on m.version = r.role_model_version
            {FailureJoin}
            where c.id = @chat_id and c.status = 'active'
            """;
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@chat_id", chatId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }
            return reader.IsDBNull(0) ? ChatRunContextV1.Empty
                : new ChatRunContextV1(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    ReadFailure(reader, 3, reader.GetString(1)));
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task AddChatFolderAsync(ChatFolder folder, CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureChatFolderNameAvailableAsync(connection, transaction, folder.ProjectId, folder.ParentFolderId, folder.Name, null, cancellationToken);
            const string sql = """
                insert into app_chat_folders(id, project_id, name, sort_order, created_at, updated_at, version, parent_folder_id)
                values (@id, @project_id, @name, @sort_order, @created_at, @updated_at, @version, @parent)
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@id", folder.Id);
            Add(command, "@project_id", folder.ProjectId);
            Add(command, "@name", folder.Name);
            Add(command, "@sort_order", folder.SortOrder);
            Add(command, "@parent", folder.ParentFolderId);
            Add(command, "@created_at", FormatDate(folder.CreatedAt));
            Add(command, "@updated_at", FormatDate(folder.UpdatedAt));
            Add(command, "@version", folder.Version);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);

    public async Task<IReadOnlyList<ChatFolder>> ListChatFoldersAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select id, project_id, name, sort_order, version, created_at, updated_at, parent_folder_id
                from app_chat_folders
                where project_id = @project_id
                order by sort_order, name collate nocase, id
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@project_id", projectId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var folders = new List<ChatFolder>();
            while (await reader.ReadAsync(cancellationToken))
            {
                folders.Add(ReadChatFolder(reader));
            }

            return folders;
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<ChatFolder?> GetChatFolderAsync(
        string projectId,
        string folderId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select id, project_id, name, sort_order, version, created_at, updated_at, parent_folder_id
                from app_chat_folders
                where id = @id and project_id = @project_id
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@id", folderId);
            Add(command, "@project_id", projectId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? ReadChatFolder(reader) : null;
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<ChatFolder?> GetChatFolderByIdAsync(
        string folderId,
        CancellationToken cancellationToken)
    {
        var projectId = await FindProjectScopeAsync(
            "select project_id from app_chat_folders where id = @id",
            folderId,
            cancellationToken);
        return projectId is null
            ? null
            : await GetChatFolderAsync(projectId, folderId, cancellationToken);
    }

    public Task SaveChatFolderAsync(
        ChatFolder folder,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureChatFolderNameAvailableAsync(connection, transaction, folder.ProjectId, folder.ParentFolderId, folder.Name, folder.Id, cancellationToken);
            const string sql = """
                update app_chat_folders
                set name = @name, parent_folder_id = @parent, sort_order = @sort_order, updated_at = @updated_at, version = @version
                where id = @id and project_id = @project_id and version = @expected_version
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@name", folder.Name);
            Add(command, "@sort_order", folder.SortOrder);
            Add(command, "@parent", folder.ParentFolderId);
            Add(command, "@updated_at", FormatDate(folder.UpdatedAt));
            Add(command, "@version", folder.Version);
            Add(command, "@id", folder.Id);
            Add(command, "@project_id", folder.ProjectId);
            Add(command, "@expected_version", expectedVersion);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new ConcurrencyConflictException("The Chat Folder changed after it was loaded.");
            }
        }, cancellationToken);

    public Task DeleteChatFolderAsync(
        ChatFolder folder,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string countSql = """
                select exists(select 1 from app_chats where project_id = @project_id and chat_folder_id = @folder_id)
                    or exists(select 1 from app_chat_folders where parent_folder_id = @folder_id)
                """;
            await using (var countCommand = CreateCommand(connection, transaction, countSql))
            {
                Add(countCommand, "@project_id", folder.ProjectId);
                Add(countCommand, "@folder_id", folder.Id);
                if (Convert.ToInt64(await countCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    throw new ResourceConflictException("CHAT_FOLDER_NOT_EMPTY", "子フォルダーまたはチャットを含むフォルダーは削除できません。");
                }
            }

            const string deleteSql = """
                delete from app_chat_folders
                where id = @id and project_id = @project_id and version = @expected_version
                """;
            await using var command = CreateCommand(connection, transaction, deleteSql);
            Add(command, "@id", folder.Id);
            Add(command, "@project_id", folder.ProjectId);
            Add(command, "@expected_version", expectedVersion);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new ConcurrencyConflictException("The Chat Folder changed after it was loaded.");
            }
        }, cancellationToken);

    public Task ArchiveChatAsync(ChatConversation chat, long expectedVersion, CancellationToken token) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string active = """
                select exists(select 1 from app_runs where chat_id = @id
                    and state not in ('completed', 'cancelled', 'failed'))
                """;
            await using var runs = CreateCommand(connection, transaction, active);
            Add(runs, "@id", chat.Id);
            if (Convert.ToInt64(await runs.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) != 0)
                throw new ResourceConflictException("CHAT_RUN_ACTIVE", "実行中のチャットは削除できません。");
            const string sql = """
                update app_chats set status = 'archived', chat_folder_id = null,
                    version = version + 1, updated_at = @now
                where project_id = @project and id = @id and status = 'active' and version = @version
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@id", chat.Id);
            Add(command, "@project", chat.ProjectId);
            Add(command, "@version", expectedVersion);
            Add(command, "@now", FormatDate(DateTimeOffset.UtcNow));
            if (await command.ExecuteNonQueryAsync(token) != 1)
                throw new ConcurrencyConflictException("チャットが更新されました。読み込み直してください。");
        }, token);

    public Task MoveChatsAsync(string projectId, MoveChatsRequestV1 request, CancellationToken token) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            if (request.ChatFolderId is not null)
            {
                await using var destination = CreateCommand(connection, transaction,
                    "select 1 from app_chat_folders where project_id = @project and id = @folder");
                Add(destination, "@project", projectId);
                Add(destination, "@folder", request.ChatFolderId);
                if (await destination.ExecuteScalarAsync(token) is null)
                    throw new ResourceNotFoundException("CHAT_FOLDER_NOT_FOUND", "移動先が見つかりません。");
            }

            const string sql = """
                update app_chats set version = version + (chat_folder_id is not @folder),
                    updated_at = case when chat_folder_id is @folder then updated_at else @now end,
                    chat_folder_id = @folder
                where project_id = @project and id = @id and version = @version and status = 'active'
                """;
            foreach (var item in request.Items)
            {
                await using var command = CreateCommand(connection, transaction, sql);
                Add(command, "@project", projectId);
                Add(command, "@folder", request.ChatFolderId);
                Add(command, "@now", FormatDate(DateTimeOffset.UtcNow));
                Add(command, "@id", item.Id);
                Add(command, "@version", item.Version);
                if (await command.ExecuteNonQueryAsync(token) != 1)
                    throw new PreconditionFailedException("選択した会話が更新されました。履歴を更新してください。");
            }
        }, token);

    public Task SaveMessageActionAsync(string sourceChatId, long version, ChatConversation result, CancellationToken token) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string sql = """
                select exists(select 1 from app_runs where chat_id = c.id and state not in ('completed','cancelled','failed'))
                from app_chats c where c.id = @id and c.project_id = @project and c.version = @version and c.status = 'active'
                """;
            await using var check = CreateCommand(connection, transaction, sql);
            Add(check, "@id", sourceChatId);
            Add(check, "@project", result.ProjectId);
            Add(check, "@version", version);
            var active = await check.ExecuteScalarAsync(token);
            if (active is null) throw new PreconditionFailedException("会話を開き直してください。");
            if ((long)active != 0) throw new ResourceConflictException("CHAT_RUN_ACTIVE", "実行の完了後に操作してください。");
            if (result.Id == sourceChatId)
                await SaveChatCoreAsync(connection, transaction, result, version, token);
            else
            {
                await InsertChatAsync(connection, transaction, result, token);
                await InsertMissingRecordsAsync(connection, transaction, result, token);
            }
        }, token);

    public Task AddChatAsync(ChatConversation chat, CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await InsertChatAsync(connection, transaction, chat, cancellationToken);
            await InsertMissingRecordsAsync(connection, transaction, chat, cancellationToken);
        }, cancellationToken);

    public async Task<ChatConversation?> GetChatAsync(
        string projectId,
        string chatId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string chatSql = """
                select id, project_id, title, active_branch_id,
                       current_system_prompt_version_id, version, created_at, chat_folder_id
                from app_chats
                where id = @chat_id and project_id = @project_id and status = 'active'
                """;
            string id;
            string ownerProjectId;
            string title;
            string activeBranchId;
            string? currentPromptId;
            long version;
            DateTimeOffset createdAt;
            string? chatFolderId;
            await using (var command = CreateCommand(connection, null, chatSql))
            {
                Add(command, "@chat_id", chatId);
                Add(command, "@project_id", projectId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return null;
                }

                id = reader.GetString(0);
                ownerProjectId = reader.GetString(1);
                title = reader.GetString(2);
                activeBranchId = reader.GetString(3);
                currentPromptId = reader.IsDBNull(4) ? null : reader.GetString(4);
                version = reader.GetInt64(5);
                createdAt = ParseDate(reader.GetString(6));
                chatFolderId = reader.IsDBNull(7) ? null : reader.GetString(7);
            }

            var branches = await LoadBranchesAsync(connection, chatId, cancellationToken);
            var prompts = await LoadPromptsAsync(connection, chatId, cancellationToken);
            var messages = await LoadMessagesAsync(connection, ownerProjectId, chatId, cancellationToken);
            return ChatConversation.Restore(
                id,
                ownerProjectId,
                title,
                activeBranchId,
                currentPromptId,
                version,
                createdAt,
                branches,
                messages,
                prompts,
                chatFolderId);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<ChatConversation?> GetChatByIdAsync(
        string chatId,
        CancellationToken cancellationToken)
    {
        var projectId = await FindProjectScopeAsync(
            "select project_id from app_chats where id = @id and status = 'active'",
            chatId,
            cancellationToken);
        return projectId is null
            ? null
            : await GetChatAsync(projectId, chatId, cancellationToken);
    }

    public async Task<ChatConversation?> GetChatByMessageIdAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select c.project_id, c.id
                from app_messages m
                join app_chats c on c.id = m.chat_id
                where m.id = @id and c.status = 'active'
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@id", messageId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var projectId = reader.GetString(0);
            var chatId = reader.GetString(1);
            await reader.DisposeAsync();
            return await GetChatAsync(projectId, chatId, cancellationToken);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task SaveChatAsync(
        ChatConversation chat,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await SaveChatCoreAsync(connection, transaction, chat, expectedVersion, cancellationToken);
        }, cancellationToken);

    public Task SaveChatAndStartRunAsync(
        ChatConversation chat,
        long expectedVersion,
        RunStartTransaction runStart,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await SaveChatCoreAsync(connection, transaction, chat, expectedVersion, cancellationToken);
            await InsertConfigSnapshotAsync(connection, transaction, runStart.ConfigSnapshot, cancellationToken);
            await InsertRunAsync(connection, transaction, runStart.Run, cancellationToken);
            await InsertRunEventAsync(connection, transaction, runStart.AcceptedEvent, cancellationToken);
            await InsertOutboxMessageAsync(connection, transaction, runStart.OutboxMessage, cancellationToken);
            await InsertWorkItemAsync(connection, transaction, runStart.WorkItem, cancellationToken);
        }, cancellationToken);

    public async Task<RunExecution?> GetRunAsync(string runId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select r.id, r.project_id, r.chat_id, r.chat_branch_id, r.request_message_id,
                       r.system_prompt_version_id, r.reasoning_mode, r.config_snapshot_id,
                       json_extract(s.config_json, '$.executionProfile'), r.state,
                       r.route, r.routing_decision_id,
                       r.completion_reason, r.revision_count, r.max_revisions,
                       r.deadline_at, r.started_at, r.completed_at,
                       r.created_at, r.updated_at, r.version,
                       coalesce(json_extract(m.models_json, '$.usePlanner'), 1),
                       coalesce(json_extract(m.models_json, '$.useCritic'), 1),
                       coalesce(json_extract(m.models_json, '$.useJudge'), 1)
                from app_runs r
                left join app_role_model_settings m on m.version = r.role_model_version
                join app_config_snapshots s on s.id = r.config_snapshot_id
                where r.id = @run_id
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@run_id", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return RunExecution.Restore(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                ParseRunState(reader.GetString(9)),
                reader.IsDBNull(10) ? null : ParseRoute(reader.GetString(10)),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetInt32(13),
                reader.GetInt32(14),
                reader.IsDBNull(15) ? null : ParseDate(reader.GetString(15)),
                reader.IsDBNull(16) ? null : ParseDate(reader.GetString(16)),
                reader.IsDBNull(17) ? null : ParseDate(reader.GetString(17)),
                ParseDate(reader.GetString(18)),
                ParseDate(reader.GetString(19)),
                reader.GetInt64(20), reader.GetBoolean(21), reader.GetBoolean(22), reader.GetBoolean(23));
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<IReadOnlyList<RunEventRecord>> GetRunEventsAfterAsync(
        string runId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select id, run_id, sequence, event_type, event_version, payload, classification, created_at
                from app_run_events
                where run_id = @run_id and sequence > @after_sequence and classification = 'public'
                order by sequence
                limit @limit
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@run_id", runId);
            Add(command, "@after_sequence", afterSequence);
            Add(command, "@limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var events = new List<RunEventRecord>();
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new RunEventRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    ParseDate(reader.GetString(7))));
            }

            return events;
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CancelRunAsync(
        RunExecution run,
        long expectedVersion,
        RunEventRecord cancelledEvent,
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string updateRunSql = """
                update app_runs
                set state = 'cancelled',
                    completion_reason = @completion_reason,
                    completed_at = @completed_at,
                    updated_at = @updated_at,
                    version = @new_version
                where id = @run_id
                  and version = @expected_version
                  and state not in ('completed', 'failed', 'cancelled')
                """;
            await using (var command = CreateCommand(connection, transaction, updateRunSql))
            {
                Add(command, "@completion_reason", run.CompletionReason);
                Add(command, "@completed_at", run.CompletedAt is null ? null : FormatDate(run.CompletedAt.Value));
                Add(command, "@updated_at", FormatDate(run.UpdatedAt));
                Add(command, "@new_version", run.Version);
                Add(command, "@run_id", run.Id);
                Add(command, "@expected_version", expectedVersion);
                if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new ConcurrencyConflictException("The Run changed after it was loaded.");
                }
            }

            const string cancelWorkSql = """
                update ops_work_items
                set state = 'cancelled',
                    lease_owner = null,
                    lease_expires_at = null,
                    updated_at = @updated_at
                where run_id = @run_id and state in ('queued', 'running', 'paused')
                """;
            await using (var command = CreateCommand(connection, transaction, cancelWorkSql))
            {
                Add(command, "@updated_at", FormatDate(run.UpdatedAt));
                Add(command, "@run_id", run.Id);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            const string cancelAttemptsSql = """
                update app_task_attempts
                set state = 'cancelled',
                    lease_owner = null,
                    lease_expires_at = null,
                    completion_schema_version = 'task-result-v1',
                    completion_hash = 'sha256:0000000000000000000000000000000000000000000000000000000000000000',
                    completion_response = json_object(
                        'attempt_id', id,
                        'attempt_number', attempt_number,
                        'attempt_state', 'cancelled',
                        'task_id', task_id,
                        'task_state', 'cancelled',
                        'task_version', (select version + 1 from app_tasks where id = task_id),
                        'completion_hash', 'sha256:0000000000000000000000000000000000000000000000000000000000000000',
                        'newly_ready_task_ids', json('[]')),
                    error_code = 'RUN_CANCELLED',
                    finished_at = @updated_at,
                    updated_at = @updated_at,
                    version = version + 1
                where run_id = @run_id and state = 'running'
                """;
            await using (var command = CreateCommand(connection, transaction, cancelAttemptsSql))
            {
                Add(command, "@updated_at", FormatDate(run.UpdatedAt));
                Add(command, "@run_id", run.Id);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            const string cancelTasksSql = """
                update app_tasks
                set state = 'cancelled', updated_at = @updated_at, version = version + 1
                where run_id = @run_id and state in ('pending', 'ready', 'running')
                """;
            await using (var command = CreateCommand(connection, transaction, cancelTasksSql))
            {
                Add(command, "@updated_at", FormatDate(run.UpdatedAt));
                Add(command, "@run_id", run.Id);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            var nextSequence = await GetNextRunEventSequenceAsync(
                connection,
                transaction,
                run.Id,
                cancellationToken);
            await InsertRunEventAsync(
                connection,
                transaction,
                cancelledEvent with { Sequence = nextSequence },
                cancellationToken);
            await InsertOutboxMessageAsync(connection, transaction, outboxMessage, cancellationToken);
        }, cancellationToken);

    public async Task<RunWorkLease?> TryAcquireRunWorkAsync(
        string workerId,
        IReadOnlyList<string> workTypes,
        bool supportsRoleModels,
        bool supportsAgentSelection,
        bool supportsUserAgents,
        DateTimeOffset acquiredAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        RunWorkLease? lease = null;
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string selectSql = """
                select w.id, w.work_type, w.run_id, w.payload, w.attempt_count, w.max_attempts,
                       r.state, r.version, m.models_json
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                left join app_role_model_settings m on m.version = r.role_model_version
                where w.available_at <= @now
                  and (r.role_model_version is null or (m.version is not null and (
                      @supports_models = 1 or (@supports_selection = 1 and (
                          case when json_extract(m.models_json, '$.enabled') = 0
                          then coalesce(json_extract(m.models_json, '$.singleModel'), 'default') = 'default'
                          else json_extract(m.models_json, '$.worker') = 'default'
                              and (json_extract(m.models_json, '$.planner') = 'default' or json_extract(m.models_json, '$.usePlanner') = 0)
                              and (json_extract(m.models_json, '$.critic') = 'default' or json_extract(m.models_json, '$.useCritic') = 0)
                              and (json_extract(m.models_json, '$.judge') = 'default' or json_extract(m.models_json, '$.useJudge') = 0)
                          end
                      ))
                  )))
                  and (w.work_type <> 'run.execute.v1' or not exists (
                      select 1 from json_each(m.models_json, '$.userAgents') a
                      where json_extract(a.value, '$.enabled') = 1 and (
                          @supports_agents = 0 or (@supports_models = 0 and json_extract(m.models_json, '$.enabled') = 1
                              and json_extract(a.value, '$.model') <> 'default'))))
                  and (@supports_selection = 1 or (
                      coalesce(json_extract(m.models_json, '$.usePlanner'), 1) = 1
                      and coalesce(json_extract(m.models_json, '$.useCritic'), 1) = 1
                      and coalesce(json_extract(m.models_json, '$.useJudge'), 1) = 1))
                  and w.attempt_count < w.max_attempts
                  and (
                    (@include_execute = 1 and w.work_type = 'run.execute.v1'
                      and r.state in ('accepted', 'routing', 'simple_execution', 'planning', 'executing'))
                    or (@include_review = 1 and w.work_type = 'run.review.v1'
                      and r.state = 'criticizing')
                    or (@include_verify = 1 and w.work_type = 'run.verify.v1'
                      and r.state = 'verifying')
                    or (@include_judge = 1 and w.work_type = 'run.judge.v1' and r.state = 'judging')
                  )
                  and (
                    w.state = 'queued'
                    or (w.state = 'running' and w.lease_expires_at <= @now)
                  )
                order by w.priority desc, w.available_at, w.id
                limit 1
                """;
            string? workItemId = null;
            string? workType = null;
            string? runId = null;
            string? payload = null;
            var attemptCount = 0;
            var maxAttempts = 0;
            var runState = RunState.Accepted;
            long runVersion = 0;
            string? roleModelsJson;
            await using (var select = CreateCommand(connection, transaction, selectSql))
            {
                Add(select, "@supports_agents", supportsUserAgents ? 1 : 0);
                Add(select, "@supports_selection", supportsAgentSelection ? 1 : 0);
                Add(select, "@supports_models", supportsRoleModels ? 1 : 0);
                Add(select, "@now", FormatDate(acquiredAt));
                Add(select, "@include_execute", workTypes.Contains("run.execute.v1", StringComparer.Ordinal) ? 1 : 0);
                Add(select, "@include_review", workTypes.Contains("run.review.v1", StringComparer.Ordinal) ? 1 : 0);
                Add(select, "@include_judge", workTypes.Contains("run.judge.v1", StringComparer.Ordinal) ? 1 : 0);
                Add(select, "@include_verify", workTypes.Contains("run.verify.v1", StringComparer.Ordinal) ? 1 : 0);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return;
                }

                workItemId = reader.GetString(0);
                workType = reader.GetString(1);
                runId = reader.GetString(2);
                payload = reader.GetString(3);
                attemptCount = reader.GetInt32(4) + 1;
                maxAttempts = reader.GetInt32(5);
                runState = ParseRunState(reader.GetString(6));
                runVersion = reader.GetInt64(7);
                roleModelsJson = reader.IsDBNull(8) ? null : reader.GetString(8);
            }

            const string updateSql = """
                update ops_work_items
                set state = 'running',
                    lease_owner = @worker_id,
                    lease_expires_at = @lease_expires_at,
                    attempt_count = @attempt_count,
                    updated_at = @updated_at
                where id = @work_item_id
                """;
            await using (var update = CreateCommand(connection, transaction, updateSql))
            {
                Add(update, "@worker_id", workerId);
                Add(update, "@lease_expires_at", FormatDate(leaseExpiresAt));
                Add(update, "@attempt_count", attemptCount);
                Add(update, "@updated_at", FormatDate(acquiredAt));
                Add(update, "@work_item_id", workItemId);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new ConcurrencyConflictException("The work item changed during acquisition.");
                }
            }

            lease = new RunWorkLease(
                workItemId!,
                workType!,
                runId!,
                payload!,
                attemptCount,
                maxAttempts,
                workerId,
                leaseExpiresAt,
                runState,
                runVersion,
                roleModelsJson);
        }, cancellationToken);
        return lease;
    }

    public async Task<RunWorkLease> RenewRunWorkLeaseAsync(
        string workItemId,
        string workerId,
        DateTimeOffset renewedAt,
        DateTimeOffset requestedLeaseExpiresAt,
        CancellationToken cancellationToken)
    {
        RunWorkLease? lease = null;
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string selectSql = """
                select w.work_type, w.run_id, w.payload, w.attempt_count, w.max_attempts,
                       w.lease_expires_at, r.state, r.version
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                where w.id = @work_item_id
                  and w.state = 'running'
                  and w.lease_owner = @worker_id
                  and w.lease_expires_at > @now
                  and (
                    (w.work_type = 'run.execute.v1' and r.state in ('accepted', 'routing', 'simple_execution', 'planning', 'executing'))
                    or (w.work_type = 'run.review.v1' and r.state = 'criticizing')
                    or (w.work_type = 'run.verify.v1' and r.state = 'verifying')
                    or (w.work_type = 'run.judge.v1' and r.state = 'judging')
                  )
                """;
            string? workType = null;
            string? runId = null;
            string? payload = null;
            var attemptCount = 0;
            var maxAttempts = 0;
            var currentLeaseExpiresAt = renewedAt;
            var runState = RunState.Accepted;
            long runVersion = 0;
            await using (var select = CreateCommand(connection, transaction, selectSql))
            {
                Add(select, "@work_item_id", workItemId);
                Add(select, "@worker_id", workerId);
                Add(select, "@now", FormatDate(renewedAt));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new WorkLeaseLostException("The work lease is missing, expired, cancelled, terminal, or owned by another Worker.");
                }

                workType = reader.GetString(0);
                runId = reader.GetString(1);
                payload = reader.GetString(2);
                attemptCount = reader.GetInt32(3);
                maxAttempts = reader.GetInt32(4);
                currentLeaseExpiresAt = ParseDate(reader.GetString(5));
                runState = ParseRunState(reader.GetString(6));
                runVersion = reader.GetInt64(7);
            }

            var newLeaseExpiresAt = requestedLeaseExpiresAt > currentLeaseExpiresAt
                ? requestedLeaseExpiresAt
                : currentLeaseExpiresAt;
            const string updateSql = """
                update ops_work_items
                set lease_expires_at = @lease_expires_at,
                    updated_at = @updated_at
                where id = @work_item_id
                  and state = 'running'
                  and lease_owner = @worker_id
                  and lease_expires_at > @now
                """;
            await using (var update = CreateCommand(connection, transaction, updateSql))
            {
                Add(update, "@lease_expires_at", FormatDate(newLeaseExpiresAt));
                Add(update, "@updated_at", FormatDate(renewedAt));
                Add(update, "@work_item_id", workItemId);
                Add(update, "@worker_id", workerId);
                Add(update, "@now", FormatDate(renewedAt));
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new WorkLeaseLostException("The work lease was lost before renewal committed.");
                }
            }

            const string renewActiveAttemptSql = """
                update app_task_attempts
                set lease_expires_at = @lease_expires_at,
                    updated_at = @updated_at,
                    version = version + 1
                where work_item_id = @work_item_id
                  and state = 'running'
                  and lease_owner = @worker_id
                  and lease_expires_at > @now
                """;
            await using (var renewAttempt = CreateCommand(connection, transaction, renewActiveAttemptSql))
            {
                Add(renewAttempt, "@lease_expires_at", FormatDate(newLeaseExpiresAt));
                Add(renewAttempt, "@updated_at", FormatDate(renewedAt));
                Add(renewAttempt, "@work_item_id", workItemId);
                Add(renewAttempt, "@worker_id", workerId);
                Add(renewAttempt, "@now", FormatDate(renewedAt));
                await renewAttempt.ExecuteNonQueryAsync(cancellationToken);
            }

            lease = new RunWorkLease(
                workItemId,
                workType!,
                runId!,
                payload!,
                attemptCount,
                maxAttempts,
                workerId,
                newLeaseExpiresAt,
                runState,
                runVersion);
        }, cancellationToken);
        return lease!;
    }

    public async Task ValidateRunWorkLeaseAsync(
        string workItemId,
        string workerId,
        string runId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select count(*)
                from ops_work_items
                where id = @work_item_id
                  and run_id = @run_id
                  and state = 'running'
                  and lease_owner = @worker_id
                  and lease_expires_at > @now
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@work_item_id", workItemId);
            Add(command, "@run_id", runId);
            Add(command, "@worker_id", workerId);
            Add(command, "@now", FormatDate(now));
            if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
            {
                throw new WorkLeaseLostException("The work lease is missing, expired, cancelled, or owned by another Worker.");
            }
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task StartRunRoutingAsync(
        string workItemId,
        string workerId,
        RunExecution run,
        long expectedVersion,
        DateTimeOffset now,
        RunEventRecord routingEvent,
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(connection, transaction, workItemId, workerId, run.Id, now, cancellationToken);
            const string updateSql = """
                update app_runs
                set state = 'routing',
                    started_at = @started_at,
                    updated_at = @updated_at,
                    version = @new_version
                where id = @run_id
                  and state = 'accepted'
                  and version = @expected_version
                """;
            await using (var update = CreateCommand(connection, transaction, updateSql))
            {
                Add(update, "@started_at", run.StartedAt is null ? null : FormatDate(run.StartedAt.Value));
                Add(update, "@updated_at", FormatDate(run.UpdatedAt));
                Add(update, "@new_version", run.Version);
                Add(update, "@run_id", run.Id);
                Add(update, "@expected_version", expectedVersion);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new RunTransitionConflictException("The Run changed before routing could start.");
                }
            }

            var nextSequence = await GetNextRunEventSequenceAsync(connection, transaction, run.Id, cancellationToken);
            await InsertRunEventAsync(connection, transaction, routingEvent with { Sequence = nextSequence }, cancellationToken);
            await InsertOutboxMessageAsync(connection, transaction, outboxMessage, cancellationToken);
        }, cancellationToken);

    public async Task<IdempotencyBeginResult> TryBeginAsync(
        string endpoint,
        string projectScope,
        string key,
        string requestHash,
        string correlationId,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        IdempotencyBeginResult? result = null;
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string insertSql = """
                insert into ops_idempotency_records(
                    endpoint, project_scope, idempotency_key, request_hash, state,
                    correlation_id, created_at, updated_at, expires_at)
                values (@endpoint, @project_scope, @key, @request_hash, 'in_progress',
                        @correlation_id, @created_at, @created_at, @expires_at)
                on conflict (endpoint, project_scope, idempotency_key) do nothing
                """;
            await using (var insert = CreateCommand(connection, transaction, insertSql))
            {
                Add(insert, "@endpoint", endpoint);
                Add(insert, "@project_scope", projectScope);
                Add(insert, "@key", key);
                Add(insert, "@request_hash", requestHash);
                Add(insert, "@correlation_id", correlationId);
                Add(insert, "@created_at", FormatDate(createdAt));
                Add(insert, "@expires_at", FormatDate(expiresAt));
                if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1)
                {
                    result = new IdempotencyBeginResult(IdempotencyBeginStatus.Started);
                    return;
                }
            }

            const string selectSql = """
                select request_hash, state, response_status_code, response_json, correlation_id
                from ops_idempotency_records
                where endpoint = @endpoint
                  and project_scope = @project_scope
                  and idempotency_key = @key
                """;
            await using var select = CreateCommand(connection, transaction, selectSql);
            Add(select, "@endpoint", endpoint);
            Add(select, "@project_scope", projectScope);
            Add(select, "@key", key);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("The idempotency record disappeared during reservation.");
            }

            if (!string.Equals(reader.GetString(0), requestHash, StringComparison.Ordinal))
            {
                result = new IdempotencyBeginResult(IdempotencyBeginStatus.RequestConflict);
                return;
            }

            result = string.Equals(reader.GetString(1), "completed", StringComparison.Ordinal)
                ? new IdempotencyBeginResult(
                    IdempotencyBeginStatus.Completed,
                    reader.GetInt32(2),
                    reader.GetString(3),
                    reader.GetString(4))
                : new IdempotencyBeginResult(IdempotencyBeginStatus.InProgress);
        }, cancellationToken);

        return result ?? throw new InvalidOperationException("The idempotency reservation produced no result.");
    }

    public Task CompleteAsync(
        string endpoint,
        string projectScope,
        string key,
        string requestHash,
        int responseStatusCode,
        string responseJson,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string sql = """
                update ops_idempotency_records
                set state = 'completed',
                    response_status_code = @status_code,
                    response_json = @response_json,
                    updated_at = @completed_at
                where endpoint = @endpoint
                  and project_scope = @project_scope
                  and idempotency_key = @key
                  and request_hash = @request_hash
                  and state = 'in_progress'
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@status_code", responseStatusCode);
            Add(command, "@response_json", responseJson);
            Add(command, "@completed_at", FormatDate(completedAt));
            Add(command, "@endpoint", endpoint);
            Add(command, "@project_scope", projectScope);
            Add(command, "@key", key);
            Add(command, "@request_hash", requestHash);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new ConcurrencyConflictException("The idempotency record could not be completed.");
            }
        }, cancellationToken);

    public Task ReleaseAsync(
        string endpoint,
        string projectScope,
        string key,
        string requestHash,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string sql = """
                delete from ops_idempotency_records
                where endpoint = @endpoint
                  and project_scope = @project_scope
                  and idempotency_key = @key
                  and request_hash = @request_hash
                  and state = 'in_progress'
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@endpoint", endpoint);
            Add(command, "@project_scope", projectScope);
            Add(command, "@key", key);
            Add(command, "@request_hash", requestHash);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);

    public async Task<ActiveRoutingPolicy> GetActiveRoutingPolicyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select d.id, p.id, p.version, p.policy_type, s.id, s.version
                from routing_policy_deployments d
                join routing_policy_versions p on p.id = d.policy_version_id
                join routing_feature_schemas s on s.id = p.feature_schema_id
                where d.scope_type = 'global'
                  and d.scope_id = 'global'
                  and d.slot = 'active'
                  and d.deactivated_at is null
                  and p.status = 'active'
                  and s.status = 'active'
                limit 2
                """;
            await using var command = CreateCommand(connection, null, sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var policies = new List<ActiveRoutingPolicy>();
            while (await reader.ReadAsync(cancellationToken))
            {
                policies.Add(new ActiveRoutingPolicy(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5)));
            }

            return policies.Count == 1
                ? policies[0]
                : throw new ResourceConflictException(
                    "ROUTING_POLICY_UNAVAILABLE",
                    "Exactly one supported Global active Routing Policy is required.");
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<RoutingDecisionData?> GetActiveRoutingDecisionAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select d.id, d.run_id, d.policy_version_id, p.version,
                       d.feature_schema_id, s.version, d.feature_snapshot,
                       d.selected_candidate_id, c.candidate_key, c.route,
                       d.decision_reasons, d.created_at
                from routing_decisions d
                join routing_policy_versions p on p.id = d.policy_version_id
                join routing_feature_schemas s on s.id = d.feature_schema_id
                join routing_candidates c on c.id = d.selected_candidate_id
                where d.run_id = @run_id and d.decision_kind = 'active'
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@run_id", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return new RoutingDecisionData(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                ParseRoute(reader.GetString(9)),
                JsonSerializer.Deserialize<string[]>(reader.GetString(10)) ?? [],
                ParseDate(reader.GetString(11)));
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CommitRoutingDecisionAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        RoutingDecisionCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(
                connection,
                transaction,
                workItemId,
                workerId,
                commit.Run.Id,
                now,
                cancellationToken);
            await EnsureActiveRoutingPolicyAsync(
                connection,
                transaction,
                commit.ActivePolicy,
                cancellationToken);
            if (commit.Events.Count != 2
                || commit.OutboxMessages.Count != 2
                || commit.Candidates.Count == 0
                || commit.Candidates.Count(item => item.Id == commit.Decision.SelectedCandidateId) != 1)
            {
                throw new ArgumentException("The Routing Decision commit is incomplete.", nameof(commit));
            }

            const string existingSql = """
                select count(*) from routing_decisions
                where run_id = @run_id and decision_kind = 'active'
                """;
            await using (var existing = CreateCommand(connection, transaction, existingSql))
            {
                Add(existing, "@run_id", commit.Run.Id);
                if (Convert.ToInt64(await existing.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                {
                    throw new RunTransitionConflictException("The Run already has an active Routing Decision.");
                }
            }

            const string decisionSql = """
                insert into routing_decisions(
                    id, run_id, policy_version_id, feature_schema_id, feature_snapshot,
                    selected_candidate_id, decision_reasons, decision_kind, created_at)
                values (
                    @id, @run_id, @policy_version_id, @feature_schema_id, @feature_snapshot,
                    null, @decision_reasons, 'active', @created_at)
                """;
            await using (var decision = CreateCommand(connection, transaction, decisionSql))
            {
                Add(decision, "@id", commit.Decision.Id);
                Add(decision, "@run_id", commit.Decision.RunId);
                Add(decision, "@policy_version_id", commit.Decision.PolicyVersionId);
                Add(decision, "@feature_schema_id", commit.Decision.FeatureSchemaId);
                Add(decision, "@feature_snapshot", commit.Decision.FeatureSnapshotJson);
                Add(decision, "@decision_reasons", JsonSerializer.Serialize(commit.Decision.ReasonCodes));
                Add(decision, "@created_at", FormatDate(commit.Decision.CreatedAt));
                await decision.ExecuteNonQueryAsync(cancellationToken);
            }

            const string candidateSql = """
                insert into routing_candidates(
                    id, decision_id, candidate_key, route, hard_filter_status,
                    hard_filter_reasons, score, rank, created_at)
                values (
                    @id, @decision_id, @candidate_key, @route, @hard_filter_status,
                    @hard_filter_reasons, @score, @rank, @created_at)
                """;
            foreach (var item in commit.Candidates)
            {
                await using var candidate = CreateCommand(connection, transaction, candidateSql);
                Add(candidate, "@id", item.Id);
                Add(candidate, "@decision_id", item.DecisionId);
                Add(candidate, "@candidate_key", item.CandidateKey);
                Add(candidate, "@route", FormatRoute(item.Route));
                Add(candidate, "@hard_filter_status", item.HardFilterStatus);
                Add(candidate, "@hard_filter_reasons", item.HardFilterReasonsJson);
                Add(candidate, "@score", item.ScoreJson);
                Add(candidate, "@rank", item.Rank);
                Add(candidate, "@created_at", FormatDate(item.CreatedAt));
                await candidate.ExecuteNonQueryAsync(cancellationToken);
            }

            const string selectCandidateSql = """
                update routing_decisions
                set selected_candidate_id = @selected_candidate_id
                where id = @decision_id and selected_candidate_id is null
                """;
            await using (var selectCandidate = CreateCommand(connection, transaction, selectCandidateSql))
            {
                Add(selectCandidate, "@selected_candidate_id", commit.Decision.SelectedCandidateId);
                Add(selectCandidate, "@decision_id", commit.Decision.Id);
                if (await selectCandidate.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new RunTransitionConflictException("The selected Routing Candidate could not be committed.");
                }
            }

            const string runSql = """
                update app_runs
                set state = @state,
                    route = @route,
                    routing_decision_id = @decision_id,
                    updated_at = @updated_at,
                    version = @new_version
                where id = @run_id
                  and state = 'routing'
                  and version = @expected_version
                  and routing_decision_id is null
                """;
            await using (var run = CreateCommand(connection, transaction, runSql))
            {
                Add(run, "@state", FormatRunState(commit.Run.State));
                Add(run, "@route", commit.Run.Route is null ? null : FormatRoute(commit.Run.Route.Value));
                Add(run, "@decision_id", commit.Decision.Id);
                Add(run, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(run, "@new_version", commit.Run.Version);
                Add(run, "@run_id", commit.Run.Id);
                Add(run, "@expected_version", commit.ExpectedRunVersion);
                if (await run.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new RunTransitionConflictException("The Run changed before the Routing Decision committed.");
                }
            }

            var nextSequence = await GetNextRunEventSequenceAsync(
                connection,
                transaction,
                commit.Run.Id,
                cancellationToken);
            for (var index = 0; index < commit.Events.Count; index++)
            {
                var runEvent = commit.Events[index] with { Sequence = nextSequence + index };
                var outbox = commit.OutboxMessages[index];
                if (!string.Equals(runEvent.EventType, outbox.EventType, StringComparison.Ordinal)
                    || !string.Equals(runEvent.PayloadJson, outbox.PayloadJson, StringComparison.Ordinal))
                {
                    throw new ArgumentException("Routing Event and Outbox payloads must match.", nameof(commit));
                }

                await InsertRunEventAsync(connection, transaction, runEvent, cancellationToken);
                await InsertOutboxMessageAsync(connection, transaction, outbox, cancellationToken);
            }
        }, cancellationToken);

    public async Task<PersistedPlan?> GetPlanAsync(string runId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string planSql = """
                select id, run_id, schema_version, content_hash, task_count, created_at
                from app_run_plans
                where run_id = @run_id
                """;
            PlanData plan;
            await using (var command = CreateCommand(connection, null, planSql))
            {
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return null;
                }

                plan = new PlanData(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    ParseDate(reader.GetString(5)));
            }

            const string taskSql = """
                select id, plan_id, run_id, project_id, task_key, type, title, objective,
                       acceptance_criteria, required_capabilities, risk_level, state,
                       plan_position, attempt_count, max_attempts, created_at, updated_at, version
                from app_tasks
                where plan_id = @plan_id
                order by plan_position
                """;
            var tasks = new List<PlanTaskData>();
            await using (var command = CreateCommand(connection, null, taskSql))
            {
                Add(command, "@plan_id", plan.Id);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    tasks.Add(new PlanTaskData(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetString(6),
                        reader.GetString(7),
                        reader.GetString(8),
                        reader.GetString(9),
                        reader.GetString(10),
                        reader.GetString(11),
                        reader.GetInt32(12),
                        reader.GetInt32(13),
                        reader.GetInt32(14),
                        ParseDate(reader.GetString(15)),
                        ParseDate(reader.GetString(16)),
                        reader.GetInt64(17)));
                }
            }

            const string dependencySql = """
                select d.plan_id, d.task_id, d.depends_on_task_id
                from app_task_dependencies d
                join app_tasks t on t.id = d.task_id
                where d.plan_id = @plan_id
                order by t.plan_position, d.depends_on_task_id
                """;
            var dependencies = new List<PlanDependencyData>();
            await using (var command = CreateCommand(connection, null, dependencySql))
            {
                Add(command, "@plan_id", plan.Id);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    dependencies.Add(new PlanDependencyData(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2)));
                }
            }

            if (tasks.Count != plan.TaskCount)
            {
                throw new RunTransitionConflictException("The persisted Plan task count is inconsistent.");
            }

            return new PersistedPlan(plan, tasks, dependencies);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<PlannerContextSnapshot?> GetPlannerContextSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken)
    {
        var run = await GetRunAsync(runId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select w.work_type, w.state, w.lease_owner, w.lease_expires_at, m.public_content
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                join app_messages m on m.id = r.request_message_id
                where w.id = @work_item_id and w.run_id = @run_id
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@work_item_id", workItemId);
            Add(command, "@run_id", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return new PlannerContextSnapshot(
                run,
                workItemId,
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : ParseDate(reader.GetString(3)),
                reader.GetString(4));
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CommitPlanAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        PlanCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(
                connection,
                transaction,
                workItemId,
                workerId,
                commit.Run.Id,
                now,
                cancellationToken);
            if (commit.Tasks.Count != commit.Plan.TaskCount
                || commit.Events.Count != commit.Tasks.Count + 1
                || commit.OutboxMessages.Count != commit.Events.Count
                || commit.Tasks.Any(task => task.PlanId != commit.Plan.Id || task.RunId != commit.Run.Id)
                || commit.Dependencies.Any(item => item.PlanId != commit.Plan.Id))
            {
                throw new ArgumentException("The Plan commit is incomplete or inconsistent.", nameof(commit));
            }

            const string existingSql = "select count(*) from app_run_plans where run_id = @run_id";
            await using (var existing = CreateCommand(connection, transaction, existingSql))
            {
                Add(existing, "@run_id", commit.Run.Id);
                if (Convert.ToInt64(await existing.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                {
                    throw new RunTransitionConflictException("The Run already has an accepted Plan.");
                }
            }

            const string planSql = """
                insert into app_run_plans(id, run_id, schema_version, content_hash, task_count, created_at)
                values (@id, @run_id, @schema_version, @content_hash, @task_count, @created_at)
                """;
            await using (var plan = CreateCommand(connection, transaction, planSql))
            {
                Add(plan, "@id", commit.Plan.Id);
                Add(plan, "@run_id", commit.Plan.RunId);
                Add(plan, "@schema_version", commit.Plan.SchemaVersion);
                Add(plan, "@content_hash", commit.Plan.ContentHash);
                Add(plan, "@task_count", commit.Plan.TaskCount);
                Add(plan, "@created_at", FormatDate(commit.Plan.CreatedAt));
                await plan.ExecuteNonQueryAsync(cancellationToken);
            }

            const string taskSql = """
                insert into app_tasks(
                    id, plan_id, run_id, project_id, task_key, type, title, objective,
                    acceptance_criteria, required_capabilities, risk_level, state,
                    plan_position, attempt_count, max_attempts, created_at, updated_at, version)
                values (
                    @id, @plan_id, @run_id, @project_id, @task_key, @type, @title, @objective,
                    @acceptance_criteria, @required_capabilities, @risk_level, @state,
                    @plan_position, @attempt_count, @max_attempts, @created_at, @updated_at, @version)
                """;
            foreach (var item in commit.Tasks)
            {
                await using var task = CreateCommand(connection, transaction, taskSql);
                Add(task, "@id", item.Id);
                Add(task, "@plan_id", item.PlanId);
                Add(task, "@run_id", item.RunId);
                Add(task, "@project_id", item.ProjectId);
                Add(task, "@task_key", item.TaskKey);
                Add(task, "@type", item.Type);
                Add(task, "@title", item.Title);
                Add(task, "@objective", item.Objective);
                Add(task, "@acceptance_criteria", item.AcceptanceCriteriaJson);
                Add(task, "@required_capabilities", item.RequiredCapabilitiesJson);
                Add(task, "@risk_level", item.RiskLevel);
                Add(task, "@state", item.State);
                Add(task, "@plan_position", item.PlanPosition);
                Add(task, "@attempt_count", item.AttemptCount);
                Add(task, "@max_attempts", item.MaxAttempts);
                Add(task, "@created_at", FormatDate(item.CreatedAt));
                Add(task, "@updated_at", FormatDate(item.UpdatedAt));
                Add(task, "@version", item.Version);
                await task.ExecuteNonQueryAsync(cancellationToken);
            }

            const string dependencySql = """
                insert into app_task_dependencies(plan_id, task_id, depends_on_task_id)
                values (@plan_id, @task_id, @depends_on_task_id)
                """;
            foreach (var item in commit.Dependencies)
            {
                await using var dependency = CreateCommand(connection, transaction, dependencySql);
                Add(dependency, "@plan_id", item.PlanId);
                Add(dependency, "@task_id", item.TaskId);
                Add(dependency, "@depends_on_task_id", item.DependsOnTaskId);
                await dependency.ExecuteNonQueryAsync(cancellationToken);
            }

            const string runSql = """
                update app_runs
                set state = 'executing', updated_at = @updated_at, version = @new_version
                where id = @run_id
                  and state = 'planning'
                  and version = @expected_version
                """;
            await using (var run = CreateCommand(connection, transaction, runSql))
            {
                Add(run, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(run, "@new_version", commit.Run.Version);
                Add(run, "@run_id", commit.Run.Id);
                Add(run, "@expected_version", commit.ExpectedRunVersion);
                if (await run.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new RunTransitionConflictException("The Run changed before the Plan committed.");
                }
            }

            var nextSequence = await GetNextRunEventSequenceAsync(
                connection,
                transaction,
                commit.Run.Id,
                cancellationToken);
            for (var index = 0; index < commit.Events.Count; index++)
            {
                var runEvent = commit.Events[index] with { Sequence = nextSequence + index };
                var outbox = commit.OutboxMessages[index];
                if (!string.Equals(runEvent.EventType, outbox.EventType, StringComparison.Ordinal)
                    || !string.Equals(runEvent.PayloadJson, outbox.PayloadJson, StringComparison.Ordinal))
                {
                    throw new ArgumentException("Plan Event and Outbox payloads must match.", nameof(commit));
                }

                await InsertRunEventAsync(connection, transaction, runEvent, cancellationToken);
                await InsertOutboxMessageAsync(connection, transaction, outbox, cancellationToken);
            }
        }, cancellationToken);

    public Task CommitPlannerFailureAsync(
        PlannerFailureCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(
                connection,
                transaction,
                commit.WorkItemId,
                commit.WorkerId,
                commit.Run.Id,
                commit.CommittedAt,
                cancellationToken);
            if (commit.Event.EventType != "run.failed.v1"
                || commit.OutboxMessage.EventType != commit.Event.EventType
                || commit.OutboxMessage.PayloadJson != commit.Event.PayloadJson)
            {
                throw new ArgumentException("The Planner failure Event and Outbox payload must match.", nameof(commit));
            }

            const string runSql = """
                update app_runs
                set state = 'failed',
                    completion_reason = @completion_reason,
                    completed_at = @completed_at,
                    updated_at = @updated_at,
                    version = @new_version
                where id = @run_id and state = 'planning' and version = @expected_version
                """;
            await using (var run = CreateCommand(connection, transaction, runSql))
            {
                Add(run, "@completion_reason", commit.Run.CompletionReason);
                Add(run, "@completed_at", commit.Run.CompletedAt is null ? null : FormatDate(commit.Run.CompletedAt.Value));
                Add(run, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(run, "@new_version", commit.Run.Version);
                Add(run, "@run_id", commit.Run.Id);
                Add(run, "@expected_version", commit.ExpectedRunVersion);
                if (await run.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new PlannerConflictException("PLANNER_RESULT_CONFLICT", "The Run changed before Planner failure committed.");
                }
            }

            const string workSql = """
                update ops_work_items
                set state = 'failed', lease_owner = null, lease_expires_at = null, updated_at = @updated_at
                where id = @work_item_id and work_type = 'run.execute.v1' and run_id = @run_id
                  and state = 'running' and lease_owner = @worker_id and lease_expires_at > @now
                """;
            await using (var work = CreateCommand(connection, transaction, workSql))
            {
                Add(work, "@updated_at", FormatDate(commit.CommittedAt));
                Add(work, "@work_item_id", commit.WorkItemId);
                Add(work, "@run_id", commit.Run.Id);
                Add(work, "@worker_id", commit.WorkerId);
                Add(work, "@now", FormatDate(commit.CommittedAt));
                if (await work.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new WorkLeaseLostException("The Planner Lease was lost before failure committed.");
                }
            }

            var nextSequence = await GetNextRunEventSequenceAsync(
                connection,
                transaction,
                commit.Run.Id,
                cancellationToken);
            await InsertRunEventAsync(
                connection,
                transaction,
                commit.Event with { Sequence = nextSequence },
                cancellationToken);
            await InsertOutboxMessageAsync(connection, transaction, commit.OutboxMessage, cancellationToken);
        }, cancellationToken);

    public async Task<TaskAttemptAcquisitionSnapshot> GetAcquisitionSnapshotAsync(
        string workItemId,
        string workerId,
        string runId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var run = await GetRunAsync(runId, cancellationToken)
            ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string leaseSql = """
                select lease_expires_at
                from ops_work_items
                where id = @work_item_id and run_id = @run_id and state = 'running'
                  and lease_owner = @worker_id and lease_expires_at > @now
                """;
            DateTimeOffset leaseExpiresAt;
            await using (var lease = CreateCommand(connection, null, leaseSql))
            {
                Add(lease, "@work_item_id", workItemId);
                Add(lease, "@run_id", runId);
                Add(lease, "@worker_id", workerId);
                Add(lease, "@now", FormatDate(now));
                var value = await lease.ExecuteScalarAsync(cancellationToken);
                if (value is null)
                {
                    throw new WorkLeaseLostException("The work lease is missing, expired, cancelled, or owned by another Worker.");
                }
                leaseExpiresAt = ParseDate(Convert.ToString(value, CultureInfo.InvariantCulture)!);
            }

            const string runningSql = """
                select a.id, a.work_item_id, a.task_id, a.run_id, a.project_id, a.attempt_number,
                       a.state, a.lease_owner, a.lease_expires_at, a.completion_schema_version,
                       a.completion_hash, a.completion_response, a.result_code, a.error_code,
                       a.started_at, a.finished_at, a.created_at, a.updated_at, a.version,
                       a.runtime_model_id, a.prompt_template_version, a.public_output,
                       a.public_output_hash, a.usage_json, a.finish_reason,
                       t.id, t.plan_id, t.run_id, t.project_id, t.task_key, t.type, t.title, t.objective,
                       t.acceptance_criteria, t.required_capabilities, t.risk_level, t.state,
                       t.plan_position, t.attempt_count, t.max_attempts, t.created_at, t.updated_at, t.version
                from app_task_attempts a
                join app_tasks t on t.id = a.task_id
                where a.run_id = @run_id and a.state = 'running'
                limit 1
                """;
            TaskAttemptData? runningAttempt = null;
            PlanTaskData? runningTask = null;
            await using (var running = CreateCommand(connection, null, runningSql))
            {
                Add(running, "@run_id", runId);
                await using var reader = await running.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    runningAttempt = ReadAttempt(reader, 0);
                    runningTask = ReadTask(reader, 25);
                }
            }

            PlanTaskData? readyTask = null;
            if (runningAttempt is null)
            {
                const string readySql = """
                    select id, plan_id, run_id, project_id, task_key, type, title, objective,
                           acceptance_criteria, required_capabilities, risk_level, state,
                           plan_position, attempt_count, max_attempts, created_at, updated_at, version
                    from app_tasks
                    where run_id = @run_id and state = 'ready' and attempt_count < max_attempts
                    order by plan_position, id
                    limit 1
                    """;
                await using var ready = CreateCommand(connection, null, readySql);
                Add(ready, "@run_id", runId);
                await using var reader = await ready.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    readyTask = ReadTask(reader, 0);
                }
            }

            if (!run.UsePlanner && (readyTask is not null || runningTask is not null))
            {
                // Direct tasks use the original request without the plan objective length limit.
                await using var request = CreateCommand(connection, null, "select public_content from app_messages where id = @id");
                Add(request, "@id", run.RequestMessageId);
                var text = (string?)await request.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidDataException();
                if (readyTask is not null) readyTask = readyTask with { Objective = text };
                if (runningTask is not null) runningTask = runningTask with { Objective = text };
            }

            return new TaskAttemptAcquisitionSnapshot(run, leaseExpiresAt, runningAttempt, runningTask, readyTask);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task AcquireTaskAttemptAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        TaskAttemptAcquireCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(connection, transaction, workItemId, workerId, commit.Task.RunId, now, cancellationToken);
            await EnsureExecutingRunVersionAsync(connection, transaction, commit.Task.RunId, commit.ExpectedRunVersion, cancellationToken);
            const string noRunningSql = "select count(*) from app_task_attempts where run_id = @run_id and state = 'running'";
            await using (var noRunning = CreateCommand(connection, transaction, noRunningSql))
            {
                Add(noRunning, "@run_id", commit.Task.RunId);
                if (Convert.ToInt64(await noRunning.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                {
                    throw new TaskAttemptConflictException("The Run already has a running Task Attempt.");
                }
            }

            const string updateTaskSql = """
                update app_tasks
                set state = 'running', attempt_count = @attempt_count, updated_at = @updated_at, version = @new_version
                where id = @task_id and run_id = @run_id and state = 'ready'
                  and attempt_count < max_attempts and version = @expected_version
                """;
            await using (var update = CreateCommand(connection, transaction, updateTaskSql))
            {
                Add(update, "@attempt_count", commit.Task.AttemptCount);
                Add(update, "@updated_at", FormatDate(commit.Task.UpdatedAt));
                Add(update, "@new_version", commit.Task.Version);
                Add(update, "@task_id", commit.Task.Id);
                Add(update, "@run_id", commit.Task.RunId);
                Add(update, "@expected_version", commit.ExpectedTaskVersion);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new TaskAttemptConflictException("The ready Task changed before acquisition.");
                }
            }

            const string insertAttemptSql = """
                insert into app_task_attempts(
                    id, work_item_id, task_id, run_id, project_id, attempt_number, state,
                    lease_owner, lease_expires_at, completion_schema_version, completion_hash,
                    completion_response, result_code, error_code, started_at, finished_at,
                    created_at, updated_at, version)
                values (@id, @work_item_id, @task_id, @run_id, @project_id, @attempt_number, 'running',
                    @lease_owner, @lease_expires_at, null, null, null, null, null, @started_at, null,
                    @created_at, @updated_at, @version)
                """;
            await using (var insert = CreateCommand(connection, transaction, insertAttemptSql))
            {
                AddAttemptParameters(insert, commit.Attempt);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertMatchingEventsAsync(
                connection,
                transaction,
                commit.Task.RunId,
                [commit.Event],
                [commit.OutboxMessage],
                cancellationToken);
        }, cancellationToken);

    public async Task<TaskAttemptData> ReassignTaskAttemptAsync(
        string workItemId,
        string workerId,
        string runId,
        string attemptId,
        long expectedAttemptVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        TaskAttemptData? result = null;
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(connection, transaction, workItemId, workerId, runId, now, cancellationToken);
            const string updateSql = """
                update app_task_attempts
                set lease_owner = @worker_id,
                    lease_expires_at = (select lease_expires_at from ops_work_items where id = @work_item_id),
                    updated_at = @updated_at,
                    version = version + 1
                where id = @attempt_id and work_item_id = @work_item_id and run_id = @run_id
                  and state = 'running' and lease_expires_at <= @now and version = @expected_version
                """;
            await using (var update = CreateCommand(connection, transaction, updateSql))
            {
                Add(update, "@worker_id", workerId);
                Add(update, "@work_item_id", workItemId);
                Add(update, "@updated_at", FormatDate(now));
                Add(update, "@attempt_id", attemptId);
                Add(update, "@run_id", runId);
                Add(update, "@now", FormatDate(now));
                Add(update, "@expected_version", expectedAttemptVersion);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new TaskAttemptConflictException("The Task Attempt could not be reassigned.");
                }
            }

            await using var read = CreateCommand(connection, transaction, AttemptSelectSql + " where id = @attempt_id");
            Add(read, "@attempt_id", attemptId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new TaskAttemptConflictException("The reassigned Task Attempt is missing.");
            }
            result = ReadAttempt(reader, 0);
        }, cancellationToken);
        return result!;
    }

    public async Task<TaskAttemptCompletionSnapshot?> GetCompletionSnapshotAsync(
        string attemptId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select a.id, a.work_item_id, a.task_id, a.run_id, a.project_id, a.attempt_number,
                       a.state, a.lease_owner, a.lease_expires_at, a.completion_schema_version,
                       a.completion_hash, a.completion_response, a.result_code, a.error_code,
                       a.started_at, a.finished_at, a.created_at, a.updated_at, a.version,
                       a.runtime_model_id, a.prompt_template_version, a.public_output,
                       a.public_output_hash, a.usage_json, a.finish_reason,
                       t.id, t.plan_id, t.run_id, t.project_id, t.task_key, t.type, t.title, t.objective,
                       t.acceptance_criteria, t.required_capabilities, t.risk_level, t.state,
                       t.plan_position, t.attempt_count, t.max_attempts, t.created_at, t.updated_at, t.version
                from app_task_attempts a join app_tasks t on t.id = a.task_id
                where a.id = @attempt_id
                """;
            TaskAttemptData attempt;
            PlanTaskData task;
            await using (var command = CreateCommand(connection, null, sql))
            {
                Add(command, "@attempt_id", attemptId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return null;
                }
                attempt = ReadAttempt(reader, 0);
                task = ReadTask(reader, 25);
            }

            var run = await GetRunAsync(attempt.RunId, cancellationToken)
                ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");
            const string dependentsSql = """
                select t.id, t.plan_id, t.run_id, t.project_id, t.task_key, t.type, t.title, t.objective,
                       t.acceptance_criteria, t.required_capabilities, t.risk_level, t.state,
                       t.plan_position, t.attempt_count, t.max_attempts, t.created_at, t.updated_at, t.version
                from app_task_dependencies direct
                join app_tasks t on t.id = direct.task_id
                where direct.depends_on_task_id = @task_id and t.state = 'pending'
                  and not exists (
                    select 1 from app_task_dependencies d
                    join app_tasks prerequisite on prerequisite.id = d.depends_on_task_id
                    where d.task_id = t.id and d.depends_on_task_id <> @task_id
                      and prerequisite.state <> 'succeeded')
                order by t.plan_position, t.id
                """;
            var dependents = new List<PlanTaskData>();
            await using (var command = CreateCommand(connection, null, dependentsSql))
            {
                Add(command, "@task_id", task.Id);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    dependents.Add(ReadTask(reader, 0));
                }
            }
            return new TaskAttemptCompletionSnapshot(run, attempt, task, dependents);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CompleteTaskAttemptAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        TaskAttemptCompleteCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(connection, transaction, workItemId, workerId, commit.Task.RunId, now, cancellationToken);
            await EnsureExecutingRunVersionAsync(connection, transaction, commit.Task.RunId, commit.ExpectedRunVersion, cancellationToken);
            if (commit.FailedRole is { } role && role != "worker")
            {
                await using var check = CreateCommand(connection, transaction, """
                    select 1 from app_runs r
                    join app_role_model_settings m on m.version = r.role_model_version
                    join json_each(m.models_json, '$.userAgents') a
                    where r.id = @run and json_extract(a.value, '$.enabled') = 1
                      and json_extract(a.value, '$.id') = @role
                    """);
                Add(check, "@run", commit.Task.RunId);
                Add(check, "@role", role);
                if (await check.ExecuteScalarAsync(cancellationToken) == null)
                    throw new AiOrchestration.Application.Runs.TaskResultSchemaException("Role not enabled for this Run.");
            }
            const string attemptSql = """
                update app_task_attempts
                set state = @state, lease_owner = null, lease_expires_at = null,
                    completion_schema_version = @completion_schema_version,
                    completion_hash = @completion_hash, completion_response = @completion_response,
                    result_code = @result_code, error_code = @error_code,
                    runtime_model_id = @runtime_model_id,
                    prompt_template_version = @prompt_template_version,
                    public_output = @public_output, public_output_hash = @public_output_hash,
                    usage_json = @usage_json, finish_reason = @finish_reason,
                    finished_at = @finished_at,
                    updated_at = @updated_at, version = @new_version
                where id = @id and work_item_id = @work_item_id and task_id = @task_id and run_id = @run_id
                  and state = 'running' and lease_owner = @worker_id and lease_expires_at > @now
                  and version = @expected_version
                """;
            await using (var update = CreateCommand(connection, transaction, attemptSql))
            {
                Add(update, "@state", commit.Attempt.State);
                Add(update, "@completion_schema_version", commit.Attempt.CompletionSchemaVersion);
                Add(update, "@completion_hash", commit.Attempt.CompletionHash);
                Add(update, "@completion_response", commit.Attempt.CompletionResponseJson);
                Add(update, "@result_code", commit.Attempt.ResultCode);
                Add(update, "@error_code", commit.Attempt.ErrorCode);
                Add(update, "@runtime_model_id", commit.Attempt.RuntimeModelId);
                Add(update, "@prompt_template_version", commit.Attempt.PromptTemplateVersion);
                Add(update, "@public_output", commit.Attempt.PublicOutput);
                Add(update, "@public_output_hash", commit.Attempt.PublicOutputHash);
                Add(update, "@usage_json", commit.Attempt.UsageJson);
                Add(update, "@finish_reason", commit.Attempt.FinishReason);
                Add(update, "@finished_at", commit.Attempt.FinishedAt is null ? null : FormatDate(commit.Attempt.FinishedAt.Value));
                Add(update, "@updated_at", FormatDate(commit.Attempt.UpdatedAt));
                Add(update, "@new_version", commit.Attempt.Version);
                Add(update, "@id", commit.Attempt.Id);
                Add(update, "@work_item_id", workItemId);
                Add(update, "@task_id", commit.Task.Id);
                Add(update, "@run_id", commit.Task.RunId);
                Add(update, "@worker_id", workerId);
                Add(update, "@now", FormatDate(now));
                Add(update, "@expected_version", commit.ExpectedAttemptVersion);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new TaskAttemptConflictException("The Task Attempt changed before completion.");
                }
            }

            await UpdateTaskStateAsync(connection, transaction, commit.Task, commit.ExpectedTaskVersion, "running", cancellationToken);
            foreach (var task in commit.NewlyReadyTasks)
            {
                const string dependencyCheckSql = """
                    select count(*) from app_task_dependencies d
                    join app_tasks prerequisite on prerequisite.id = d.depends_on_task_id
                    where d.task_id = @task_id and prerequisite.state <> 'succeeded'
                    """;
                await using (var check = CreateCommand(connection, transaction, dependencyCheckSql))
                {
                    Add(check, "@task_id", task.Id);
                    if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                    {
                        throw new TaskAttemptConflictException("A dependent Task is not ready to be released.");
                    }
                }
                await UpdateTaskStateAsync(connection, transaction, task, task.Version - 1, "pending", cancellationToken);
            }

            await InsertMatchingEventsAsync(
                connection,
                transaction,
                commit.Task.RunId,
                commit.Events,
                commit.OutboxMessages,
                cancellationToken);
        }, cancellationToken);

    public async Task<RunTaskOutcomeSnapshot> GetRunTaskOutcomeSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken)
    {
        var run = await GetRunAsync(runId, cancellationToken)
            ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string taskSql = """
                select id, plan_id, run_id, project_id, task_key, type, title, objective,
                       acceptance_criteria, required_capabilities, risk_level, state,
                       plan_position, attempt_count, max_attempts, created_at, updated_at, version
                from app_tasks where run_id = @run_id order by plan_position, id
                """;
            var tasks = new List<PlanTaskData>();
            await using (var command = CreateCommand(connection, null, taskSql))
            {
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    tasks.Add(ReadTask(reader, 0));
                }
            }

            const string dependencySql = """
                select d.plan_id, d.task_id, d.depends_on_task_id
                from app_task_dependencies d
                join app_tasks t on t.id = d.task_id
                where t.run_id = @run_id
                order by t.plan_position, d.depends_on_task_id
                """;
            var dependencies = new List<PlanDependencyData>();
            await using (var command = CreateCommand(connection, null, dependencySql))
            {
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    dependencies.Add(new PlanDependencyData(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                }
            }

            const string attemptsSql = """
                select a.id, a.work_item_id, a.task_id, a.run_id, a.project_id, a.attempt_number,
                       a.state, a.lease_owner, a.lease_expires_at, a.completion_schema_version,
                       a.completion_hash, a.completion_response, a.result_code, a.error_code,
                       a.started_at, a.finished_at, a.created_at, a.updated_at, a.version,
                       a.runtime_model_id, a.prompt_template_version, a.public_output,
                       a.public_output_hash, a.usage_json, a.finish_reason
                from app_task_attempts a
                where a.run_id = @run_id
                  and a.attempt_number = (select max(x.attempt_number) from app_task_attempts x where x.task_id = a.task_id)
                order by a.task_id
                """;
            var attempts = new List<TaskAttemptData>();
            await using (var command = CreateCommand(connection, null, attemptsSql))
            {
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    attempts.Add(ReadAttempt(reader, 0));
                }
            }

            const string outcomeSql = """
                select id, work_item_id, run_id, committed_by_worker_id, outcome_schema_version,
                       outcome_kind, outcome_hash, answer_candidate_id, response_json, created_at
                from app_run_task_outcomes where work_item_id = @work_item_id and run_id = @run_id
                """;
            RunTaskOutcomeData? outcome = null;
            await using (var command = CreateCommand(connection, null, outcomeSql))
            {
                Add(command, "@work_item_id", workItemId);
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    outcome = new RunTaskOutcomeData(
                        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        reader.GetString(4), reader.GetString(5), reader.GetString(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8), ParseDate(reader.GetString(9)));
                }
            }
            return new RunTaskOutcomeSnapshot(run, tasks, dependencies, attempts, outcome);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CommitRunTaskOutcomeAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        RunTaskOutcomeCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(connection, transaction, workItemId, workerId, commit.Run.Id, now, cancellationToken);
            await EnsureExecutingRunVersionAsync(connection, transaction, commit.Run.Id, commit.ExpectedRunVersion, cancellationToken);
            const string runningSql = "select count(*) from app_task_attempts where run_id = @run_id and state = 'running'";
            await using (var command = CreateCommand(connection, transaction, runningSql))
            {
                Add(command, "@run_id", commit.Run.Id);
                if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                {
                    throw new RunOutcomeConflictException("RUN_OUTCOME_NOT_READY", "A Task Attempt is still running.");
                }
            }

            foreach (var task in commit.CancelledTasks)
            {
                const string cancelTaskSql = """
                    update app_tasks
                    set state = 'cancelled', updated_at = @updated_at, version = @new_version
                    where id = @task_id and run_id = @run_id and state in ('pending', 'ready')
                      and version = @expected_version
                    """;
                await using var taskUpdate = CreateCommand(connection, transaction, cancelTaskSql);
                Add(taskUpdate, "@updated_at", FormatDate(task.UpdatedAt));
                Add(taskUpdate, "@new_version", task.Version);
                Add(taskUpdate, "@task_id", task.Id);
                Add(taskUpdate, "@run_id", task.RunId);
                Add(taskUpdate, "@expected_version", task.Version - 1);
                if (await taskUpdate.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new RunOutcomeConflictException("RUN_OUTCOME_CONFLICT", "A Task changed before outcome commit.");
                }
            }

            if (commit.AnswerCandidate is not null)
            {
                const string candidateSql = """
                    insert into app_answer_candidates(
                        id, run_id, project_id, source_task_id, source_attempt_id,
                        public_output_hash, state, created_at)
                    values (@id, @run_id, @project_id, @task_id, @attempt_id, @hash, @state, @created_at)
                    """;
                await using var candidate = CreateCommand(connection, transaction, candidateSql);
                Add(candidate, "@id", commit.AnswerCandidate.Id);
                Add(candidate, "@run_id", commit.AnswerCandidate.RunId);
                Add(candidate, "@project_id", commit.AnswerCandidate.ProjectId);
                Add(candidate, "@task_id", commit.AnswerCandidate.SourceTaskId);
                Add(candidate, "@attempt_id", commit.AnswerCandidate.SourceAttemptId);
                Add(candidate, "@hash", commit.AnswerCandidate.PublicOutputHash);
                Add(candidate, "@state", commit.AnswerCandidate.State);
                Add(candidate, "@created_at", FormatDate(commit.AnswerCandidate.CreatedAt));
                await candidate.ExecuteNonQueryAsync(cancellationToken);
            }

            const string runSql = """
                update app_runs
                set state = @state, completion_reason = @completion_reason,
                    completed_at = @completed_at, updated_at = @updated_at, version = @new_version
                where id = @run_id and state = 'executing' and version = @expected_version
                """;
            await using (var run = CreateCommand(connection, transaction, runSql))
            {
                Add(run, "@state", FormatRunState(commit.Run.State));
                Add(run, "@completion_reason", commit.Run.CompletionReason);
                Add(run, "@completed_at", commit.Run.CompletedAt is null ? null : FormatDate(commit.Run.CompletedAt.Value));
                Add(run, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(run, "@new_version", commit.Run.Version);
                Add(run, "@run_id", commit.Run.Id);
                Add(run, "@expected_version", commit.ExpectedRunVersion);
                if (await run.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new RunOutcomeConflictException("RUN_OUTCOME_CONFLICT", "The Run changed before outcome commit.");
                }
            }

            const string workSql = """
                update ops_work_items
                set state = @state, lease_owner = null, lease_expires_at = null, updated_at = @updated_at
                where id = @work_item_id and run_id = @run_id and state = 'running'
                  and lease_owner = @worker_id and lease_expires_at > @now
                """;
            await using (var work = CreateCommand(connection, transaction, workSql))
            {
                Add(work, "@state", commit.Outcome.OutcomeKind == "failed" ? "failed" : "completed");
                Add(work, "@updated_at", FormatDate(now));
                Add(work, "@work_item_id", workItemId);
                Add(work, "@run_id", commit.Run.Id);
                Add(work, "@worker_id", workerId);
                Add(work, "@now", FormatDate(now));
                if (await work.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new WorkLeaseLostException("The work lease was lost before outcome commit.");
                }
            }

            if (commit.ReviewWorkItem is not null)
            {
                await InsertWorkItemAsync(connection, transaction, commit.ReviewWorkItem, cancellationToken);
            }

            const string outcomeSql = """
                insert into app_run_task_outcomes(
                    id, work_item_id, run_id, committed_by_worker_id, outcome_schema_version,
                    outcome_kind, outcome_hash, answer_candidate_id, response_json, created_at)
                values (@id, @work_item_id, @run_id, @worker_id, @schema, @kind, @hash, @candidate_id, @response, @created_at)
                """;
            await using (var outcome = CreateCommand(connection, transaction, outcomeSql))
            {
                Add(outcome, "@id", commit.Outcome.Id);
                Add(outcome, "@work_item_id", commit.Outcome.WorkItemId);
                Add(outcome, "@run_id", commit.Outcome.RunId);
                Add(outcome, "@worker_id", commit.Outcome.CommittedByWorkerId);
                Add(outcome, "@schema", commit.Outcome.OutcomeSchemaVersion);
                Add(outcome, "@kind", commit.Outcome.OutcomeKind);
                Add(outcome, "@hash", commit.Outcome.OutcomeHash);
                Add(outcome, "@candidate_id", commit.Outcome.AnswerCandidateId);
                Add(outcome, "@response", commit.Outcome.ResponseJson);
                Add(outcome, "@created_at", FormatDate(commit.Outcome.CreatedAt));
                await outcome.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertMatchingEventsAsync(connection, transaction, commit.Run.Id, commit.Events, commit.OutboxMessages, cancellationToken);
        }, cancellationToken);

    public async Task<CriticReviewSnapshot?> GetCriticReviewSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken)
    {
        var run = await GetRunAsync(runId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string contextSql = """
                select w.work_type, w.state, w.lease_owner, w.lease_expires_at,
                       c.id, c.run_id, c.project_id, c.public_output_hash,
                       a.public_output, m.public_content
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                join app_answer_candidates c on c.run_id = r.id
                join app_task_attempts a on a.id = c.source_attempt_id
                join app_messages m on m.id = r.request_message_id
                where w.id = @work_item_id and w.run_id = @run_id
                """;
            string? workType = null;
            string? workState = null;
            string? leaseOwner = null;
            DateTimeOffset? leaseExpiresAt = null;
            CriticCandidateData? candidate = null;
            string? requestText = null;
            await using (var command = CreateCommand(connection, null, contextSql))
            {
                Add(command, "@work_item_id", workItemId);
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return null;
                }

                workType = reader.GetString(0);
                workState = reader.GetString(1);
                leaseOwner = reader.IsDBNull(2) ? null : reader.GetString(2);
                leaseExpiresAt = reader.IsDBNull(3) ? null : ParseDate(reader.GetString(3));
                candidate = new CriticCandidateData(
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8));
                requestText = reader.GetString(9);
            }

            const string requirementsSql = """
                select task_key, objective, acceptance_criteria
                from app_tasks
                where run_id = @run_id
                order by plan_position, id
                """;
            var requirements = new List<CriticRequirementData>();
            await using (var command = CreateCommand(connection, null, requirementsSql))
            {
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    requirements.Add(new CriticRequirementData(
                        reader.GetString(0),
                        reader.GetString(1),
                        JsonSerializer.Deserialize<string[]>(reader.GetString(2)) ?? []));
                }
            }

            const string reviewSql = """
                select id, work_item_id, run_id, answer_candidate_id, review_hash,
                       response_json, committed_by_worker_id
                from app_critic_reviews
                where work_item_id = @work_item_id and run_id = @run_id
                """;
            PersistedCriticReviewData? persisted = null;
            await using (var command = CreateCommand(connection, null, reviewSql))
            {
                Add(command, "@work_item_id", workItemId);
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    persisted = new PersistedCriticReviewData(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetString(6));
                }
            }

            return new CriticReviewSnapshot(
                run,
                workItemId,
                workType!,
                workState!,
                leaseOwner,
                leaseExpiresAt,
                candidate!,
                requestText!,
                requirements,
                persisted);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CommitCriticReviewAsync(
        CriticReviewCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(
                connection,
                transaction,
                commit.WorkItemId,
                commit.WorkerId,
                commit.Run.Id,
                commit.CommittedAt,
                cancellationToken);

            const string contextSql = """
                select count(*)
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                join app_answer_candidates c on c.run_id = r.id
                where w.id = @work_item_id
                  and w.work_type = 'run.review.v1'
                  and w.run_id = @run_id
                  and r.state = 'criticizing'
                  and r.version = @expected_version
                  and c.id = @candidate_id
                  and c.public_output_hash = @candidate_hash
                """;
            await using (var context = CreateCommand(connection, transaction, contextSql))
            {
                Add(context, "@work_item_id", commit.WorkItemId);
                Add(context, "@run_id", commit.Run.Id);
                Add(context, "@expected_version", commit.ExpectedRunVersion);
                Add(context, "@candidate_id", commit.ExpectedCandidateId);
                Add(context, "@candidate_hash", commit.ExpectedCandidateOutputHash);
                if (Convert.ToInt64(await context.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
                {
                    throw new CriticReviewConflictException("CRITIC_CONTEXT_CONFLICT", "The Critic context changed before commit.");
                }
            }

            const string runSql = """
                update app_runs
                set state = @state,
                    completion_reason = @completion_reason,
                    revision_count = @revision_count,
                    completed_at = @completed_at,
                    updated_at = @updated_at,
                    version = @new_version
                where id = @run_id and state = 'criticizing' and version = @expected_version
                """;
            await using (var run = CreateCommand(connection, transaction, runSql))
            {
                Add(run, "@state", FormatRunState(commit.Run.State));
                Add(run, "@completion_reason", commit.Run.CompletionReason);
                Add(run, "@revision_count", commit.Run.RevisionCount);
                Add(run, "@completed_at", commit.Run.CompletedAt is null ? null : FormatDate(commit.Run.CompletedAt.Value));
                Add(run, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(run, "@new_version", commit.Run.Version);
                Add(run, "@run_id", commit.Run.Id);
                Add(run, "@expected_version", commit.ExpectedRunVersion);
                if (await run.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new CriticReviewConflictException("CRITIC_CONTEXT_CONFLICT", "The Run changed before Critic commit.");
                }
            }

            const string workSql = """
                update ops_work_items
                set state = 'completed', lease_owner = null, lease_expires_at = null, updated_at = @updated_at
                where id = @work_item_id and work_type = 'run.review.v1' and run_id = @run_id
                  and state = 'running' and lease_owner = @worker_id and lease_expires_at > @now
                """;
            await using (var work = CreateCommand(connection, transaction, workSql))
            {
                Add(work, "@updated_at", FormatDate(commit.CommittedAt));
                Add(work, "@work_item_id", commit.WorkItemId);
                Add(work, "@run_id", commit.Run.Id);
                Add(work, "@worker_id", commit.WorkerId);
                Add(work, "@now", FormatDate(commit.CommittedAt));
                if (await work.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new WorkLeaseLostException("The Review work Lease was lost before Critic commit.");
                }
            }

            if (commit.NextWorkItem is not null)
            {
                await InsertWorkItemAsync(connection, transaction, commit.NextWorkItem, cancellationToken);
            }

            const string reviewSql = """
                insert into app_critic_reviews(
                    id, project_id, run_id, work_item_id, answer_candidate_id,
                    committed_by_worker_id, result_schema_version, decision,
                    findings_json, review_hash, response_json, next_work_item_id, created_at)
                values (@id, @project_id, @run_id, @work_item_id, @candidate_id,
                    @worker_id, @schema, @decision, @findings, @hash, @response, @next_work_item_id, @created_at)
                """;
            await using (var review = CreateCommand(connection, transaction, reviewSql))
            {
                Add(review, "@id", commit.Review.Id);
                Add(review, "@project_id", commit.Review.ProjectId);
                Add(review, "@run_id", commit.Review.RunId);
                Add(review, "@work_item_id", commit.Review.WorkItemId);
                Add(review, "@candidate_id", commit.Review.AnswerCandidateId);
                Add(review, "@worker_id", commit.Review.CommittedByWorkerId);
                Add(review, "@schema", commit.Review.ResultSchemaVersion);
                Add(review, "@decision", commit.Review.Decision);
                Add(review, "@findings", commit.Review.FindingsJson);
                Add(review, "@hash", commit.Review.ReviewHash);
                Add(review, "@response", commit.Review.ResponseJson);
                Add(review, "@next_work_item_id", commit.Review.NextWorkItemId);
                Add(review, "@created_at", FormatDate(commit.Review.CreatedAt));
                await review.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertMatchingEventsAsync(
                connection,
                transaction,
                commit.Run.Id,
                commit.Events,
                commit.OutboxMessages,
                cancellationToken);
        }, cancellationToken);

    public Task CommitCriticGenerationFailureAsync(
        CriticGenerationFailureCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(
                connection,
                transaction,
                commit.WorkItemId,
                commit.WorkerId,
                commit.Run.Id,
                commit.CommittedAt,
                cancellationToken);
            if (commit.Event.EventType != "run.failed.v1"
                || commit.OutboxMessage.EventType != commit.Event.EventType
                || commit.OutboxMessage.PayloadJson != commit.Event.PayloadJson)
            {
                throw new ArgumentException("The Critic generation failure Event and Outbox payload must match.", nameof(commit));
            }

            const string runSql = """
                update app_runs
                set state = 'failed',
                    completion_reason = @completion_reason,
                    completed_at = @completed_at,
                    updated_at = @updated_at,
                    version = @new_version
                where id = @run_id and state = 'criticizing' and version = @expected_version
                """;
            await using (var run = CreateCommand(connection, transaction, runSql))
            {
                Add(run, "@completion_reason", commit.Run.CompletionReason);
                Add(run, "@completed_at", commit.Run.CompletedAt is null ? null : FormatDate(commit.Run.CompletedAt.Value));
                Add(run, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(run, "@new_version", commit.Run.Version);
                Add(run, "@run_id", commit.Run.Id);
                Add(run, "@expected_version", commit.ExpectedRunVersion);
                if (await run.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new CriticReviewConflictException(
                        "CRITIC_GENERATION_RESULT_CONFLICT",
                        "The Run changed before Critic generation failure committed.");
                }
            }

            const string workSql = """
                update ops_work_items
                set state = 'failed', lease_owner = null, lease_expires_at = null, updated_at = @updated_at
                where id = @work_item_id and work_type = 'run.review.v1' and run_id = @run_id
                  and state = 'running' and lease_owner = @worker_id and lease_expires_at > @now
                """;
            await using (var work = CreateCommand(connection, transaction, workSql))
            {
                Add(work, "@updated_at", FormatDate(commit.CommittedAt));
                Add(work, "@work_item_id", commit.WorkItemId);
                Add(work, "@run_id", commit.Run.Id);
                Add(work, "@worker_id", commit.WorkerId);
                Add(work, "@now", FormatDate(commit.CommittedAt));
                if (await work.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new WorkLeaseLostException("The Review work Lease was lost before Critic generation failure committed.");
                }
            }

            var nextSequence = await GetNextRunEventSequenceAsync(
                connection,
                transaction,
                commit.Run.Id,
                cancellationToken);
            await InsertRunEventAsync(
                connection,
                transaction,
                commit.Event with { Sequence = nextSequence },
                cancellationToken);
            await InsertOutboxMessageAsync(connection, transaction, commit.OutboxMessage, cancellationToken);
        }, cancellationToken);

    public async Task<VerificationSnapshot?> GetVerificationSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken)
    {
        var run = await GetRunAsync(runId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string contextSql = """
                select w.work_type, w.state, w.lease_owner, w.lease_expires_at,
                       c.id, c.run_id, c.project_id, c.public_output_hash,
                       a.public_output, c.source_task_id, cr.id, cr.decision
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                join app_answer_candidates c on c.run_id = r.id
                join app_task_attempts a on a.id = c.source_attempt_id
                left join app_critic_reviews cr on cr.run_id = r.id and cr.answer_candidate_id = c.id
                where w.id = @work_item_id and w.run_id = @run_id
                """;
            string? workType = null;
            string? workState = null;
            string? leaseOwner = null;
            DateTimeOffset? leaseExpiresAt = null;
            VerificationCandidateData? candidate = null;
            string? sourceReviewId = null;
            string? sourceReviewDecision = null;
            await using (var command = CreateCommand(connection, null, contextSql))
            {
                Add(command, "@work_item_id", workItemId);
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return null;
                }
                workType = reader.GetString(0);
                workState = reader.GetString(1);
                leaseOwner = reader.IsDBNull(2) ? null : reader.GetString(2);
                leaseExpiresAt = reader.IsDBNull(3) ? null : ParseDate(reader.GetString(3));
                candidate = new VerificationCandidateData(
                    reader.GetString(4), reader.GetString(5), reader.GetString(6),
                    reader.GetString(7), reader.GetString(8), reader.GetString(9));
                sourceReviewId = reader.IsDBNull(10) ? null : reader.GetString(10);
                sourceReviewDecision = reader.IsDBNull(11) ? null : reader.GetString(11);
            }

            const string batchSql = """
                select id, work_item_id, run_id, answer_candidate_id, verification_hash,
                       response_json, committed_by_worker_id
                from app_verification_batches
                where work_item_id = @work_item_id and run_id = @run_id
                """;
            PersistedVerificationBatchData? persisted = null;
            await using (var command = CreateCommand(connection, null, batchSql))
            {
                Add(command, "@work_item_id", workItemId);
                Add(command, "@run_id", runId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    persisted = new PersistedVerificationBatchData(
                        reader.GetString(0), reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6));
                }
            }

            return new VerificationSnapshot(
                run,
                workItemId,
                workType!,
                workState!,
                leaseOwner,
                leaseExpiresAt,
                candidate!,
                sourceReviewId,
                sourceReviewDecision,
                persisted);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task CommitVerificationAsync(
        VerificationCommit commit,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureRunWorkLeaseAsync(
                connection, transaction, commit.WorkItemId, commit.WorkerId,
                commit.Run.Id, commit.CommittedAt, cancellationToken);

            const string contextSql = """
                select count(*)
                from ops_work_items w
                join app_runs r on r.id = w.run_id
                join app_answer_candidates c on c.run_id = r.id
                left join app_critic_reviews cr on cr.run_id = r.id and cr.answer_candidate_id = c.id
                where w.id = @work_item_id
                  and w.work_type = 'run.verify.v1'
                  and w.run_id = @run_id
                  and r.state = 'verifying'
                  and r.version = @expected_version
                  and c.id = @candidate_id
                  and c.public_output_hash = @candidate_hash
                  and ((cr.id = @review_id and cr.decision = 'accepted' and @skip_review = 0)
                    or (@skip_review = 1 and @review_id is null and cr.id is null))
                """;
            await using (var context = CreateCommand(connection, transaction, contextSql))
            {
                Add(context, "@work_item_id", commit.WorkItemId);
                Add(context, "@run_id", commit.Run.Id);
                Add(context, "@expected_version", commit.ExpectedRunVersion);
                Add(context, "@candidate_id", commit.ExpectedCandidateId);
                Add(context, "@candidate_hash", commit.ExpectedCandidateOutputHash);
                Add(context, "@skip_review", commit.Run.UseCritic ? 0 : 1);
                Add(context, "@review_id", commit.ExpectedSourceReviewId);
                if (Convert.ToInt64(await context.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
                {
                    throw new VerificationConflictException("VERIFICATION_CONTEXT_CONFLICT", "The verification context changed before commit.");
                }
            }

            if (commit.Claims.Count != 1
                || commit.Verifications.Count != 1
                || commit.Verifications[0].ClaimId != commit.Claims[0].Id
                || commit.Verifications[0].VerificationBatchId != commit.Batch.Id)
            {
                throw new ArgumentException("The verification commit must contain one matching Claim and result.", nameof(commit));
            }

            if (commit.NextWorkItem is not null)
            {
                await InsertWorkItemAsync(connection, transaction, commit.NextWorkItem, cancellationToken);
            }

            const string runSql = """
                update app_runs
                set state = @state, completion_reason = @reason, completed_at = @completed_at, updated_at = @updated_at, version = @new_version
                where id = @run_id and state = 'verifying' and version = @expected_version
                """;
            await using (var runCommand = CreateCommand(connection, transaction, runSql))
            {
                Add(runCommand, "@state", FormatRunState(commit.Run.State));
                Add(runCommand, "@reason", commit.Run.CompletionReason);
                Add(runCommand, "@completed_at", commit.Run.CompletedAt is { } at ? FormatDate(at) : null);
                Add(runCommand, "@updated_at", FormatDate(commit.Run.UpdatedAt));
                Add(runCommand, "@new_version", commit.Run.Version);
                Add(runCommand, "@run_id", commit.Run.Id);
                Add(runCommand, "@expected_version", commit.ExpectedRunVersion);
                if (await runCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new VerificationConflictException("VERIFICATION_CONTEXT_CONFLICT", "The Run changed before verification committed.");
                }
            }

            const string workSql = """
                update ops_work_items
                set state = 'completed', lease_owner = null, lease_expires_at = null, updated_at = @updated_at
                where id = @work_item_id and work_type = 'run.verify.v1' and run_id = @run_id
                  and state = 'running' and lease_owner = @worker_id and lease_expires_at > @now
                """;
            await using (var work = CreateCommand(connection, transaction, workSql))
            {
                Add(work, "@updated_at", FormatDate(commit.CommittedAt));
                Add(work, "@work_item_id", commit.WorkItemId);
                Add(work, "@run_id", commit.Run.Id);
                Add(work, "@worker_id", commit.WorkerId);
                Add(work, "@now", FormatDate(commit.CommittedAt));
                if (await work.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new WorkLeaseLostException("The Verify work Lease was lost before verification committed.");
                }
            }

            const string batchSql = """
                insert into app_verification_batches(
                    id, project_id, run_id, work_item_id, answer_candidate_id,
                    source_critic_review_id, committed_by_worker_id, context_schema_version,
                    result_schema_version, verifier_version, verification_hash, response_json,
                    next_work_item_id, created_at)
                values (@id, @project_id, @run_id, @work_item_id, @candidate_id,
                    @review_id, @worker_id, @context_schema, @result_schema,
                    @verifier_version, @hash, @response, @next_work_item_id, @created_at)
                """;
            await using (var batch = CreateCommand(connection, transaction, batchSql))
            {
                Add(batch, "@id", commit.Batch.Id);
                Add(batch, "@project_id", commit.Batch.ProjectId);
                Add(batch, "@run_id", commit.Batch.RunId);
                Add(batch, "@work_item_id", commit.Batch.WorkItemId);
                Add(batch, "@candidate_id", commit.Batch.AnswerCandidateId);
                Add(batch, "@review_id", commit.Batch.SourceCriticReviewId);
                Add(batch, "@worker_id", commit.Batch.CommittedByWorkerId);
                Add(batch, "@context_schema", commit.Batch.ContextSchemaVersion);
                Add(batch, "@result_schema", commit.Batch.ResultSchemaVersion);
                Add(batch, "@verifier_version", commit.Batch.VerifierVersion);
                Add(batch, "@hash", commit.Batch.VerificationHash);
                Add(batch, "@response", commit.Batch.ResponseJson);
                Add(batch, "@next_work_item_id", commit.Batch.NextWorkItemId);
                Add(batch, "@created_at", FormatDate(commit.Batch.CreatedAt));
                await batch.ExecuteNonQueryAsync(cancellationToken);
            }

            const string claimSql = """
                insert into app_claims(
                    id, project_id, run_id, task_id, answer_candidate_id,
                    verification_batch_id, claim_key, text, claim_type, confidence, created_at)
                values (@id, @project_id, @run_id, @task_id, @candidate_id,
                    @batch_id, @claim_key, @text, @claim_type, null, @created_at)
                """;
            foreach (var item in commit.Claims)
            {
                await using var claim = CreateCommand(connection, transaction, claimSql);
                Add(claim, "@id", item.Id);
                Add(claim, "@project_id", item.ProjectId);
                Add(claim, "@run_id", item.RunId);
                Add(claim, "@task_id", item.TaskId);
                Add(claim, "@candidate_id", item.AnswerCandidateId);
                Add(claim, "@batch_id", item.VerificationBatchId);
                Add(claim, "@claim_key", item.ClaimKey);
                Add(claim, "@text", item.Text);
                Add(claim, "@claim_type", item.ClaimType);
                Add(claim, "@created_at", FormatDate(item.CreatedAt));
                await claim.ExecuteNonQueryAsync(cancellationToken);
            }

            const string verificationSql = """
                insert into app_verifications(
                    id, verification_batch_id, claim_id, method, status,
                    observed, artifact_id, verified_at, verifier_version)
                values (@id, @batch_id, @claim_id, @method, @status,
                    @observed, null, @verified_at, @verifier_version)
                """;
            foreach (var item in commit.Verifications)
            {
                await using var verification = CreateCommand(connection, transaction, verificationSql);
                Add(verification, "@id", item.Id);
                Add(verification, "@batch_id", item.VerificationBatchId);
                Add(verification, "@claim_id", item.ClaimId);
                Add(verification, "@method", item.Method);
                Add(verification, "@status", item.Status);
                Add(verification, "@observed", item.Observed);
                Add(verification, "@verified_at", FormatDate(item.VerifiedAt));
                Add(verification, "@verifier_version", item.VerifierVersion);
                await verification.ExecuteNonQueryAsync(cancellationToken);
            }

            if (!commit.Run.UseJudge && commit.Run.State == RunState.Completed)
            {
                await using var publish = CreateCommand(connection, transaction, PublishAnswerSql);
                Add(publish, "@run", commit.Run.Id);
                var messageId = $"msg_{Guid.CreateVersion7():N}";
                Add(publish, "@message", messageId);
                Add(publish, "@body", await PreparePublicationAsync(connection, transaction, commit.Run.Id,
                    messageId, commit.Claims.Single().Text, cancellationToken));
                Add(publish, "@now", FormatDate(commit.Run.UpdatedAt));
                await publish.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertMatchingEventsAsync(
                connection, transaction, commit.Run.Id, commit.Events, commit.OutboxMessages, cancellationToken);
        }, cancellationToken);

    public async Task<OutboxDispatchMessage?> GetNextDueOutboxMessageAsync(
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            const string sql = """
                select id, aggregate_type, aggregate_id, event_type, event_version, payload,
                       created_at, available_at, attempt_count
                from ops_outbox_messages
                where processed_at is null
                  and failed_at is null
                  and available_at <= @now
                  and attempt_count < @max_attempts
                order by available_at, created_at, id
                limit 1
                """;
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@now", FormatDate(now));
            Add(command, "@max_attempts", maxAttempts);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new OutboxDispatchMessage(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetString(5),
                    ParseDate(reader.GetString(6)),
                    ParseDate(reader.GetString(7)),
                    reader.GetInt32(8))
                : null;
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    public Task MarkOutboxMessageProcessedAsync(
        string messageId,
        int expectedAttemptCount,
        DateTimeOffset processedAt,
        CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string sql = """
                update ops_outbox_messages
                set processed_at = @processed_at,
                    attempt_count = attempt_count + 1,
                    last_error = null
                where id = @id
                  and processed_at is null
                  and failed_at is null
                  and attempt_count = @expected_attempt_count
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@processed_at", FormatDate(processedAt));
            Add(command, "@id", messageId);
            Add(command, "@expected_attempt_count", expectedAttemptCount);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new ConcurrencyConflictException("The Outbox message changed after it was selected.");
            }
        }, cancellationToken);

    public Task RecordOutboxMessageFailureAsync(
        string messageId,
        int expectedAttemptCount,
        DateTimeOffset failedAt,
        DateTimeOffset? nextAvailableAt,
        string errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        if (errorCode.Length > 100 || errorCode.Any(character => character is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9') and not '_'))
        {
            throw new ArgumentException("An Outbox error code must use uppercase ASCII letters, digits, or underscores.", nameof(errorCode));
        }

        return ExecuteWriteAsync(async (connection, transaction) =>
        {
            const string sql = """
                update ops_outbox_messages
                set available_at = coalesce(@next_available_at, available_at),
                    failed_at = case when @next_available_at is null then @failed_at else null end,
                    attempt_count = attempt_count + 1,
                    last_error = @last_error
                where id = @id
                  and processed_at is null
                  and failed_at is null
                  and attempt_count = @expected_attempt_count
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@next_available_at", nextAvailableAt is null ? null : FormatDate(nextAvailableAt.Value));
            Add(command, "@failed_at", FormatDate(failedAt));
            Add(command, "@last_error", errorCode);
            Add(command, "@id", messageId);
            Add(command, "@expected_attempt_count", expectedAttemptCount);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new ConcurrencyConflictException("The Outbox message changed after it was selected.");
            }
        }, cancellationToken);
    }

    public void Dispose() => _writeGate.Dispose();

    private async Task ExecuteWriteAsync(
        Func<SqliteConnection, SqliteTransaction, Task> operation,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                await operation(connection, transaction);
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken, bool mapForSearch = false)
    {
        // Keep file mappings out of pooled connections, in particular the writer and migration paths.
        bool mapped = mapForSearch && Environment.Is64BitProcess;
        var connection = new SqliteConnection(mapped
            ? new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ToString()
            : connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await SqliteSchema.ConfigureConnectionAsync(connection, cancellationToken);
            if (mapped)
            {
                // Advisory upper bound. SQLite reads unmapped pages through its normal pager.
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA mmap_size = 1073741824;";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<string?> FindProjectScopeAsync(
        string sql,
        string id,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = CreateCommand(connection, null, sql);
            Add(command, "@id", id);
            return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }
        catch (SqliteException exception)
        {
            throw Map(exception);
        }
    }

    private static async Task SaveChatCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ChatConversation chat,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        await InsertMissingRecordsAsync(connection, transaction, chat, cancellationToken);

        const string updateSql = """
            update app_chats
            set title = @title, active_branch_id = @active_branch_id,
                current_system_prompt_version_id = @prompt_id,
                chat_folder_id = @chat_folder_id,
                updated_at = @updated_at,
                version = @new_version
            where id = @chat_id and project_id = @project_id and version = @expected_version
            """;
        await using var command = CreateCommand(connection, transaction, updateSql);
        Add(command, "@title", chat.Title);
        Add(command, "@active_branch_id", chat.ActiveBranchId);
        Add(command, "@prompt_id", chat.CurrentSystemPromptVersionId);
        Add(command, "@chat_folder_id", chat.ChatFolderId);
        Add(command, "@updated_at", FormatDate(DateTimeOffset.UtcNow));
        Add(command, "@new_version", chat.Version);
        Add(command, "@chat_id", chat.Id);
        Add(command, "@project_id", chat.ProjectId);
        Add(command, "@expected_version", expectedVersion);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new ConcurrencyConflictException("The chat changed after it was loaded.");
        }
    }

    private static async Task InsertConfigSnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ConfigSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        const string sql = """
            insert into app_config_snapshots(
                id, project_id, schema_version, config_json, config_hash, application_build, created_at)
            values (@id, @project_id, @schema_version, @config_json, @config_hash, @application_build, @created_at)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@id", snapshot.Id);
        Add(command, "@project_id", snapshot.ProjectId);
        Add(command, "@schema_version", snapshot.SchemaVersion);
        Add(command, "@config_json", snapshot.ConfigJson);
        Add(command, "@config_hash", snapshot.ConfigHash);
        Add(command, "@application_build", snapshot.ApplicationBuild);
        Add(command, "@created_at", FormatDate(snapshot.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RunExecution run,
        CancellationToken cancellationToken)
    {
        const string sql = $"""
            insert into app_runs(
                id, project_id, chat_id, chat_branch_id, request_message_id,
                system_prompt_version_id, reasoning_mode, state, route, completion_reason,
                config_snapshot_id, routing_decision_id, revision_count, max_revisions,
                deadline_at, started_at, completed_at, created_at, updated_at, version, role_model_version)
            values (
                @id, @project_id, @chat_id, @branch_id, @message_id,
                @prompt_id, @reasoning_mode, @state, null, @completion_reason,
                @config_id, null, @revision_count, @max_revisions,
                @deadline_at, @started_at, @completed_at, @created_at, @updated_at, @version,
                (select run_version from ({EffectiveRolesSql})))
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@id", run.Id);
        Add(command, "@project_id", run.ProjectId);
        Add(command, "@chat_id", run.ChatId);
        Add(command, "@branch_id", run.ChatBranchId);
        Add(command, "@message_id", run.RequestMessageId);
        Add(command, "@prompt_id", run.SystemPromptVersionId);
        Add(command, "@reasoning_mode", run.ReasoningMode);
        Add(command, "@state", FormatRunState(run.State));
        Add(command, "@completion_reason", run.CompletionReason);
        Add(command, "@config_id", run.ConfigSnapshotId);
        Add(command, "@revision_count", run.RevisionCount);
        Add(command, "@max_revisions", run.MaxRevisions);
        Add(command, "@deadline_at", run.DeadlineAt is null ? null : FormatDate(run.DeadlineAt.Value));
        Add(command, "@started_at", run.StartedAt is null ? null : FormatDate(run.StartedAt.Value));
        Add(command, "@completed_at", run.CompletedAt is null ? null : FormatDate(run.CompletedAt.Value));
        Add(command, "@created_at", FormatDate(run.CreatedAt));
        Add(command, "@updated_at", FormatDate(run.UpdatedAt));
        Add(command, "@version", run.Version);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertRunEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RunEventRecord runEvent,
        CancellationToken cancellationToken)
    {
        const string sql = """
            insert into app_run_events(
                id, run_id, sequence, event_type, event_version, payload, classification, created_at)
            values (@id, @run_id, @sequence, @event_type, @event_version, @payload, @classification, @created_at)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@id", runEvent.Id);
        Add(command, "@run_id", runEvent.RunId);
        Add(command, "@sequence", runEvent.Sequence);
        Add(command, "@event_type", runEvent.EventType);
        Add(command, "@event_version", runEvent.EventVersion);
        Add(command, "@payload", runEvent.PayloadJson);
        Add(command, "@classification", runEvent.Classification);
        Add(command, "@created_at", FormatDate(runEvent.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> GetNextRunEventSequenceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select coalesce(max(sequence), 0) + 1
            from app_run_events
            where run_id = @run_id
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@run_id", runId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task EnsureRunWorkLeaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string workItemId,
        string workerId,
        string runId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select count(*)
            from ops_work_items
            where id = @work_item_id
              and run_id = @run_id
              and state = 'running'
              and lease_owner = @worker_id
              and lease_expires_at > @now
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@work_item_id", workItemId);
        Add(command, "@run_id", runId);
        Add(command, "@worker_id", workerId);
        Add(command, "@now", FormatDate(now));
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
        {
            throw new WorkLeaseLostException("The work lease is missing, expired, cancelled, or owned by another Worker.");
        }
    }

    private static async Task EnsureActiveRoutingPolicyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ActiveRoutingPolicy activePolicy,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select count(*)
            from routing_policy_deployments d
            join routing_policy_versions p on p.id = d.policy_version_id
            join routing_feature_schemas s on s.id = p.feature_schema_id
            where d.id = @deployment_id
              and d.scope_type = 'global'
              and d.scope_id = 'global'
              and d.slot = 'active'
              and d.deactivated_at is null
              and p.id = @policy_version_id
              and p.version = @policy_version
              and p.policy_type = 'deterministic'
              and p.status = 'active'
              and s.id = @feature_schema_id
              and s.version = @feature_schema_version
              and s.status = 'active'
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@deployment_id", activePolicy.DeploymentId);
        Add(command, "@policy_version_id", activePolicy.PolicyVersionId);
        Add(command, "@policy_version", activePolicy.PolicyVersion);
        Add(command, "@feature_schema_id", activePolicy.FeatureSchemaId);
        Add(command, "@feature_schema_version", activePolicy.FeatureSchemaVersion);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
        {
            throw new ResourceConflictException(
                "ROUTING_POLICY_UNAVAILABLE",
                "The active Routing Policy changed before the Decision committed.");
        }
    }

    private static async Task InsertOutboxMessageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        OutboxMessage outbox,
        CancellationToken cancellationToken)
    {
        const string sql = """
            insert into ops_outbox_messages(
                id, aggregate_type, aggregate_id, event_type, event_version, payload,
                created_at, available_at, processed_at, failed_at, attempt_count, last_error)
            values (
                @id, @aggregate_type, @aggregate_id, @event_type, @event_version, @payload,
                @created_at, @available_at, null, null, 0, null)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@id", outbox.Id);
        Add(command, "@aggregate_type", outbox.AggregateType);
        Add(command, "@aggregate_id", outbox.AggregateId);
        Add(command, "@event_type", outbox.EventType);
        Add(command, "@event_version", outbox.EventVersion);
        Add(command, "@payload", outbox.PayloadJson);
        Add(command, "@created_at", FormatDate(outbox.CreatedAt));
        Add(command, "@available_at", FormatDate(outbox.AvailableAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertWorkItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        WorkItem workItem,
        CancellationToken cancellationToken)
    {
        const string sql = """
            insert into ops_work_items(
                id, work_type, run_id, task_id, priority, state, payload, available_at,
                lease_owner, lease_expires_at, attempt_count, max_attempts, created_at, updated_at)
            values (
                @id, @work_type, @run_id, null, @priority, @state, @payload, @available_at,
                null, null, 0, @max_attempts, @created_at, @updated_at)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@id", workItem.Id);
        Add(command, "@work_type", workItem.WorkType);
        Add(command, "@run_id", workItem.RunId);
        Add(command, "@priority", workItem.Priority);
        Add(command, "@state", workItem.State);
        Add(command, "@payload", workItem.PayloadJson);
        Add(command, "@available_at", FormatDate(workItem.AvailableAt));
        Add(command, "@max_attempts", workItem.MaxAttempts);
        Add(command, "@created_at", FormatDate(workItem.CreatedAt));
        Add(command, "@updated_at", FormatDate(workItem.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertChatAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ChatConversation chat,
        CancellationToken cancellationToken)
    {
        const string sql = """
            insert into app_chats(
                id, project_id, title, status, active_branch_id,
                current_system_prompt_version_id, chat_folder_id, created_at, updated_at, version)
            values (@id, @project_id, @title, 'active', @branch_id, @prompt_id, @chat_folder_id, @created_at, @created_at, @version)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@id", chat.Id);
        Add(command, "@project_id", chat.ProjectId);
        Add(command, "@title", chat.Title);
        Add(command, "@branch_id", chat.ActiveBranchId);
        Add(command, "@prompt_id", chat.CurrentSystemPromptVersionId);
        Add(command, "@chat_folder_id", chat.ChatFolderId);
        Add(command, "@created_at", FormatDate(chat.CreatedAt));
        Add(command, "@version", chat.Version);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertMissingRecordsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ChatConversation chat,
        CancellationToken cancellationToken)
    {
        foreach (var branch in chat.Branches.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal))
        {
            const string sql = """
                insert into app_chat_branches(
                    id, chat_id, parent_branch_id, branch_point_message_id, reason, created_at)
                values (@id, @chat_id, @parent_branch_id, @branch_point_message_id, @reason, @created_at)
                on conflict (id) do nothing
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@id", branch.Id);
            Add(command, "@chat_id", branch.ChatId);
            Add(command, "@parent_branch_id", branch.ParentBranchId);
            Add(command, "@branch_point_message_id", branch.BranchPointMessageId);
            Add(command, "@reason", FormatReason(branch.Reason));
            Add(command, "@created_at", FormatDate(branch.CreatedAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var prompt in chat.SystemPrompts.OrderBy(item => item.VersionNumber))
        {
            const string sql = """
                insert into app_chat_system_prompt_versions(
                    id, chat_id, version_number, content_artifact_id, content_hash, created_at)
                values (@id, @chat_id, @version_number, @artifact_id, @content_hash, @created_at)
                on conflict (id) do nothing
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@id", prompt.Id);
            Add(command, "@chat_id", prompt.ChatId);
            Add(command, "@version_number", prompt.VersionNumber);
            Add(command, "@artifact_id", prompt.ContentArtifactId);
            Add(command, "@content_hash", prompt.ContentHash);
            Add(command, "@created_at", FormatDate(prompt.CreatedAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var message in chat.Messages.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal))
        {
            const string messageSql = """
                insert into app_messages(
                    id, chat_id, branch_id, parent_message_id, replaces_message_id,
                    role, public_content, classification, created_at)
                values (@id, @chat_id, @branch_id, @parent_message_id, @replaces_message_id,
                        @role, @content, @classification, @created_at)
                on conflict (id) do nothing
                """;
            await using (var command = CreateCommand(connection, transaction, messageSql))
            {
                Add(command, "@id", message.Id);
                Add(command, "@chat_id", message.ChatId);
                Add(command, "@branch_id", message.BranchId);
                Add(command, "@parent_message_id", message.ParentMessageId);
                Add(command, "@replaces_message_id", message.ReplacesMessageId);
                Add(command, "@role", FormatRole(message.Role));
                Add(command, "@content", message.PublicContent);
                Add(command, "@classification", message.Classification);
                Add(command, "@created_at", FormatDate(message.CreatedAt));
                var inserted = await command.ExecuteNonQueryAsync(cancellationToken);
                if (inserted == 1 && message.Generation is { } generation && generation.SourceMessageId != message.Id)
                {
                    const string linkSql = """
                        insert into app_message_generation_sources(message_id, source_message_id)
                        values (@message, @source)
                        """;
                    await using var link = CreateCommand(connection, transaction, linkSql);
                    Add(link, "@message", message.Id);
                    Add(link, "@source", generation.SourceMessageId);
                    await link.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            foreach (var attachment in message.Attachments.OrderBy(item => item.Id, StringComparer.Ordinal))
            {
                const string attachmentSql = """
                    insert into app_message_attachments(
                        id, message_id, artifact_id, media_type, size_bytes,
                        width, height, frame_count, content_hash, validation_status, created_at)
                    values (@id, @message_id, @artifact_id, @media_type, @size_bytes,
                            @width, @height, @frame_count, @content_hash, 'valid', @created_at)
                    on conflict (id) do nothing
                    """;
                await using var command = CreateCommand(connection, transaction, attachmentSql);
                Add(command, "@id", attachment.Id);
                Add(command, "@message_id", message.Id);
                Add(command, "@artifact_id", attachment.ArtifactId);
                Add(command, "@media_type", attachment.MediaType);
                Add(command, "@size_bytes", attachment.SizeBytes);
                Add(command, "@width", attachment.Width);
                Add(command, "@height", attachment.Height);
                Add(command, "@frame_count", attachment.FrameCount);
                Add(command, "@content_hash", attachment.ContentHash);
                Add(command, "@created_at", FormatDate(message.CreatedAt));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static async Task<IReadOnlyList<ChatBranch>> LoadBranchesAsync(
        SqliteConnection connection,
        string chatId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select id, chat_id, parent_branch_id, branch_point_message_id, reason, created_at
            from app_chat_branches
            where chat_id = @chat_id
            order by created_at, id
            """;
        await using var command = CreateCommand(connection, null, sql);
        Add(command, "@chat_id", chatId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<ChatBranch>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ChatBranch(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                ParseReason(reader.GetString(4)),
                ParseDate(reader.GetString(5))));
        }

        return result;
    }

    private static async Task<IReadOnlyList<SystemPromptVersion>> LoadPromptsAsync(
        SqliteConnection connection,
        string chatId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select id, chat_id, version_number, content_artifact_id, content_hash, created_at
            from app_chat_system_prompt_versions
            where chat_id = @chat_id
            order by version_number
            """;
        await using var command = CreateCommand(connection, null, sql);
        Add(command, "@chat_id", chatId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<SystemPromptVersion>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new SystemPromptVersion(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                ParseDate(reader.GetString(5))));
        }

        return result;
    }

    private static async Task<IReadOnlyList<ChatMessage>> LoadMessagesAsync(
        SqliteConnection connection,
        string projectId,
        string chatId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select m.id, m.chat_id, m.branch_id, m.parent_message_id, m.replaces_message_id,
                   m.role, m.public_content, m.classification, m.created_at,
                   a.id, a.artifact_id, a.media_type, a.size_bytes, a.width, a.height,
                   a.frame_count, a.content_hash,
                   json_extract(t.usage_json, '$.output_tokens'), t.started_at, t.finished_at, t.finish_reason, origin.id,
                   case when json_valid(s.config_json) then json_extract(s.config_json, '$.web.provider') end
            from app_messages m
            left join app_message_attachments a on a.message_id = m.id and a.validation_status = 'valid'
            left join app_message_generation_sources link on link.message_id = m.id
            left join app_messages origin on origin.id = coalesce(link.source_message_id, m.id)
                and m.role = 'assistant' and m.replaces_message_id is null
                and origin.role = 'assistant' and origin.replaces_message_id is null
                and origin.classification = m.classification and origin.public_content = m.public_content
            left join app_runs r on r.project_id = @project_id and r.chat_id = origin.chat_id
                and r.chat_branch_id = origin.branch_id and r.request_message_id = origin.parent_message_id
                and r.state = 'completed' and r.completed_at = origin.created_at
            left join app_judge_results j on j.run_id = r.id
            left join app_answer_candidates c on c.run_id = r.id and c.project_id = r.project_id
                and (j.run_id is null or j.message_id = origin.id)
            left join app_task_attempts t on t.id = c.source_attempt_id and t.run_id = r.id and t.state = 'succeeded'
            left join app_config_snapshots s on s.id = r.config_snapshot_id and t.id is not null
            where m.chat_id = @chat_id
            order by m.created_at, m.id, a.id
            """;
        await using var command = CreateCommand(connection, null, sql);
        Add(command, "@project_id", projectId);
        Add(command, "@chat_id", chatId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new Dictionary<string, MessageRow>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            var messageId = reader.GetString(0);
            if (!rows.TryGetValue(messageId, out var row))
            {
                row = new MessageRow(
                    messageId,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    ParseRole(reader.GetString(5)),
                    reader.GetString(6),
                    reader.GetString(7),
                    ParseDate(reader.GetString(8)))
                {
                    Generation = reader.IsDBNull(18) ? null : new MessageGeneration(
                        reader.IsDBNull(17) ? null : reader.GetInt32(17),
                        reader.IsDBNull(19) ? null : (ParseDate(reader.GetString(19)) - ParseDate(reader.GetString(18))).TotalMilliseconds,
                        reader.IsDBNull(20) ? null : reader.GetString(20) switch
                        {
                            "stop" or "length" or "eos" or "eos_token" or "content_filter" or "tool_calls" => reader.GetString(20),
                            _ => null
                        },
                        reader.GetString(21))
                    {
                        WebSearchProvider = reader.IsDBNull(22) ? null : reader.GetString(22)
                    }
                };
                rows.Add(messageId, row);
            }

            if (!reader.IsDBNull(9))
            {
                row.Attachments.Add(new ImageAttachmentReference(
                    reader.GetString(9),
                    reader.GetString(10),
                    reader.GetString(11),
                    reader.GetInt64(12),
                    reader.GetInt32(13),
                    reader.GetInt32(14),
                    reader.GetInt32(15),
                    reader.GetString(16)));
            }
        }

        return rows.Values
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => item.ToDomain())
            .ToArray();
    }

    private static SqliteCommand CreateCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string commandText)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        command.CommandTimeout = SqliteSchema.BusyTimeoutMilliseconds / 1_000;
        return command;
    }

    private static PlanTaskData ReadTask(SqliteDataReader reader, int offset) => new(
        reader.GetString(offset),
        reader.GetString(offset + 1),
        reader.GetString(offset + 2),
        reader.GetString(offset + 3),
        reader.GetString(offset + 4),
        reader.GetString(offset + 5),
        reader.GetString(offset + 6),
        reader.GetString(offset + 7),
        reader.GetString(offset + 8),
        reader.GetString(offset + 9),
        reader.GetString(offset + 10),
        reader.GetString(offset + 11),
        reader.GetInt32(offset + 12),
        reader.GetInt32(offset + 13),
        reader.GetInt32(offset + 14),
        ParseDate(reader.GetString(offset + 15)),
        ParseDate(reader.GetString(offset + 16)),
        reader.GetInt64(offset + 17));

    private static TaskAttemptData ReadAttempt(SqliteDataReader reader, int offset) => new(
        reader.GetString(offset),
        reader.GetString(offset + 1),
        reader.GetString(offset + 2),
        reader.GetString(offset + 3),
        reader.GetString(offset + 4),
        reader.GetInt32(offset + 5),
        reader.GetString(offset + 6),
        reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
        reader.IsDBNull(offset + 8) ? null : ParseDate(reader.GetString(offset + 8)),
        reader.IsDBNull(offset + 9) ? null : reader.GetString(offset + 9),
        reader.IsDBNull(offset + 10) ? null : reader.GetString(offset + 10),
        reader.IsDBNull(offset + 11) ? null : reader.GetString(offset + 11),
        reader.IsDBNull(offset + 12) ? null : reader.GetString(offset + 12),
        reader.IsDBNull(offset + 13) ? null : reader.GetString(offset + 13),
        ParseDate(reader.GetString(offset + 14)),
        reader.IsDBNull(offset + 15) ? null : ParseDate(reader.GetString(offset + 15)),
        ParseDate(reader.GetString(offset + 16)),
        ParseDate(reader.GetString(offset + 17)),
        reader.GetInt64(offset + 18),
        reader.IsDBNull(offset + 19) ? null : reader.GetString(offset + 19),
        reader.IsDBNull(offset + 20) ? null : reader.GetString(offset + 20),
        reader.IsDBNull(offset + 21) ? null : reader.GetString(offset + 21),
        reader.IsDBNull(offset + 22) ? null : reader.GetString(offset + 22),
        reader.IsDBNull(offset + 23) ? null : reader.GetString(offset + 23),
        reader.IsDBNull(offset + 24) ? null : reader.GetString(offset + 24));

    private static void AddAttemptParameters(SqliteCommand command, TaskAttemptData attempt)
    {
        Add(command, "@id", attempt.Id);
        Add(command, "@work_item_id", attempt.WorkItemId);
        Add(command, "@task_id", attempt.TaskId);
        Add(command, "@run_id", attempt.RunId);
        Add(command, "@project_id", attempt.ProjectId);
        Add(command, "@attempt_number", attempt.AttemptNumber);
        Add(command, "@lease_owner", attempt.LeaseOwner);
        Add(command, "@lease_expires_at", attempt.LeaseExpiresAt is null ? null : FormatDate(attempt.LeaseExpiresAt.Value));
        Add(command, "@started_at", FormatDate(attempt.StartedAt));
        Add(command, "@created_at", FormatDate(attempt.CreatedAt));
        Add(command, "@updated_at", FormatDate(attempt.UpdatedAt));
        Add(command, "@version", attempt.Version);
    }

    private static async Task EnsureExecutingRunVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        const string sql = "select count(*) from app_runs where id = @run_id and state = 'executing' and version = @version";
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@run_id", runId);
        Add(command, "@version", expectedVersion);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
        {
            throw new RunTransitionConflictException("The Run changed before the Task transition committed.");
        }
    }

    private static async Task UpdateTaskStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PlanTaskData task,
        long expectedVersion,
        string expectedState,
        CancellationToken cancellationToken)
    {
        const string sql = """
            update app_tasks
            set state = @state, updated_at = @updated_at, version = @new_version
            where id = @id and run_id = @run_id and state = @expected_state and version = @expected_version
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@state", task.State);
        Add(command, "@updated_at", FormatDate(task.UpdatedAt));
        Add(command, "@new_version", task.Version);
        Add(command, "@id", task.Id);
        Add(command, "@run_id", task.RunId);
        Add(command, "@expected_state", expectedState);
        Add(command, "@expected_version", expectedVersion);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new TaskAttemptConflictException("A Task changed before its state transition committed.");
        }
    }

    private static async Task InsertMatchingEventsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runId,
        IReadOnlyList<RunEventRecord> events,
        IReadOnlyList<OutboxMessage> outboxMessages,
        CancellationToken cancellationToken)
    {
        if (events.Count != outboxMessages.Count)
        {
            throw new ArgumentException("Task Events and Outbox messages must have the same count.");
        }
        var nextSequence = await GetNextRunEventSequenceAsync(connection, transaction, runId, cancellationToken);
        for (var index = 0; index < events.Count; index++)
        {
            var runEvent = events[index] with { Sequence = nextSequence + index };
            var outbox = outboxMessages[index];
            if (runEvent.EventType != outbox.EventType || runEvent.PayloadJson != outbox.PayloadJson)
            {
                throw new ArgumentException("Task Event and Outbox payloads must match.");
            }
            await InsertRunEventAsync(connection, transaction, runEvent, cancellationToken);
            await InsertOutboxMessageAsync(connection, transaction, outbox, cancellationToken);
        }
    }

    private static ChatFolder ReadChatFolder(SqliteDataReader reader) =>
        ChatFolder.Restore(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            ParseDate(reader.GetString(5)),
            ParseDate(reader.GetString(6)), reader.IsDBNull(7) ? null : reader.GetString(7));

    private static async Task EnsureChatFolderNameAvailableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string? parentFolderId,
        string name,
        string? excludedFolderId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select count(*)
            from app_chat_folders
            where project_id = @project_id
              and parent_folder_id is @parent and lower(name) = lower(@name)
              and (@excluded_id is null or id <> @excluded_id)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@project_id", projectId);
        Add(command, "@name", name);
        Add(command, "@parent", parentFolderId);
        Add(command, "@excluded_id", excludedFolderId);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
        {
            throw new ResourceConflictException("CHAT_FOLDER_NAME_CONFLICT", "同じ場所に同名のフォルダーがあります。");
        }
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static string FormatReason(BranchReason reason) => reason.ToString().ToLowerInvariant();

    private static BranchReason ParseReason(string reason) => Enum.Parse<BranchReason>(reason, true);

    private static string FormatRole(MessageRole role) => role switch
    {
        MessageRole.User => "user",
        MessageRole.Assistant => "assistant",
        _ => "system_summary",
    };

    private static MessageRole ParseRole(string role) => role switch
    {
        "user" => MessageRole.User,
        "assistant" => MessageRole.Assistant,
        _ => MessageRole.SystemSummary,
    };

    private static string FormatRunState(RunState state) => state switch
    {
        RunState.SimpleExecution => "simple_execution",
        RunState.AwaitingApproval => "awaiting_approval",
        _ => state.ToString().ToLowerInvariant(),
    };

    private static RunState ParseRunState(string state) => state switch
    {
        "simple_execution" => RunState.SimpleExecution,
        "awaiting_approval" => RunState.AwaitingApproval,
        _ => Enum.Parse<RunState>(state, true),
    };

    private static string FormatRoute(RouteKind route) => route.ToString().ToLowerInvariant();

    private static RouteKind ParseRoute(string route) => route switch
    {
        "simple" => RouteKind.Simple,
        "standard" => RouteKind.Standard,
        "complex" => RouteKind.Complex,
        _ => throw new InvalidOperationException("The stored Route is invalid."),
    };

    private static Exception Map(SqliteException exception) => exception.SqliteErrorCode switch
    {
        19 when exception.Message.Contains("folder parent cycle", StringComparison.Ordinal) =>
            new ResourceConflictException("CHAT_FOLDER_CYCLE", "フォルダーを自身やその子孫の中に移動できません。"),
        19 when exception.Message.Contains("folder parent missing", StringComparison.Ordinal)
            || exception.Message.Contains("chat folder project mismatch", StringComparison.Ordinal) =>
            new ResourceNotFoundException("CHAT_FOLDER_NOT_FOUND", "保存先のフォルダーが見つかりません。"),
        5 or 6 => new SqlitePersistenceException(
            "SQLITE_BUSY_OR_LOCKED",
            "The local database is busy or locked. Retry after the current write completes.",
            true,
            exception),
        13 => new SqlitePersistenceException(
            "SQLITE_FULL",
            "The local database could not be written because storage is full.",
            false,
            exception),
        10 => new SqlitePersistenceException(
            "SQLITE_IO_ERROR",
            "The local database encountered an I/O error.",
            false,
            exception),
        11 or 26 => new SqlitePersistenceException(
            "SQLITE_CORRUPT",
            "The local database failed an integrity check and must remain read-only until recovery.",
            false,
            exception),
        _ => exception,
    };

    private sealed class MessageRow(
        string id,
        string chatId,
        string branchId,
        string? parentMessageId,
        string? replacesMessageId,
        MessageRole role,
        string content,
        string classification,
        DateTimeOffset createdAt)
    {
        public string Id { get; } = id;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public List<ImageAttachmentReference> Attachments { get; } = [];
        public MessageGeneration? Generation { get; init; }

        public ChatMessage ToDomain() => new(
            Id,
            chatId,
            branchId,
            parentMessageId,
            replacesMessageId,
            role,
            content,
            classification,
            CreatedAt,
            Attachments) { Generation = Generation };
    }
}
