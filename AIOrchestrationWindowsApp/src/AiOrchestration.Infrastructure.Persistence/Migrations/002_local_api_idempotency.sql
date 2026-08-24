create table if not exists ops_idempotency_records (
    endpoint text not null check (length(endpoint) between 1 and 300),
    project_scope text not null check (length(project_scope) between 1 and 100),
    idempotency_key text not null check (length(idempotency_key) between 1 and 200),
    request_hash text not null check (length(request_hash) between 1 and 150),
    state text not null check (state in ('in_progress', 'completed')),
    response_status_code integer null,
    response_json text null,
    correlation_id text not null check (length(correlation_id) between 1 and 100),
    created_at text not null,
    updated_at text not null,
    expires_at text not null,
    primary key (endpoint, project_scope, idempotency_key),
    check (
        (state = 'in_progress' and response_status_code is null and response_json is null)
        or
        (state = 'completed' and response_status_code is not null and response_json is not null and json_valid(response_json))
    )
) strict;

create index if not exists ix_ops_idempotency_records_expiry
on ops_idempotency_records(expires_at);

insert into app_schema_migrations(migration_id, applied_at)
values ('002_local_api_idempotency', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 2;
