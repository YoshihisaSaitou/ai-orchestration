create table if not exists app_config_snapshots (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    schema_version integer not null check (schema_version > 0),
    config_json text not null check (json_valid(config_json)),
    config_hash text not null,
    application_build text not null,
    created_at text not null
) strict;

create table if not exists app_runs (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    chat_id text not null references app_chats(id) on delete restrict,
    chat_branch_id text not null references app_chat_branches(id) on delete restrict,
    request_message_id text not null references app_messages(id) on delete restrict,
    system_prompt_version_id text null references app_chat_system_prompt_versions(id) on delete restrict,
    reasoning_mode text not null check (reasoning_mode in ('model_default', 'enabled', 'disabled')),
    state text not null check (state in (
        'accepted', 'routing', 'simple_execution', 'planning', 'executing',
        'criticizing', 'revising', 'verifying', 'judging', 'awaiting_approval',
        'paused', 'completed', 'failed', 'cancelled')),
    route text null check (route is null or route in ('simple', 'standard', 'complex')),
    completion_reason text null,
    config_snapshot_id text not null references app_config_snapshots(id) on delete restrict,
    routing_decision_id text null,
    revision_count integer not null default 0 check (revision_count >= 0),
    max_revisions integer not null check (max_revisions >= 0),
    deadline_at text null,
    started_at text null,
    completed_at text null,
    created_at text not null,
    updated_at text not null,
    version integer not null default 0 check (version >= 0)
) strict;

create index if not exists ix_app_runs_project_created
    on app_runs(project_id, created_at desc);

create index if not exists ix_app_runs_chat_created
    on app_runs(chat_id, created_at desc);

create index if not exists ix_app_runs_state_updated
    on app_runs(state, updated_at);

create index if not exists ix_app_runs_nonterminal
    on app_runs(updated_at, id)
    where state not in ('completed', 'failed', 'cancelled');

create table if not exists app_run_events (
    id text primary key check (length(id) between 5 and 40),
    run_id text not null references app_runs(id) on delete restrict,
    sequence integer not null check (sequence > 0),
    event_type text not null check (length(event_type) between 1 and 100),
    event_version integer not null check (event_version > 0),
    payload text not null check (json_valid(payload)),
    classification text not null check (classification in ('public', 'internal', 'confidential', 'restricted')),
    created_at text not null,
    unique(run_id, sequence)
) strict;

create table if not exists ops_outbox_messages (
    id text primary key check (length(id) between 5 and 40),
    aggregate_type text not null,
    aggregate_id text not null,
    event_type text not null,
    event_version integer not null check (event_version > 0),
    payload text not null check (json_valid(payload)),
    created_at text not null,
    available_at text not null,
    processed_at text null,
    attempt_count integer not null default 0 check (attempt_count >= 0),
    last_error text null
) strict;

create index if not exists ix_ops_outbox_messages_pending
    on ops_outbox_messages(available_at, id)
    where processed_at is null;

create table if not exists ops_work_items (
    id text primary key check (length(id) between 5 and 40),
    work_type text not null,
    run_id text not null references app_runs(id) on delete restrict,
    task_id text null,
    priority integer not null default 0,
    state text not null check (state in ('queued', 'running', 'paused', 'completed', 'failed', 'cancelled')),
    payload text not null check (json_valid(payload)),
    available_at text not null,
    lease_owner text null,
    lease_expires_at text null,
    attempt_count integer not null default 0 check (attempt_count >= 0),
    max_attempts integer not null check (max_attempts > 0),
    created_at text not null,
    updated_at text not null
) strict;

create index if not exists ix_ops_work_items_acquisition
    on ops_work_items(priority desc, available_at, id)
    where state = 'queued';

insert into app_schema_migrations(migration_id, applied_at)
values ('003_run_queue_outbox', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 3;
