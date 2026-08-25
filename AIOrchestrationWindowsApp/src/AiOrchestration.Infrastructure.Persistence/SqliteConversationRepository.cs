using System.Globalization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Domain.Conversations;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Projects;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed class SqliteConversationRepository(string connectionString) : IConversationRepository, IIdempotencyStore, IRunRepository, IDisposable
{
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

    public Task AddChatFolderAsync(ChatFolder folder, CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await EnsureChatFolderNameAvailableAsync(connection, transaction, folder.ProjectId, folder.Name, null, cancellationToken);
            const string sql = """
                insert into app_chat_folders(id, project_id, name, sort_order, created_at, updated_at, version)
                values (@id, @project_id, @name, @sort_order, @created_at, @updated_at, @version)
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@id", folder.Id);
            Add(command, "@project_id", folder.ProjectId);
            Add(command, "@name", folder.Name);
            Add(command, "@sort_order", folder.SortOrder);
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
                select id, project_id, name, sort_order, version, created_at, updated_at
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
                select id, project_id, name, sort_order, version, created_at, updated_at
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
            await EnsureChatFolderNameAvailableAsync(connection, transaction, folder.ProjectId, folder.Name, folder.Id, cancellationToken);
            const string sql = """
                update app_chat_folders
                set name = @name, sort_order = @sort_order, updated_at = @updated_at, version = @version
                where id = @id and project_id = @project_id and version = @expected_version
                """;
            await using var command = CreateCommand(connection, transaction, sql);
            Add(command, "@name", folder.Name);
            Add(command, "@sort_order", folder.SortOrder);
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
                select count(*) from app_chats
                where project_id = @project_id and chat_folder_id = @folder_id
                """;
            await using (var countCommand = CreateCommand(connection, transaction, countSql))
            {
                Add(countCommand, "@project_id", folder.ProjectId);
                Add(countCommand, "@folder_id", folder.Id);
                if (Convert.ToInt64(await countCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    throw new ResourceConflictException("CHAT_FOLDER_NOT_EMPTY", "Only an empty Chat Folder can be deleted.");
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
            var messages = await LoadMessagesAsync(connection, chatId, cancellationToken);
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
                       r.completion_reason, r.revision_count, r.max_revisions,
                       r.deadline_at, r.started_at, r.completed_at,
                       r.created_at, r.updated_at, r.version
                from app_runs r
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
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11),
                reader.GetInt32(12),
                reader.IsDBNull(13) ? null : ParseDate(reader.GetString(13)),
                reader.IsDBNull(14) ? null : ParseDate(reader.GetString(14)),
                reader.IsDBNull(15) ? null : ParseDate(reader.GetString(15)),
                ParseDate(reader.GetString(16)),
                ParseDate(reader.GetString(17)),
                reader.GetInt64(18));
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

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await SqliteSchema.ConfigureConnectionAsync(connection, cancellationToken);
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
            set active_branch_id = @active_branch_id,
                current_system_prompt_version_id = @prompt_id,
                chat_folder_id = @chat_folder_id,
                updated_at = @updated_at,
                version = @new_version
            where id = @chat_id and project_id = @project_id and version = @expected_version
            """;
        await using var command = CreateCommand(connection, transaction, updateSql);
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
        const string sql = """
            insert into app_runs(
                id, project_id, chat_id, chat_branch_id, request_message_id,
                system_prompt_version_id, reasoning_mode, state, route, completion_reason,
                config_snapshot_id, routing_decision_id, revision_count, max_revisions,
                deadline_at, started_at, completed_at, created_at, updated_at, version)
            values (
                @id, @project_id, @chat_id, @branch_id, @message_id,
                @prompt_id, @reasoning_mode, @state, null, @completion_reason,
                @config_id, null, @revision_count, @max_revisions,
                @deadline_at, @started_at, @completed_at, @created_at, @updated_at, @version)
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

    private static async Task InsertOutboxMessageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        OutboxMessage outbox,
        CancellationToken cancellationToken)
    {
        const string sql = """
            insert into ops_outbox_messages(
                id, aggregate_type, aggregate_id, event_type, event_version, payload,
                created_at, available_at, processed_at, attempt_count, last_error)
            values (
                @id, @aggregate_type, @aggregate_id, @event_type, @event_version, @payload,
                @created_at, @available_at, null, 0, null)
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
                await command.ExecuteNonQueryAsync(cancellationToken);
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
        string chatId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select m.id, m.chat_id, m.branch_id, m.parent_message_id, m.replaces_message_id,
                   m.role, m.public_content, m.classification, m.created_at,
                   a.id, a.artifact_id, a.media_type, a.size_bytes, a.width, a.height,
                   a.frame_count, a.content_hash
            from app_messages m
            left join app_message_attachments a on a.message_id = m.id and a.validation_status = 'valid'
            where m.chat_id = @chat_id
            order by m.created_at, m.id, a.id
            """;
        await using var command = CreateCommand(connection, null, sql);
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
                    ParseDate(reader.GetString(8)));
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

    private static ChatFolder ReadChatFolder(SqliteDataReader reader) =>
        ChatFolder.Restore(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            ParseDate(reader.GetString(5)),
            ParseDate(reader.GetString(6)));

    private static async Task EnsureChatFolderNameAvailableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string name,
        string? excludedFolderId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select count(*)
            from app_chat_folders
            where project_id = @project_id
              and lower(name) = lower(@name)
              and (@excluded_id is null or id <> @excluded_id)
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        Add(command, "@project_id", projectId);
        Add(command, "@name", name);
        Add(command, "@excluded_id", excludedFolderId);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
        {
            throw new ResourceConflictException("CHAT_FOLDER_NAME_CONFLICT", "A Chat Folder with the same name already exists in this Project.");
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

    private static Exception Map(SqliteException exception) => exception.SqliteErrorCode switch
    {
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
            Attachments);
    }
}
