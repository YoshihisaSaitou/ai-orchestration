alter table app_run_model_usage rename to previous_model_usage;

create table app_run_model_usage (
    run_id text not null references app_runs(id) on delete cascade,
    role text not null check (role in ('planner','worker','critic','judge') or
        (length(role) = 38 and substr(role, 1, 6) = 'agent_' and substr(role, 7) not glob '*[^0-9a-f]*')),
    file_name text not null check (length(file_name) between 1 and 255),
    repository text not null,
    revision text not null,
    check ((repository = '' and revision = '') or (length(repository) between 3 and 256 and length(revision) = 40)),
    primary key (run_id, role, file_name, repository, revision)
) strict, without rowid;

insert into app_run_model_usage (run_id, role, file_name, repository, revision)
select run_id, role, file_name, repository, revision from previous_model_usage;
drop table previous_model_usage;

insert into app_schema_migrations(migration_id, applied_at)
values ('020_user_agents', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version = 20;
