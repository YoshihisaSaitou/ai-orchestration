create table model_training_jobs (
    id text primary key,
    due text not null,
    state text not null check(state in ('queued','running','publishing','cancelled','failed','succeeded')),
    job_json text not null check(json_valid(job_json) and json_extract(job_json,'$.State') = state
        and json_extract(job_json,'$.Id') = id)
) strict;
create index training_due on model_training_jobs(state,due,id);
create unique index training_single_active on model_training_jobs((1)) where state in ('running','publishing');
insert into app_schema_migrations(migration_id,applied_at)
values ('024_model_training',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version=24;
