-- Keep the parent table and its dependent claims intact while relaxing two links.
create temp table prior_batch_links (
    id text primary key, review_id text, next_id text
) without rowid;
insert into prior_batch_links select id, source_critic_review_id, next_work_item_id from app_verification_batches;
drop trigger if exists trg_app_verification_batches_scope_insert;
alter table app_verification_batches drop column source_critic_review_id;
alter table app_verification_batches drop column next_work_item_id;
alter table app_verification_batches add column source_critic_review_id text references app_critic_reviews(id) on delete restrict;
alter table app_verification_batches add column next_work_item_id text references ops_work_items(id) on delete restrict;
update app_verification_batches set (source_critic_review_id, next_work_item_id) =
    (select review_id, next_id from prior_batch_links where id = app_verification_batches.id);
drop table prior_batch_links;

create trigger trg_app_verification_batches_scope_insert
before insert on app_verification_batches
when not exists (
    select 1
    from app_runs r
    join app_answer_candidates c on c.id = new.answer_candidate_id
    left join app_role_model_settings m on m.version = r.role_model_version
    left join app_critic_reviews cr on cr.id = new.source_critic_review_id
    join ops_work_items w on w.id = new.work_item_id
    left join ops_work_items nw on nw.id = new.next_work_item_id
    where r.id = new.run_id
      and r.project_id = new.project_id
      and c.run_id = r.id
      and c.project_id = r.project_id
      and case coalesce(json_extract(m.models_json, '$.useCritic'), 1)
          when 0 then new.source_critic_review_id is null
          when 1 then cr.run_id = r.id and cr.answer_candidate_id = c.id and cr.decision = 'accepted'
      end
      and w.run_id = r.id
      and w.work_type = 'run.verify.v1'
      and case coalesce(json_extract(m.models_json, '$.useJudge'), 1)
          when 0 then new.next_work_item_id is null
          when 1 then nw.run_id = r.id and nw.work_type = 'run.judge.v1'
      end
)
begin
    select raise(abort, 'verification batch scope does not match');
end;

insert into app_schema_migrations(migration_id, applied_at)
values ('018_optional_agents', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version = 18;

