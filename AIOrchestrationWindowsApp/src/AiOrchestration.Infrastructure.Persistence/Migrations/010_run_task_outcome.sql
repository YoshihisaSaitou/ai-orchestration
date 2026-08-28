create table app_answer_candidates (
    id text primary key check (length(id) between 5 and 40),
    run_id text not null unique references app_runs(id) on delete restrict,
    project_id text not null references app_projects(id) on delete restrict,
    source_task_id text not null references app_tasks(id) on delete restrict,
    source_attempt_id text not null unique references app_task_attempts(id) on delete restrict,
    public_output_hash text not null check (length(public_output_hash) = 71 and public_output_hash like 'sha256:%'),
    state text not null check (state = 'proposed'),
    created_at text not null
) strict;

create trigger trg_app_answer_candidates_scope_insert
before insert on app_answer_candidates
when not exists (
    select 1
    from app_tasks t
    join app_task_attempts a on a.id = new.source_attempt_id
    where t.id = new.source_task_id
      and t.run_id = new.run_id
      and t.project_id = new.project_id
      and a.task_id = t.id
      and a.run_id = t.run_id
      and a.project_id = t.project_id
      and a.state = 'succeeded'
      and a.completion_schema_version = 'task-generation-result-v1'
      and a.public_output is not null
      and a.public_output_hash = new.public_output_hash
)
begin
    select raise(abort, 'answer candidate source scope does not match');
end;

create table app_run_task_outcomes (
    id text primary key check (length(id) between 5 and 40),
    work_item_id text not null unique references ops_work_items(id) on delete restrict,
    run_id text not null unique references app_runs(id) on delete restrict,
    committed_by_worker_id text not null check (length(committed_by_worker_id) between 1 and 100),
    outcome_schema_version text not null check (outcome_schema_version = 'run-task-outcome-v1'),
    outcome_kind text not null check (outcome_kind in ('review_pending', 'failed')),
    outcome_hash text not null check (length(outcome_hash) = 71 and outcome_hash like 'sha256:%'),
    answer_candidate_id text null references app_answer_candidates(id) on delete restrict,
    response_json text not null check (json_valid(response_json)),
    created_at text not null,
    check ((outcome_kind = 'review_pending' and answer_candidate_id is not null)
        or (outcome_kind = 'failed' and answer_candidate_id is null))
) strict;

create unique index ux_ops_work_items_one_run_review
    on ops_work_items(run_id, work_type)
    where work_type = 'run.review.v1';

insert into app_schema_migrations(migration_id, applied_at)
values ('010_run_task_outcome', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 10;
