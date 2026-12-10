create table app_judge_results (
    run_id text primary key references app_runs(id),
    work_item_id text not null unique references ops_work_items(id),
    result_json text not null check (json_valid(result_json)),
    state text not null check (state in ('completed','failed')),
    message_id text unique references app_messages(id),
    created_at text not null,
    check ((state = 'completed') = (message_id is not null))
) strict;
insert into app_schema_migrations(migration_id, applied_at) values ('013_judge_publication', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));
pragma user_version = 13;
