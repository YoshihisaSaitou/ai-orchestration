alter table app_task_attempts rename to app_task_attempts_v8;

create table app_task_attempts (
    id text primary key check (length(id) between 5 and 40),
    work_item_id text not null references ops_work_items(id) on delete restrict,
    task_id text not null references app_tasks(id) on delete restrict,
    run_id text not null references app_runs(id) on delete restrict,
    project_id text not null references app_projects(id) on delete restrict,
    attempt_number integer not null check (attempt_number between 1 and 2),
    state text not null check (state in ('running', 'succeeded', 'failed', 'cancelled')),
    lease_owner text null check (lease_owner is null or length(lease_owner) between 1 and 100),
    lease_expires_at text null,
    completion_schema_version text null check (completion_schema_version is null or completion_schema_version in ('task-result-v1', 'task-generation-result-v1')),
    completion_hash text null check (completion_hash is null or (length(completion_hash) = 71 and completion_hash like 'sha256:%')),
    completion_response text null check (completion_response is null or json_valid(completion_response)),
    result_code text null check (result_code is null or length(result_code) between 1 and 100),
    error_code text null check (error_code is null or length(error_code) between 1 and 100),
    runtime_model_id text null check (runtime_model_id is null or length(runtime_model_id) between 1 and 200),
    prompt_template_version text null check (prompt_template_version is null or length(prompt_template_version) between 1 and 100),
    public_output text null check (public_output is null or length(public_output) between 1 and 32768),
    public_output_hash text null check (public_output_hash is null or (length(public_output_hash) = 71 and public_output_hash like 'sha256:%')),
    usage_json text null check (usage_json is null or json_valid(usage_json)),
    finish_reason text null check (finish_reason is null or length(finish_reason) between 1 and 100),
    started_at text not null,
    finished_at text null,
    created_at text not null,
    updated_at text not null,
    version integer not null default 0 check (version >= 0),
    unique(task_id, attempt_number),
    check ((state = 'running'
            and lease_owner is not null
            and lease_expires_at is not null
            and completion_hash is null
            and completion_response is null
            and finished_at is null
            and runtime_model_id is null
            and prompt_template_version is null
            and public_output is null
            and public_output_hash is null
            and usage_json is null
            and finish_reason is null)
        or (state <> 'running'
            and lease_owner is null
            and lease_expires_at is null
            and completion_hash is not null
            and completion_response is not null
            and finished_at is not null)),
    check (completion_schema_version <> 'task-result-v1'
        or (runtime_model_id is null
            and prompt_template_version is null
            and public_output is null
            and public_output_hash is null
            and usage_json is null
            and finish_reason is null)),
    check (completion_schema_version <> 'task-generation-result-v1'
        or (runtime_model_id is not null and prompt_template_version = 'worker-task-text-v1')),
    check (completion_schema_version <> 'task-generation-result-v1'
        or state <> 'succeeded'
        or (result_code = 'MODEL_GENERATION_COMPLETED'
            and error_code is null
            and public_output is not null
            and public_output_hash is not null
            and finish_reason is not null)),
    check (completion_schema_version <> 'task-generation-result-v1'
        or state <> 'failed'
        or (result_code is null
            and error_code is not null
            and public_output is null
            and public_output_hash is null
            and usage_json is null
            and finish_reason is null))
) strict;

insert into app_task_attempts(
    id, work_item_id, task_id, run_id, project_id, attempt_number, state,
    lease_owner, lease_expires_at, completion_schema_version, completion_hash,
    completion_response, result_code, error_code, started_at, finished_at,
    created_at, updated_at, version)
select id, work_item_id, task_id, run_id, project_id, attempt_number, state,
       lease_owner, lease_expires_at, completion_schema_version, completion_hash,
       completion_response, result_code, error_code, started_at, finished_at,
       created_at, updated_at, version
from app_task_attempts_v8;

drop table app_task_attempts_v8;

create unique index ux_app_task_attempts_one_running_per_run
    on app_task_attempts(run_id)
    where state = 'running';

create index ix_app_task_attempts_task_state
    on app_task_attempts(task_id, state, attempt_number);

create trigger trg_app_task_attempts_scope_insert
before insert on app_task_attempts
when not exists (
    select 1
    from app_tasks t
    join ops_work_items w on w.id = new.work_item_id
    where t.id = new.task_id
      and t.run_id = new.run_id
      and t.project_id = new.project_id
      and w.run_id = new.run_id
)
begin
    select raise(abort, 'task attempt scope does not match');
end;

insert into app_schema_migrations(migration_id, applied_at)
values ('009_worker_generation_result', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 9;
