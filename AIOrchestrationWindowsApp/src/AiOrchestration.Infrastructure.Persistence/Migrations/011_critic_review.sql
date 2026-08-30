create table app_critic_reviews (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    run_id text not null references app_runs(id) on delete restrict,
    work_item_id text not null unique references ops_work_items(id) on delete restrict,
    answer_candidate_id text not null references app_answer_candidates(id) on delete restrict,
    committed_by_worker_id text not null check (length(committed_by_worker_id) between 1 and 100),
    result_schema_version text not null check (result_schema_version = 'critic-result-v1'),
    decision text not null check (decision in ('accepted', 'revision_required', 'rejected')),
    findings_json text not null check (json_valid(findings_json) and json_type(findings_json) = 'array'),
    review_hash text not null check (length(review_hash) = 71 and review_hash like 'sha256:%'),
    response_json text not null check (json_valid(response_json)),
    next_work_item_id text null references ops_work_items(id) on delete restrict,
    created_at text not null
) strict;

create trigger trg_app_critic_reviews_scope_insert
before insert on app_critic_reviews
when not exists (
    select 1
    from app_runs r
    join app_answer_candidates c on c.id = new.answer_candidate_id
    join ops_work_items w on w.id = new.work_item_id
    where r.id = new.run_id
      and r.project_id = new.project_id
      and c.run_id = r.id
      and c.project_id = r.project_id
      and w.run_id = r.id
      and w.work_type = 'run.review.v1'
)
begin
    select raise(abort, 'critic review scope does not match');
end;

insert into app_schema_migrations(migration_id, applied_at)
values ('011_critic_review', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 11;
