using System.Security.Cryptography;
using System.Text.Json;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    private const string VisionSource = "file:vision:";
    private const string Active = """
        from rag_sources s join rag_documents d on d.source_id=s.id and d.is_active=1
        join rag_chunks c on c.document_id=d.id and c.project_id=s.project_id
        join rag_embeddings e on e.chunk_id=c.id and e.project_id=s.project_id
        join rag_embedding_profiles p on p.id=e.profile_id
        where s.project_id=@project and s.deleted_at is null and s.version=d.version
        and s.access_scope='owner' and s.classification='internal'

        """;

    private static SqliteCommand RagSql(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Key, object? Value)[] args)
    {
        var cmd = CreateCommand(db, tx, sql);
        foreach (var (key, value) in args) Add(cmd, "@" + key, value);
        return cmd;
    }

    public async Task<string> ScopeAsync(string chatId, CancellationToken token)
    {
        using var db = await OpenConnectionAsync(token);
        using var cmd = RagSql(db, null, """
            select c.project_id from app_chats c join app_projects p on p.id=c.project_id
            where c.id=@chat and c.status='active' and p.status='active'
            """, ("chat", chatId));
        return await cmd.ExecuteScalarAsync(token) as string ?? throw RagException.Scope();
    }

    private static async Task<bool> HealthyAsync(SqliteConnection db, SqliteTransaction? tx, CancellationToken token)
    {
        using var check = RagSql(db, tx, "select 1 from sqlite_master where type='table' and name='rag_fts'");
        if (await check.ExecuteScalarAsync(token) == null) return false;
        using var cmd = RagSql(db, tx, """
            select (select count(*) from rag_chunks)=(select count(*) from rag_fts)
            and not exists(select 1 from rag_fts f left join rag_chunks c on c.rowid=f.rowid
                where c.id is not f.chunk_id or c.terms is not f.terms)
            """);
        return (long)(await cmd.ExecuteScalarAsync(token))! == 1;
    }

    public Task RebuildAsync(CancellationToken token) => ExecuteWriteAsync(async (db, tx) =>
    {
        using var cmd = RagSql(db, tx, """
            drop table if exists rag_fts;
            create virtual table rag_fts using fts5(chunk_id unindexed, terms);
            insert into rag_fts(rowid,chunk_id,terms) select rowid,id,terms from rag_chunks;
            """);
        await cmd.ExecuteNonQueryAsync(token);
        if (!await HealthyAsync(db, tx, token)) throw RagException.Index();
    }, token);

    public async Task<(RagSourceV1[] Sources, bool Degraded)> ListAsync(string project, CancellationToken token)
    {
        using var db = await OpenConnectionAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var degraded = !await HealthyAsync(db, tx, token);
        using var cmd = RagSql(db, tx, "select s.id,s.name,s.version,d.content_hash,p.id,count(*),s.source_type " +
            Active + " group by s.id,p.id order by s.name,s.id", ("project", project));
        using var reader = await cmd.ExecuteReaderAsync(token);
        var sources = new List<RagSourceV1>();
        while (await reader.ReadAsync(token))
            sources.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetString(3), reader.GetString(4), reader.GetInt32(5))
            {
                VisionModelId = reader.GetString(6).StartsWith(VisionSource, StringComparison.Ordinal)
                    ? reader.GetString(6)[VisionSource.Length..] : null
            });
        return (sources.ToArray(), degraded);
    }

    private static async Task RetireAsync(SqliteConnection db, SqliteTransaction tx, string project, string id,
        long version, bool delete, CancellationToken token)
    {
        using var update = RagSql(db, tx, """
            update rag_sources set version=version+1,deleted_at=@deleted where id=@id and project_id=@project
            and access_scope='owner' and classification='internal' and version=@version and deleted_at is null
            """, ("deleted", delete ? FormatDate(DateTimeOffset.UtcNow) : null), ("id", id),
            ("project", project), ("version", version));
        if (await update.ExecuteNonQueryAsync(token) != 1) throw RagException.Conflict();
        using var cmd = RagSql(db, tx, """
            delete from rag_fts where rowid in (select c.rowid from rag_chunks c
              join rag_documents d on c.document_id=d.id where d.source_id=@id);
            delete from rag_chunks where document_id in (select id from rag_documents where source_id=@id);
            update rag_documents set is_active=0 where source_id=@id;
            """, ("id", id));
        await cmd.ExecuteNonQueryAsync(token);
    }

    public Task DeleteAsync(string project, string id, long version, CancellationToken token) =>
        ExecuteWriteAsync(async (db, tx) =>
        {
            if (!await HealthyAsync(db, tx, token)) throw RagException.Index();
            await RetireAsync(db, tx, project, id, version, true, token);
        }, token);

    public async Task<RagSourceV1> SaveAsync(string project, RagImportV1 input, string? id,
        long version, RagPiece[] pieces, CancellationToken token)
    {
        var source = id ?? $"src_{Guid.CreateVersion7():N}";
        var document = $"doc_{Guid.CreateVersion7():N}";
        var dim = pieces[0].Vector.Length;
        var hash = RagDigest.SourceHash(input);
        var now = FormatDate(DateTimeOffset.UtcNow);
        await ExecuteWriteAsync(async (db, tx) =>
        {
            if (!await HealthyAsync(db, tx, token)) throw RagException.Index();
            if (id == null)
            {
                using var add = RagSql(db, tx, """
                    insert or ignore into rag_sources values(@id,@project,@name,'file','owner','internal',1,null)
                    """, ("id", source), ("project", project), ("name", input.Name));
                if (await add.ExecuteNonQueryAsync(token) != 1) throw RagException.Conflict();
            }
            else await RetireAsync(db, tx, project, source, version, false, token);

            using var init = RagSql(db, tx, """
                update rag_sources set source_type=@type where id=@source and project_id=@project;
                insert into rag_documents values(@doc,@source,@version,@hash,@now,1);
                insert or ignore into rag_embedding_profiles values(@profile,@dim,'f32le-l2-v1',@now);
                select dimension from rag_embedding_profiles where id=@profile
                """, ("doc", document), ("source", source), ("version", version + 1), ("hash", hash),
                ("now", now), ("profile", input.ProfileId), ("dim", dim), ("project", project),
                ("type", input.VisionModelId == null ? "file" : VisionSource + input.VisionModelId));
            if (Convert.ToInt32(await init.ExecuteScalarAsync(token)) != dim) throw RagException.InvalidData();
            for (var i = 0; i < pieces.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                var piece = pieces[i];
                if (piece.Vector.Length != dim) throw RagException.InvalidData();
                var bytes = new byte[dim * 4];
                Buffer.BlockCopy(piece.Vector, 0, bytes, 0, bytes.Length);
                using var insert = RagSql(db, tx, """
                    insert into rag_chunks values(@id,@doc,@project,@i,@text,@hash,@locator,@terms);
                    insert into rag_fts(rowid,chunk_id,terms) values(last_insert_rowid(),@id,@terms);
                    insert into rag_embeddings values(@id,@project,@profile,@dim,@bytes,@checksum);
                    """, ("id", $"chk_{Guid.CreateVersion7():N}"), ("doc", document), ("project", project),
                    ("i", i), ("text", piece.Text), ("hash", RagDigest.Hash(piece.Text)),
                    ("locator", piece.Locator), ("terms", piece.Terms), ("profile", input.ProfileId),
                    ("dim", dim), ("bytes", bytes), ("checksum", Convert.ToHexStringLower(SHA256.HashData(bytes))));
                await insert.ExecuteNonQueryAsync(token);
            }
        }, token);
        return new(source, input.Name, version + 1, hash, input.ProfileId, pieces.Length) { VisionModelId = input.VisionModelId };
    }

    private const string HitColumns = "select c.id,s.id,s.name,s.version,d.content_hash,c.content_hash,c.locator,c.content";
    private static RagHitV1 ReadHit(SqliteDataReader r, DateTimeOffset now)
    {
        if (RagDigest.Hash(r.GetString(7)) != r.GetString(5)) throw RagException.InvalidData();
        return new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5),
            r.GetString(6), r.GetString(7), 0, now);
    }

    public async Task<List<RagCandidate>> FindAsync(string project, RagQueryV1 query, string match,
        DateTimeOffset now, CancellationToken token, bool strict = false)
    {
        using var db = await OpenConnectionAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        if (!await HealthyAsync(db, tx, token)) throw RagException.Index();
        var scope = Active + " and p.id=@profile and s.id in (select value from json_each(@ids)) ";
        var ids = JsonSerializer.Serialize(query.SourceIds);
        SqliteCommand Query(string sql) => RagSql(db, tx, sql, ("project", project), ("profile", query.ProfileId),
            ("ids", ids), ("visionLabel", RagHitV1.VisionLabel));
        using var count = Query("select count(distinct s.id),count(*) " + scope);
        using (var row = await count.ExecuteReaderAsync(token))
        {
            await row.ReadAsync(token);
            if (row.GetInt32(0) != query.SourceIds.Length) throw RagException.Scope();
            if (row.GetInt32(1) > 10000) throw new RagException("rag_index_required", "検索する資料を絞ってください。");
        }
        // Check all selected sources first, then exclude generated passages before either ranking limit.
        if (strict) scope += " and instr(c.locator,@visionLabel)<>1 ";
        var ranks = new Dictionary<string, int>();
        if (match.Length > 0)
        {
            using var fts = Query("select chunk_id from rag_fts where rag_fts match @match and rowid in (select c.rowid " +
                scope + ") order by rank,chunk_id limit 20");
            Add(fts, "@match", match);
            using var words = await fts.ExecuteReaderAsync(token);
            while (await words.ReadAsync(token)) ranks.Add(words.GetString(0), ranks.Count + 1);
        }
        using var cmd = Query(HitColumns + ",e.embedding,e.embedding_hash,e.dimension,p.dimension " + scope);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var candidates = new List<RagCandidate>();
        while (await reader.ReadAsync(token))
        {
            var hit = ReadHit(reader, now);
            var bytes = (byte[])reader[8];
            if (reader.GetInt32(10) != reader.GetInt32(11) || bytes.Length != reader.GetInt32(11) * 4 ||
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != reader.GetString(9)) throw RagException.InvalidData();
            var vector = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
            candidates.Add(new(hit, vector, ranks.TryGetValue(hit.ChunkId, out var rank) ? rank : null));
        }
        return candidates;
    }

    private static async Task<string> PreparePublicationAsync(SqliteConnection db, SqliteTransaction tx,
        string runId, string messageId, string candidate, CancellationToken token)
    {
        var context = await ContextCoreAsync(db, tx, runId, token);
        if (context == null) return candidate;
        var result = RagEvidence.Verify(candidate, context);
        foreach (var citation in result.Citations)
        {
            var hit = citation.Hit;
            using var insert = RagSql(db, tx, """
                insert into rag_citations values(@message,@run,@number,@source,@chunk,@version,@hash,
                    @chunkHash,@locator,@time,@relation,@status)
                """, ("message", messageId), ("run", runId), ("number", citation.Number),
                ("source", hit.SourceId), ("chunk", hit.ChunkId), ("version", hit.Version), ("hash", hit.Hash),
                ("chunkHash", hit.ChunkHash), ("locator", hit.Locator), ("time", FormatDate(hit.RetrievedAt)),
                ("relation", citation.Exact ? "supports" : "context_only"), ("status", citation.Exact ? "verified" : "unknown"));
            await insert.ExecuteNonQueryAsync(token);
        }
        return result.Body;
    }

    public async Task<RagContextV1?> ContextAsync(string runId, CancellationToken token)
    {
        using var db = await OpenConnectionAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        return await ContextCoreAsync(db, tx, runId, token);
    }

    private static async Task<RagContextV1?> ContextCoreAsync(SqliteConnection db, SqliteTransaction tx,
        string runId, CancellationToken token)
    {
        using var cmd = RagSql(db, tx, """
            select r.project_id,json_extract(s.config_json,'$.rag') from app_runs r
            join app_config_snapshots s on s.id=r.config_snapshot_id where r.id=@id
            """, ("id", runId));
        string project;
        RagSnapshot snapshot;
        using (var row = await cmd.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token) || row.IsDBNull(1)) return null;
            project = row.GetString(0);
            snapshot = JsonSerializer.Deserialize<RagSnapshot>(row.GetString(1), JsonSerializerOptions.Web)!;
        }
        var hits = new List<RagHitV1>();
        foreach (var id in snapshot.ChunkIds)
        {
            using var hit = RagSql(db, tx, HitColumns + " " + Active + " and c.id=@id and p.id=@profile",
                ("id", id), ("project", project), ("profile", snapshot.ProfileId));
            using var row = await hit.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token) || !snapshot.SourceIds.Contains(row.GetString(1))) return new(snapshot.Mode, []);
            hits.Add(ReadHit(row, snapshot.RetrievedAt));
        }
        return new(snapshot.Mode, hits.ToArray());
    }
}
