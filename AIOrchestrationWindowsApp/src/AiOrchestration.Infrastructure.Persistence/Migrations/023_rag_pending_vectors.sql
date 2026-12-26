create table rag_pending_vectors (
    project_id text not null references app_projects(id) on delete cascade,
    name text not null collate nocase,
    profile_id text not null,
    content_hash text not null check(length(content_hash)=64),
    dimension integer not null check(dimension between 1 and 8192),
    embedding blob not null check(length(embedding)=dimension*4),
    embedding_hash text not null check(length(embedding_hash)=64),
    created_at text not null,
    primary key(project_id,name,profile_id,content_hash)
) strict, without rowid;
create index rag_pending_expiry on rag_pending_vectors(created_at);
insert into app_schema_migrations(migration_id,applied_at)
values ('023_rag_pending_vectors',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version=23;
