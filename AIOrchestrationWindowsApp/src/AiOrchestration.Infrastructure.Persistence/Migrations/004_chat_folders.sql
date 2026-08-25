create table if not exists app_chat_folders (
    id text primary key check (length(id) between 5 and 40),
    project_id text not null references app_projects(id) on delete restrict,
    name text not null check (length(trim(name)) between 1 and 200),
    sort_order integer not null default 0 check (sort_order >= 0),
    created_at text not null,
    updated_at text not null,
    version integer not null default 0 check (version >= 0)
) strict;

create unique index if not exists ux_app_chat_folders_project_name
    on app_chat_folders(project_id, lower(name));

create index if not exists ix_app_chat_folders_project_sort
    on app_chat_folders(project_id, sort_order, name, id);

alter table app_chats
    add column chat_folder_id text null references app_chat_folders(id) on delete restrict;

create index if not exists ix_app_chats_project_folder_created
    on app_chats(project_id, chat_folder_id, created_at desc);

create trigger if not exists trg_app_chats_folder_project_insert
before insert on app_chats
when new.chat_folder_id is not null
 and not exists (
     select 1 from app_chat_folders f
     where f.id = new.chat_folder_id and f.project_id = new.project_id)
begin
    select raise(abort, 'chat folder project mismatch');
end;

create trigger if not exists trg_app_chats_folder_project_update
before update of project_id, chat_folder_id on app_chats
when new.chat_folder_id is not null
 and not exists (
     select 1 from app_chat_folders f
     where f.id = new.chat_folder_id and f.project_id = new.project_id)
begin
    select raise(abort, 'chat folder project mismatch');
end;

insert into app_schema_migrations(migration_id, applied_at)
values ('004_chat_folders', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 4;
