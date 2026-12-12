alter table app_chat_folders add column parent_folder_id text null references app_chat_folders(id) on delete restrict;

drop index ux_app_chat_folders_project_name;
create unique index ux_app_chat_folders_sibling_name on app_chat_folders(project_id, ifnull(parent_folder_id, ''), lower(name));
create index ix_app_chat_folders_parent on app_chat_folders(parent_folder_id);

create trigger trg_folder_parent_insert before insert on app_chat_folders
when new.parent_folder_id is not null and not exists (
    select 1 from app_chat_folders where id = new.parent_folder_id and project_id = new.project_id)
begin
    select raise(abort, 'folder parent missing');
end;

create trigger trg_folder_parent_update before update of parent_folder_id, project_id on app_chat_folders
when new.parent_folder_id is not null
begin
    select raise(abort, 'folder parent missing') where not exists (
        select 1 from app_chat_folders where id = new.parent_folder_id and project_id = new.project_id);
    select raise(abort, 'folder parent cycle') where exists (
        with recursive ancestors(id) as (
            select new.parent_folder_id union all
            select f.parent_folder_id from app_chat_folders f join ancestors a on f.id = a.id
            where f.parent_folder_id is not null)
        select 1 from ancestors where id = new.id);
end;

create view app_chat_folder_paths as
with recursive folders(id, path) as (
    select id, name from app_chat_folders where parent_folder_id is null
    union all
    select f.id, folders.path || ' › ' || f.name
    from app_chat_folders f join folders on f.parent_folder_id = folders.id
)
select id, path from folders;

insert into app_schema_migrations(migration_id, applied_at)
values ('014_chat_folder_tree', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));
pragma user_version = 14;
