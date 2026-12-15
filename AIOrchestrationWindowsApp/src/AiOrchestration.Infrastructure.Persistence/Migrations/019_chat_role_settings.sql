alter table app_role_model_settings add column chat_id text references app_chats(id) on delete restrict;
alter table app_role_model_settings add column inherit_global integer not null default 0
    check (inherit_global = 0 or (inherit_global = 1 and chat_id is not null));
create index ix_role_settings_scope_version on app_role_model_settings(chat_id, version desc);

insert into app_schema_migrations(migration_id, applied_at)
values ('019_chat_role_settings', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version = 19;

