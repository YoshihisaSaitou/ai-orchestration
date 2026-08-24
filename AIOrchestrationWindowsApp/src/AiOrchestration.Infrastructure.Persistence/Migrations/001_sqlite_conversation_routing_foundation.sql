create table if not exists app_schema_migrations (
    migration_id text primary key,
    applied_at text not null
) strict;

create table if not exists app_projects (
    id text primary key check (length(id) between 5 and 40),
    name text not null check (length(trim(name)) between 1 and 200),
    status text not null default 'active' check (status in ('active', 'archived')),
    created_at text not null,
    updated_at text not null,
    version integer not null default 0 check (version >= 0)
) strict;

create table if not exists app_chats (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    title text not null check (length(trim(title)) between 1 and 300),
    status text not null default 'active' check (status in ('active', 'archived')),
    active_branch_id text not null,
    current_system_prompt_version_id text null,
    created_at text not null,
    updated_at text not null,
    version integer not null check (version >= 0),
    foreign key (active_branch_id) references app_chat_branches(id) deferrable initially deferred,
    foreign key (current_system_prompt_version_id) references app_chat_system_prompt_versions(id) deferrable initially deferred
) strict;

create index if not exists ix_app_chats_project_created
    on app_chats(project_id, created_at desc);

create table if not exists app_chat_branches (
    id text primary key check (length(id) between 5 and 40),
    chat_id text not null references app_chats(id) on delete restrict,
    parent_branch_id text null references app_chat_branches(id) on delete restrict,
    branch_point_message_id text null,
    reason text not null check (reason in ('initial', 'fork', 'edit', 'regenerate')),
    created_at text not null,
    foreign key (branch_point_message_id) references app_messages(id) deferrable initially deferred
) strict;

create table if not exists app_chat_system_prompt_versions (
    id text primary key check (length(id) between 5 and 40),
    chat_id text not null references app_chats(id) on delete restrict,
    version_number integer not null check (version_number > 0),
    content_artifact_id text not null,
    content_hash text not null,
    created_at text not null,
    unique(chat_id, version_number)
) strict;

create table if not exists app_messages (
    id text primary key check (length(id) between 5 and 40),
    chat_id text not null references app_chats(id) on delete restrict,
    branch_id text not null references app_chat_branches(id) on delete restrict,
    parent_message_id text null references app_messages(id) on delete restrict,
    replaces_message_id text null references app_messages(id) on delete restrict,
    role text not null check (role in ('user', 'assistant', 'system_summary')),
    public_content text not null check (length(public_content) > 0),
    classification text not null check (classification in ('public', 'internal', 'confidential', 'restricted')),
    created_at text not null
) strict;

create index if not exists ix_app_messages_chat_branch_created
    on app_messages(chat_id, branch_id, created_at, id);

create table if not exists app_message_attachments (
    id text primary key check (length(id) between 5 and 40),
    message_id text not null references app_messages(id) on delete restrict,
    artifact_id text not null,
    media_type text not null check (media_type in ('image/jpeg', 'image/png', 'image/webp')),
    size_bytes integer not null check (size_bytes > 0),
    width integer not null check (width > 0),
    height integer not null check (height > 0),
    frame_count integer not null check (frame_count = 1),
    content_hash text not null,
    validation_status text not null default 'valid' check (validation_status = 'valid'),
    created_at text not null
) strict;

create table if not exists routing_feature_schemas (
    id text primary key,
    schema_key text not null,
    version text not null,
    json_schema text not null check (json_valid(json_schema)),
    content_hash text not null,
    status text not null check (status in ('draft', 'approved', 'active', 'retired')),
    created_at text not null,
    unique(schema_key, version)
) strict;

create table if not exists routing_policy_versions (
    id text primary key,
    policy_key text not null,
    version text not null,
    policy_type text not null check (policy_type in ('deterministic', 'learned')),
    feature_schema_id text not null references routing_feature_schemas(id) on delete restrict,
    config text not null check (json_valid(config)),
    content_hash text not null,
    status text not null check (status in ('draft', 'approved', 'active', 'shadow', 'retired')),
    created_at text not null,
    unique(policy_key, version)
) strict;

create table if not exists routing_decisions (
    id text primary key,
    run_id text not null,
    policy_version_id text not null references routing_policy_versions(id) on delete restrict,
    feature_schema_id text not null references routing_feature_schemas(id) on delete restrict,
    feature_snapshot text not null check (json_valid(feature_snapshot)),
    selected_candidate_id text null,
    decision_reasons text not null check (json_valid(decision_reasons)),
    decision_kind text not null check (decision_kind in ('active', 'shadow', 'replay')),
    created_at text not null,
    foreign key (selected_candidate_id) references routing_candidates(id) deferrable initially deferred
) strict;

create table if not exists routing_candidates (
    id text primary key,
    decision_id text not null references routing_decisions(id) on delete restrict,
    candidate_key text not null,
    route text not null check (route in ('simple', 'standard', 'complex')),
    hard_filter_status text not null,
    hard_filter_reasons text not null check (json_valid(hard_filter_reasons)),
    score text not null check (json_valid(score)),
    rank integer null,
    created_at text not null,
    unique(decision_id, candidate_key)
) strict;

create table if not exists routing_outcomes (
    id text primary key,
    decision_id text not null unique references routing_decisions(id) on delete restrict,
    run_id text not null,
    status text not null,
    quality_metrics text not null check (json_valid(quality_metrics)),
    latency_metrics text not null check (json_valid(latency_metrics)),
    resource_metrics text not null check (json_valid(resource_metrics)),
    retry_count integer not null check (retry_count >= 0),
    fallback_count integer not null check (fallback_count >= 0),
    safety_gate_result text not null,
    completed_at text not null
) strict;

insert into app_schema_migrations(migration_id, applied_at)
values ('001_sqlite_conversation_routing_foundation', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 1;
