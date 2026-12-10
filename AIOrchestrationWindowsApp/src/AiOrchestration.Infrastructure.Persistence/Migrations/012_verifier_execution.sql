create table app_verification_batches (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    run_id text not null unique references app_runs(id) on delete restrict,
    work_item_id text not null unique references ops_work_items(id) on delete restrict,
    answer_candidate_id text not null references app_answer_candidates(id) on delete restrict,
    source_critic_review_id text not null references app_critic_reviews(id) on delete restrict,
    committed_by_worker_id text not null check (length(committed_by_worker_id) between 1 and 100),
    context_schema_version text not null check (context_schema_version = 'verification-context-v1'),
    result_schema_version text not null check (result_schema_version = 'verification-result-v1'),
    verifier_version text not null check (verifier_version = 'deterministic-verifier-v1'),
    verification_hash text not null check (length(verification_hash) = 71 and verification_hash like 'sha256:%'),
    response_json text not null check (json_valid(response_json)),
    next_work_item_id text not null references ops_work_items(id) on delete restrict,
    created_at text not null
) strict;

create table app_claims (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    run_id text not null references app_runs(id) on delete restrict,
    task_id text null references app_tasks(id) on delete restrict,
    answer_candidate_id text not null references app_answer_candidates(id) on delete restrict,
    verification_batch_id text not null references app_verification_batches(id) on delete restrict,
    claim_key text not null check (length(claim_key) between 1 and 100),
    text text not null check (length(text) between 1 and 32768 and length(trim(text)) > 0),
    claim_type text not null check (claim_type in ('arithmetic', 'json', 'text')),
    confidence real null check (confidence is null or (confidence >= 0 and confidence <= 1)),
    created_at text not null,
    unique (verification_batch_id, claim_key)
) strict;

create table app_verifications (
    id text primary key check (length(id) between 5 and 40),
    verification_batch_id text not null references app_verification_batches(id) on delete restrict,
    claim_id text not null unique references app_claims(id) on delete restrict,
    method text not null check (method in ('decimal-arithmetic-v1', 'json-syntax-v1', 'unsupported-v1')),
    status text not null check (status in ('verified', 'contradicted', 'unknown', 'error', 'not_run')),
    observed text null check (observed is null or length(observed) between 1 and 1000),
    artifact_id text null,
    verified_at text not null,
    verifier_version text not null check (verifier_version = 'deterministic-verifier-v1')
) strict;

create unique index ux_ops_work_items_one_run_verify
    on ops_work_items(run_id, work_type)
    where work_type = 'run.verify.v1';

create unique index ux_ops_work_items_one_run_judge
    on ops_work_items(run_id, work_type)
    where work_type = 'run.judge.v1';

create trigger trg_app_verification_batches_scope_insert
before insert on app_verification_batches
when not exists (
    select 1
    from app_runs r
    join app_answer_candidates c on c.id = new.answer_candidate_id
    join app_critic_reviews cr on cr.id = new.source_critic_review_id
    join ops_work_items w on w.id = new.work_item_id
    join ops_work_items nw on nw.id = new.next_work_item_id
    where r.id = new.run_id
      and r.project_id = new.project_id
      and c.run_id = r.id
      and c.project_id = r.project_id
      and cr.run_id = r.id
      and cr.answer_candidate_id = c.id
      and cr.decision = 'accepted'
      and w.run_id = r.id
      and w.work_type = 'run.verify.v1'
      and nw.run_id = r.id
      and nw.work_type = 'run.judge.v1'
)
begin
    select raise(abort, 'verification batch scope does not match');
end;

create trigger trg_app_claims_scope_insert
before insert on app_claims
when not exists (
    select 1
    from app_verification_batches b
    join app_answer_candidates c on c.id = new.answer_candidate_id
    where b.id = new.verification_batch_id
      and b.run_id = new.run_id
      and b.project_id = new.project_id
      and b.answer_candidate_id = c.id
      and c.run_id = new.run_id
      and c.project_id = new.project_id
      and (new.task_id is null or exists (
          select 1 from app_tasks t
          where t.id = new.task_id and t.run_id = new.run_id and t.project_id = new.project_id))
)
begin
    select raise(abort, 'verification claim scope does not match');
end;

create trigger trg_app_verifications_scope_insert
before insert on app_verifications
when not exists (
    select 1
    from app_claims c
    where c.id = new.claim_id
      and c.verification_batch_id = new.verification_batch_id
)
begin
    select raise(abort, 'verification result scope does not match');
end;

insert into app_schema_migrations(migration_id, applied_at)
values ('012_verifier_execution', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 12;
