-- Keep all existing project and run references intact, including old default names.
create table app_standalone_scope (
    singleton integer primary key check (singleton = 1),
    project_id text not null unique references app_projects(id) on delete restrict
) strict;

insert into app_projects(id, name, status, created_at, updated_at, version)
values (@standalone, '通常チャット', 'active', @created, @created, 0);
insert into app_standalone_scope(singleton, project_id) values (1, @standalone);

insert into app_schema_migrations(migration_id, applied_at) values ('015_chat_workspace', @created);
pragma user_version = 15;
