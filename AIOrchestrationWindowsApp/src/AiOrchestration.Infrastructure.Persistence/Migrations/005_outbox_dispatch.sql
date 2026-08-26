alter table ops_outbox_messages
add column failed_at text null;

drop index if exists ix_ops_outbox_messages_pending;

create index ix_ops_outbox_messages_pending
    on ops_outbox_messages(available_at, created_at, id)
    where processed_at is null and failed_at is null;

insert into app_schema_migrations(migration_id, applied_at)
values ('005_outbox_dispatch', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 5;
