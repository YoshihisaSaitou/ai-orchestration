using AiOrchestration.Application.Common;
using AiOrchestration.Domain.Conversations;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Projects;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class SqliteConversationRepositoryTests
{
    internal const string RemoveGenerationSourcesMigration = """
        drop table model_training_jobs;
        delete from app_schema_migrations where migration_id = '024_model_training';
        drop table rag_pending_vectors;
        delete from app_schema_migrations where migration_id = '023_rag_pending_vectors';
        drop table app_message_generation_sources;
        delete from app_schema_migrations where migration_id = '022_message_generation_sources';
        pragma user_version = 21;

        """;
    internal const string RemoveRagMigration = RemoveGenerationSourcesMigration + """
        drop table rag_citations;
        drop table rag_fts;
        drop table rag_embeddings;
        drop table rag_chunks;
        drop table rag_documents;
        drop table rag_embedding_profiles;
        drop table rag_sources;
        delete from app_schema_migrations where migration_id = '021_local_rag';

        """;
    private const string RemoveWorkspaceMigration = RemoveRagMigration + """
        drop table app_run_model_usage;
        delete from app_schema_migrations where migration_id in ('017_run_model_usage', '018_optional_agents', '019_chat_role_settings', '020_user_agents');
        drop table app_role_model_settings;
        delete from app_schema_migrations where migration_id = '016_role_models';
        create temp table internal_owner as select project_id from app_standalone_scope;
        drop table app_standalone_scope;
        delete from app_projects where id in (select project_id from internal_owner);
        delete from app_schema_migrations where migration_id = '015_chat_workspace';
        """;

    private static readonly DateTimeOffset Now = new(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FreshDatabaseInitializesAndConversationSurvivesRepositoryRecreation()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        var secondHealth = await SqliteSchema.InitializeAsync(database.ConnectionString);

        Assert.Equal("wal", secondHealth.JournalMode, ignoreCase: true);
        Assert.True(secondHealth.ForeignKeysEnabled);
        Assert.Equal(2, secondHealth.SynchronousMode);
        Assert.Equal(24, secondHealth.UserVersion);
        Assert.Equal("ok", secondHealth.IntegrityResult, ignoreCase: true);

        using (var writer = new SqliteConversationRepository(database.ConnectionString))
        {
            await writer.AddProjectAsync(Project.Create("prj_sqlite", "SQLite Project", Now), default);
            var chat = CreateChat();
            await writer.AddChatAsync(chat, default);

            var expectedVersion = chat.Version;
            chat.AddSystemPrompt("spv_sqlite", "art_prompt", "sha256:prompt", Now.AddMinutes(1));
            chat.AddMessage(
                "msg_sqlite",
                MessageRole.User,
                "persist me",
                "internal",
                [new ImageAttachmentReference(
                    "att_sqlite",
                    "art_image",
                    "image/png",
                    128,
                    16,
                    8,
                    1,
                    "sha256:image")],
                Now.AddMinutes(2));
            await writer.SaveChatAsync(chat, expectedVersion, default);
        }

        using var reader = new SqliteConversationRepository(database.ConnectionString);
        var restored = await reader.GetChatAsync("prj_sqlite", "cht_sqlite", default);

        Assert.NotNull(restored);
        Assert.Equal(2, restored.Version);
        Assert.Equal("spv_sqlite", restored.CurrentSystemPromptVersionId);
        var message = Assert.Single(restored.Messages);
        Assert.Equal("persist me", message.PublicContent);
        Assert.Equal("att_sqlite", Assert.Single(message.Attachments).Id);
    }

    [Fact]
    public async Task VersionSixteenAddsEmptyModelHistoryOnce()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repo = new SqliteConversationRepository(database.ConnectionString);
        var chat = CreateChat();
        await repo.AddProjectAsync(Project.Create(chat.ProjectId, "legacy", Now), default);
        await repo.AddChatAsync(chat, default);
        await using (var db = new SqliteConnection(database.ConnectionString))
        {
            await db.OpenAsync();
            await using var downgrade = db.CreateCommand();
            downgrade.CommandText = RemoveRagMigration + """
                drop table app_run_model_usage;
                delete from app_schema_migrations where migration_id in ('017_run_model_usage', '018_optional_agents', '019_chat_role_settings', '020_user_agents');
                drop index ix_role_settings_scope_version;
                alter table app_role_model_settings drop column inherit_global;
                alter table app_role_model_settings drop column chat_id;
                pragma user_version = 16;
                """;
            await downgrade.ExecuteNonQueryAsync();
        }
        Assert.Equal(24, (await SqliteSchema.InitializeAsync(database.ConnectionString)).UserVersion);
        Assert.Equal("ok", (await SqliteSchema.InitializeAsync(database.ConnectionString)).IntegrityResult);
        Assert.Empty((await repo.ReadModelHistoryAsync(chat.Id, default))!);
    }

    [Fact]
    public async Task VersionFifteenAddsRoleModelsOnceAndKeepsExistingChats()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repo = new SqliteConversationRepository(database.ConnectionString);
        var chat = CreateChat();
        await repo.AddProjectAsync(Project.Create(chat.ProjectId, "legacy", Now), default);
        await repo.AddChatAsync(chat, default);
        await using (var db = new SqliteConnection(database.ConnectionString))
        {
            await db.OpenAsync();
            await using var downgrade = db.CreateCommand();
            downgrade.CommandText = RemoveRagMigration + """
                drop trigger trg_app_verification_batches_scope_insert;
                alter table app_runs drop column role_model_version;
                drop table app_run_model_usage;
                delete from app_schema_migrations where migration_id in ('017_run_model_usage', '018_optional_agents', '019_chat_role_settings', '020_user_agents');
                drop table app_role_model_settings;
                delete from app_schema_migrations where migration_id = '016_role_models';
                pragma user_version = 15;
                """;
            await downgrade.ExecuteNonQueryAsync();
        }
        var health = await SqliteSchema.InitializeAsync(database.ConnectionString);
        Assert.Equal(24, health.UserVersion);
        Assert.Equal("ok", health.IntegrityResult);
        var settings = await repo.ReadRoleModelsAsync(default);
        Assert.Equal(Contracts.Models.RoleModelsV1.Defaults, settings.Models);
        await repo.SaveRoleModelsAsync(settings.Version, settings.Models, default);
        await SqliteSchema.InitializeAsync(database.ConnectionString);
        Assert.Equal(1, (await repo.ReadRoleModelsAsync(default)).Version);
        Assert.NotNull(await repo.GetChatAsync(chat.ProjectId, chat.Id, default));
    }

    [Fact]
    public async Task VersionFourteenNeverReclassifiesNamedProjectsAndReusesTheStandaloneScope()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repo = new SqliteConversationRepository(database.ConnectionString);
        var chat = CreateChat();
        await repo.AddProjectAsync(Project.Create(chat.ProjectId, "通常チャット", Now), default);
        await repo.AddChatAsync(chat, default);
        await using (var connection = new SqliteConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var downgrade = connection.CreateCommand();
            downgrade.CommandText = $"""
                drop trigger trg_app_verification_batches_scope_insert;
                alter table app_runs drop column role_model_version;
                {RemoveWorkspaceMigration}
                pragma user_version = 14;
                """;
            await downgrade.ExecuteNonQueryAsync();
        }

        var health = await SqliteSchema.InitializeAsync(database.ConnectionString);
        Assert.Equal(24, health.UserVersion);
        Assert.Equal("ok", health.IntegrityResult);
        var workspace = await repo.ReadWorkspaceAsync(default);
        Assert.Equal(chat.ProjectId, Assert.Single(workspace.Projects).Id);
        Assert.NotEqual(chat.ProjectId, workspace.StandaloneId);
        Assert.Equal(chat.ProjectId, Assert.Single(await repo.ReadHistoryAsync(null, 50, default)).ProjectId);
        await SqliteSchema.InitializeAsync(database.ConnectionString);
        Assert.Equal(workspace.StandaloneId, (await repo.ReadWorkspaceAsync(default)).StandaloneId);
    }

    [Fact]
    public async Task VersionThirteenFoldersAndAssignmentsSurviveTreeMigration()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repo = new SqliteConversationRepository(database.ConnectionString);
        var chat = CreateChat();
        await repo.AddProjectAsync(Project.Create(chat.ProjectId, "案件", Now), default);
        await repo.AddChatFolderAsync(ChatFolder.Create("cfd_old", chat.ProjectId, "旧資料", 0, Now), default);
        chat.MoveToFolder("cfd_old");
        await repo.AddChatAsync(chat, default);
        await using (var db = new SqliteConnection(database.ConnectionString))
        {
            await db.OpenAsync();
            await using var legacy = db.CreateCommand();
            legacy.CommandText = $"""
                drop trigger trg_app_verification_batches_scope_insert;
                alter table app_runs drop column role_model_version;
                {RemoveWorkspaceMigration}
                drop view app_chat_folder_paths;
                drop trigger trg_folder_parent_insert;
                drop trigger trg_folder_parent_update;
                drop index ix_app_chat_folders_parent;
                drop index ux_app_chat_folders_sibling_name;
                alter table app_chat_folders drop column parent_folder_id;
                create unique index ux_app_chat_folders_project_name on app_chat_folders(project_id, lower(name));
                delete from app_schema_migrations where migration_id = '014_chat_folder_tree';
                pragma user_version = 13;
                """;
            await legacy.ExecuteNonQueryAsync();
        }
        var health = await SqliteSchema.InitializeAsync(database.ConnectionString);
        Assert.Equal(24, health.UserVersion);
        Assert.Null(Assert.Single(await repo.ListChatFoldersAsync(chat.ProjectId, default)).ParentFolderId);
        var row = Assert.Single(await repo.ReadHistoryAsync(null, 50, default));
        Assert.Equal(chat.Id, row.Id);
        Assert.Equal(chat.ChatFolderId, row.FolderId);
        Assert.Equal("旧資料", row.FolderPath);
    }

    [Fact]
    public async Task VersionOneDatabaseUpgradesIdempotentlyToCurrentVersion()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        await using (var connection = new SqliteConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var downgrade = connection.CreateCommand();
            downgrade.CommandText = $"""
                drop trigger trg_app_verifications_scope_insert;
                drop trigger trg_app_claims_scope_insert;
                drop trigger trg_app_verification_batches_scope_insert;
                drop table app_judge_results;
                drop table app_verifications;
                drop table app_claims;
                drop table app_verification_batches;
                drop trigger trg_app_critic_reviews_scope_insert;
                drop table app_critic_reviews;
                drop index ux_ops_work_items_one_run_review;
                drop table app_run_task_outcomes;
                drop trigger trg_app_answer_candidates_scope_insert;
                drop table app_answer_candidates;
                drop trigger trg_app_task_attempts_scope_insert;
                drop index ux_app_task_attempts_one_running_per_run;
                drop index ix_app_task_attempts_task_state;
                drop table app_task_attempts;
                drop trigger trg_app_tasks_plan_scope_insert;
                drop trigger trg_app_task_dependencies_plan_scope_insert;
                drop table app_task_dependencies;
                drop table app_tasks;
                drop table app_run_plans;
                drop trigger trg_routing_decisions_run_insert;
                drop trigger trg_routing_decisions_selected_candidate_update;
                drop trigger trg_app_runs_routing_decision_update;
                drop index ux_routing_decisions_active_run;
                drop index ux_routing_policy_deployments_live_slot;
                drop table routing_policy_deployments;
                delete from routing_policy_versions where id = 'rpv_deterministic_v1';
                delete from routing_feature_schemas where id = 'rfs_complexity_v1';
                drop table ops_work_items;
                drop table ops_outbox_messages;
                drop table app_run_events;
                drop table app_runs;
                drop table app_config_snapshots;
                drop table ops_idempotency_records;
                drop trigger trg_app_chats_folder_project_insert;
                drop trigger trg_app_chats_folder_project_update;
                drop index ix_app_chats_project_folder_created;
                {RemoveWorkspaceMigration}
                drop view app_chat_folder_paths;
                drop table app_chat_folders;
                alter table app_chats drop column chat_folder_id;
                delete from app_schema_migrations
                where migration_id in (
                    '002_local_api_idempotency', '003_run_queue_outbox',
                    '004_chat_folders', '005_outbox_dispatch',
                    '006_routing_decision_execution', '007_task_plan_commit',
                    '008_task_attempt_execution', '009_worker_generation_result',
                    '010_run_task_outcome', '011_critic_review',
                    '012_verifier_execution', '013_judge_publication', '014_chat_folder_tree');
                pragma user_version = 1;
                """;
            await downgrade.ExecuteNonQueryAsync();
        }

        var health = await SqliteSchema.InitializeAsync(database.ConnectionString);
        var repeatedHealth = await SqliteSchema.InitializeAsync(database.ConnectionString);

        Assert.Equal(24, health.UserVersion);
        Assert.Equal(24, repeatedHealth.UserVersion);
        await using var verification = new SqliteConnection(database.ConnectionString);
        await verification.OpenAsync();
        await using var command = verification.CreateCommand();
        command.CommandText = """
            select count(*)
            from sqlite_master
            where type = 'table'
              and name in (
                  'ops_idempotency_records', 'app_config_snapshots', 'app_runs',
                  'app_run_events', 'ops_outbox_messages', 'ops_work_items',
                  'routing_policy_deployments', 'app_run_plans', 'app_tasks',
                  'app_task_dependencies', 'app_task_attempts',
                  'app_answer_candidates', 'app_run_task_outcomes', 'app_critic_reviews',
                  'app_verification_batches', 'app_claims', 'app_verifications')
            """;
        Assert.Equal(17L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ChatFolderLifecycleIsProjectScopedPersistentAndDoesNotChangeChatIdentity()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using (var repository = await CreateSeededRepositoryAsync(database.ConnectionString))
        {
            var later = ChatFolder.Create("cfd_later", "prj_sqlite", "Later", 20, Now);
            var first = ChatFolder.Create("cfd_first", "prj_sqlite", "First", 10, Now);
            await repository.AddChatFolderAsync(later, default);
            await repository.AddChatFolderAsync(first, default);
            await Assert.ThrowsAsync<ResourceConflictException>(() => repository.AddChatFolderAsync(
                ChatFolder.Create("cfd_duplicate", "prj_sqlite", "first", 30, Now),
                default));

            var ordered = await repository.ListChatFoldersAsync("prj_sqlite", default);
            Assert.Equal(["cfd_first", "cfd_later"], ordered.Select(folder => folder.Id));
            Assert.Empty(await repository.ListChatFoldersAsync("prj_other", default));

            var chat = await RequireChatAsync(repository);
            var originalBranch = chat.ActiveBranchId;
            chat.MoveToFolder(first.Id);
            await repository.SaveChatAsync(chat, 0, default);
            await Assert.ThrowsAsync<ResourceConflictException>(() => repository.DeleteChatFolderAsync(first, 0, default));

            var moved = await RequireChatAsync(repository);
            Assert.Equal("cht_sqlite", moved.Id);
            Assert.Equal(originalBranch, moved.ActiveBranchId);
            Assert.Equal(first.Id, moved.ChatFolderId);
            moved.MoveToFolder(null);
            await repository.SaveChatAsync(moved, 1, default);
            await repository.DeleteChatFolderAsync(first, 0, default);
        }

        using var recreated = new SqliteConversationRepository(database.ConnectionString);
        var restoredFolders = await recreated.ListChatFoldersAsync("prj_sqlite", default);
        Assert.Equal("cfd_later", Assert.Single(restoredFolders).Id);
        Assert.Null((await RequireChatAsync(recreated)).ChatFolderId);
    }

    [Fact]
    public async Task RunStartConstraintFailureRollsBackChatRunEventOutboxAndWork()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repository = await CreateSeededRepositoryAsync(database.ConnectionString);
        var chat = await RequireChatAsync(repository);
        chat.AddMessage("msg_atomic", MessageRole.User, "atomic", "internal", [], Now.AddMinutes(1));
        var run = RunExecution.Create(
            "run_atomic",
            "prj_sqlite",
            "cht_sqlite",
            "cbr_sqlite",
            "msg_atomic",
            null,
            "model_default",
            "cfg_atomic",
            "balanced",
            2,
            Now.AddMinutes(1));
        var transaction = new RunStartTransaction(
            new ConfigSnapshot("cfg_atomic", "prj_sqlite", 1, "{}", "sha256:config", "test", Now),
            run,
            new RunEventRecord("evt_atomic", run.Id, 1, "run.accepted.v1", 1, "{}", "public", Now),
            new OutboxMessage("obx_atomic", "run", run.Id, "run.accepted.v1", 0, "{}", Now, Now),
            new WorkItem("wrk_atomic", "run.execute.v1", run.Id, 0, "queued", "{}", Now, 3, Now, Now));

        await Assert.ThrowsAsync<SqliteException>(() =>
            repository.SaveChatAndStartRunAsync(chat, 0, transaction, default));

        var restored = await RequireChatAsync(repository);
        Assert.Equal(0, restored.Version);
        Assert.Empty(restored.Messages);
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
                (select count(*) from app_config_snapshots) +
                (select count(*) from app_runs) +
                (select count(*) from app_run_events) +
                (select count(*) from ops_outbox_messages) +
                (select count(*) from ops_work_items)
            """;
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task StaleSaveRollsBackItsImmutableRows()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repository = await CreateSeededRepositoryAsync(database.ConnectionString);
        var first = await RequireChatAsync(repository);
        var stale = await RequireChatAsync(repository);

        first.AddMessage("msg_first", MessageRole.User, "winner", "internal", [], Now.AddMinutes(1));
        stale.AddMessage("msg_stale", MessageRole.User, "must roll back", "internal", [], Now.AddMinutes(2));

        await repository.SaveChatAsync(first, 0, default);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() =>
            repository.SaveChatAsync(stale, 0, default));

        var restored = await RequireChatAsync(repository);
        Assert.Equal("msg_first", Assert.Single(restored.Messages).Id);
        Assert.DoesNotContain(restored.Messages, item => item.Id == "msg_stale");
    }

    [Fact]
    public async Task CompetingWritesThroughOneRepositoryProduceOneCommitAndOneConflict()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repository = await CreateSeededRepositoryAsync(database.ConnectionString);
        var first = await RequireChatAsync(repository);
        var second = await RequireChatAsync(repository);
        first.AddMessage("msg_compete_a", MessageRole.User, "A", "internal", [], Now.AddMinutes(1));
        second.AddMessage("msg_compete_b", MessageRole.User, "B", "internal", [], Now.AddMinutes(1));

        var results = await Task.WhenAll(
            SaveOutcomeAsync(repository, first),
            SaveOutcomeAsync(repository, second));

        Assert.Equal(1, results.Count(item => item == "committed"));
        Assert.Equal(1, results.Count(item => item == "conflict"));
        var restored = await RequireChatAsync(repository);
        Assert.Single(restored.Messages);
    }

    [Fact]
    public async Task ProjectScopeIsRequiredWhenLoadingChat()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repository = await CreateSeededRepositoryAsync(database.ConnectionString);

        var result = await repository.GetChatAsync("prj_other", "cht_sqlite", default);

        Assert.Null(result);
    }

    [Fact]
    public async Task ExternalWriteLockProducesVisibleRetryableBusyFailure()
    {
        await using var database = await TempSqliteDatabase.CreateAsync();
        using var repository = new SqliteConversationRepository(database.ConnectionString);
        await using var blockingConnection = new SqliteConnection(database.ConnectionString);
        await blockingConnection.OpenAsync();
        await using var blockingTransaction = blockingConnection.BeginTransaction(deferred: false);

        var error = await Assert.ThrowsAsync<SqlitePersistenceException>(() =>
            repository.AddProjectAsync(Project.Create("prj_blocked", "Blocked", Now), default));

        Assert.Equal("SQLITE_BUSY_OR_LOCKED", error.Code);
        Assert.True(error.Retryable);
        await blockingTransaction.RollbackAsync();
        Assert.Null(await repository.GetProjectAsync("prj_blocked", default));
    }

    private static async Task<SqliteConversationRepository> CreateSeededRepositoryAsync(string connectionString)
    {
        var repository = new SqliteConversationRepository(connectionString);
        await repository.AddProjectAsync(Project.Create("prj_sqlite", "SQLite Project", Now), default);
        await repository.AddChatAsync(CreateChat(), default);
        return repository;
    }

    private static ChatConversation CreateChat() =>
        ChatConversation.Create("cht_sqlite", "prj_sqlite", "SQLite Chat", "cbr_sqlite", Now);

    private static async Task<ChatConversation> RequireChatAsync(SqliteConversationRepository repository) =>
        await repository.GetChatAsync("prj_sqlite", "cht_sqlite", default)
        ?? throw new InvalidOperationException("The seeded chat was not restored.");

    private static async Task<string> SaveOutcomeAsync(
        SqliteConversationRepository repository,
        ChatConversation chat)
    {
        try
        {
            await repository.SaveChatAsync(chat, 0, default);
            return "committed";
        }
        catch (ConcurrencyConflictException)
        {
            return "conflict";
        }
    }

    internal sealed class TempSqliteDatabase : IAsyncDisposable
    {
        private TempSqliteDatabase(string directory, string connectionString)
        {
            Directory = directory;
            ConnectionString = connectionString;
        }

        private string Directory { get; }

        public string ConnectionString { get; }

        public static async Task<TempSqliteDatabase> CreateAsync()
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "AiOrchestration.Integration.Tests",
                Guid.NewGuid().ToString("N"));
            var connectionString = SqliteSchema.CreateConnectionString(Path.Combine(directory, "test.db"));
            await SqliteSchema.InitializeAsync(connectionString);
            return new TempSqliteDatabase(directory, connectionString);
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
