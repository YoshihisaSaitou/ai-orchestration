create table if not exists app_run_plans (
    id text primary key check (length(id) between 5 and 40),
    run_id text not null unique references app_runs(id) on delete restrict,
    schema_version text not null check (schema_version = 'task-plan-v1'),
    content_hash text not null check (length(content_hash) = 71 and content_hash like 'sha256:%'),
    task_count integer not null check (task_count between 1 and 12),
    created_at text not null,
    unique(run_id, content_hash)
) strict;

create table if not exists app_tasks (
    id text primary key check (length(id) between 5 and 40),
    plan_id text not null references app_run_plans(id) on delete restrict,
    run_id text not null references app_runs(id) on delete restrict,
    project_id text not null references app_projects(id) on delete restrict,
    task_key text not null check (length(task_key) between 1 and 100),
    type text not null check (length(type) between 1 and 40),
    title text not null check (length(title) between 1 and 300),
    objective text not null check (length(objective) between 1 and 4000),
    acceptance_criteria text not null check (json_valid(acceptance_criteria)),
    required_capabilities text not null check (json_valid(required_capabilities)),
    risk_level text not null check (risk_level in ('low', 'medium', 'high', 'critical')),
    state text not null check (state in ('pending', 'ready', 'running', 'succeeded', 'failed', 'cancelled')),
    plan_position integer not null check (plan_position between 1 and 12),
    attempt_count integer not null default 0 check (attempt_count >= 0),
    max_attempts integer not null check (max_attempts between 1 and 2),
    created_at text not null,
    updated_at text not null,
    version integer not null default 0 check (version >= 0),
    unique(run_id, task_key),
    unique(plan_id, plan_position)
) strict;

create index if not exists ix_app_tasks_run_state
    on app_tasks(run_id, state, task_key);

create table if not exists app_task_dependencies (
    plan_id text not null references app_run_plans(id) on delete restrict,
    task_id text not null references app_tasks(id) on delete restrict,
    depends_on_task_id text not null references app_tasks(id) on delete restrict,
    primary key(task_id, depends_on_task_id),
    check (task_id <> depends_on_task_id)
) strict;

create trigger if not exists trg_app_tasks_plan_scope_insert
before insert on app_tasks
when not exists (
    select 1
    from app_run_plans p
    join app_runs r on r.id = p.run_id
    where p.id = new.plan_id
      and p.run_id = new.run_id
      and r.project_id = new.project_id
)
begin
    select raise(abort, 'task plan/run/project scope does not match');
end;

create trigger if not exists trg_app_task_dependencies_plan_scope_insert
before insert on app_task_dependencies
when not exists (
    select 1
    from app_tasks t
    join app_tasks d on d.id = new.depends_on_task_id
    where t.id = new.task_id
      and t.plan_id = new.plan_id
      and d.plan_id = new.plan_id
      and t.run_id = d.run_id
)
begin
    select raise(abort, 'task dependency crosses plan or run scope');
end;

insert into app_schema_migrations(migration_id, applied_at)
values ('007_task_plan_commit', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 7;
