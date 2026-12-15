create table app_role_model_settings (
    version integer primary key check (version >= 0),
    models_json text not null check (json_valid(models_json) and json_type(models_json) = 'object'),
    has_overrides integer not null check (has_overrides in (0, 1)),
    created_at text not null
) strict;

insert into app_role_model_settings values
    (0, '{"planner":"default","worker":"default","critic":"default","judge":"default"}', 0, strftime('%Y-%m-%dT%H:%M:%fZ','now'));

alter table app_runs add column role_model_version integer references app_role_model_settings(version) on delete restrict;

insert into app_schema_migrations(migration_id, applied_at)
values ('016_role_models', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version = 16;
