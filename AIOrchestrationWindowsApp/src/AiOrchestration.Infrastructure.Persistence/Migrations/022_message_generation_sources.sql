create table app_message_generation_sources (
    message_id text primary key references app_messages(id) on delete restrict,
    source_message_id text not null references app_messages(id) on delete restrict,
    check (message_id <> source_message_id)
) strict;

-- Legacy removals retain a parent branch. A legacy chat fork identifies its
-- source chat only while the completed operation record is still available.
with recursive edges(child, parent) as (
    select id, parent_branch_id from app_chat_branches where parent_branch_id is not null
    union
    select child.id, parent.id
    from ops_idempotency_records op
    join app_chats dest on dest.id = json_extract(op.response_json, '$.chat_id')
        and dest.project_id = op.project_scope
    join app_chats src on src.id = substr(op.endpoint, length('/api/v1/chats/') + 1,
        length(op.endpoint) - length('/api/v1/chats//forks')) and src.project_id = dest.project_id
    join app_chat_branches child on child.chat_id = dest.id and child.reason = 'initial'
    join app_chat_branches parent on parent.chat_id = src.id
    where op.state = 'completed' and op.response_status_code = 201
        and op.endpoint = '/api/v1/chats/' || src.id || '/forks' and dest.id <> src.id
), ancestry(child, ancestor) as (
    -- Only copies need an ancestry walk, not every edit or regeneration.
    select e.child, e.parent from edges e
    join app_chat_branches b on b.id = e.child and b.reason in ('initial', 'fork')
    union
    select a.child, e.parent from ancestry a join edges e on e.child = a.ancestor
)
insert into app_message_generation_sources(message_id, source_message_id)
select copy.id, min(original.id)
from app_chat_branches b
join ancestry a on a.child = b.id
join app_messages copy on copy.branch_id = b.id and copy.chat_id = b.chat_id
join app_chats dest on dest.id = b.chat_id
join app_chat_branches ancestor on ancestor.id = a.ancestor
join app_messages original on original.chat_id = ancestor.chat_id and original.branch_id = ancestor.id
    and original.created_at = copy.created_at and original.role = 'assistant'
    and original.public_content = copy.public_content and original.classification = copy.classification
join app_chats src on src.id = original.chat_id and src.project_id = dest.project_id
left join app_runs r on r.project_id = dest.project_id and r.chat_id = original.chat_id
    and r.chat_branch_id = original.branch_id and r.request_message_id = original.parent_message_id
    and r.state = 'completed' and r.completed_at = original.created_at
where b.reason in ('initial', 'fork') and copy.created_at <= b.created_at
    and copy.role = 'assistant' and copy.replaces_message_id is null
    and (original.replaces_message_id is not null or r.id is not null) and copy.id <> original.id
    and not exists (select 1 from app_runs own where own.chat_id = copy.chat_id
        and own.chat_branch_id = copy.branch_id and own.request_message_id = copy.parent_message_id
        and own.completed_at = copy.created_at)
-- An identical edited message at the same instant makes attribution unsafe.
group by copy.id having count(distinct original.id) = 1
    and count(original.replaces_message_id) = 0 and count(distinct r.id) = 1;

insert into app_schema_migrations(migration_id, applied_at)
values ('022_message_generation_sources', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version = 22;
