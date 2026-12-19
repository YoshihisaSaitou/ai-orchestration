create table rag_sources (
    id text primary key, project_id text not null references app_projects(id),
    name text not null, source_type text not null, access_scope text not null check(access_scope='owner'),
    classification text not null check(classification='internal'), version integer not null check(version>0),
    deleted_at text
) strict;
create unique index rag_source_name on rag_sources(project_id,name collate nocase) where deleted_at is null;

create table rag_embedding_profiles (
    id text primary key, dimension integer not null check(dimension between 1 and 8192),
    codec text not null check(codec='f32le-l2-v1'), created_at text not null
) strict;
create table rag_documents (
    id text primary key, source_id text not null references rag_sources(id),
    version integer not null, content_hash text not null, indexed_at text not null,
    is_active integer not null check(is_active in (0,1)), unique(source_id,version)
) strict;
create unique index rag_active on rag_documents(source_id) where is_active=1;
create table rag_chunks (
    id text primary key, document_id text not null references rag_documents(id),
    project_id text not null references app_projects(id), chunk_index integer not null, content text not null,
    content_hash text not null, locator text not null, terms text not null, unique(document_id,chunk_index)
) strict;
create table rag_embeddings (
    chunk_id text primary key references rag_chunks(id) on delete cascade,
    project_id text not null references app_projects(id),
    profile_id text not null references rag_embedding_profiles(id), dimension integer not null,
    embedding blob not null check(length(embedding)=dimension*4), embedding_hash text not null
) strict;
create virtual table rag_fts using fts5(chunk_id unindexed, terms);
create table rag_citations (
    message_id text not null references app_messages(id) deferrable initially deferred, run_id text not null references app_runs(id),
    ordinal integer not null, source_id text not null references rag_sources(id), chunk_id text not null,
    version integer not null, content_hash text not null, chunk_hash text not null, locator text not null,
    retrieved_at text not null, relation text not null, verification text not null,
    primary key(message_id,ordinal)
) strict;

insert into app_schema_migrations(migration_id,applied_at)
values ('021_local_rag',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
pragma user_version=21;
