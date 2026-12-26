using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    // Per read snapshot and query only. No hit, source or rank is shared between rows.
    private sealed class VectorScores(float[] query)
    {
        private const int Budget = 2 * 1024 * 1024;
        private readonly Dictionary<string, (byte[] Bytes, double Score)> _verified = new(StringComparer.Ordinal);

        public double Compare(SqliteDataReader row, string checksum)
        {
            // SQLite owns this span until the next step/reset. Consume it before the iterator yields.
            var bytes = SQLitePCL.raw.sqlite3_column_blob(row.Handle!, 8);
            if (query.Length is < 1 or > 8192 || bytes.Length != query.Length * sizeof(float))
                throw RagException.InvalidData();
            if (_verified.TryGetValue(checksum, out var previous))
            {
                if (!bytes.SequenceEqual(previous.Bytes)) throw RagException.InvalidData();
                return previous.Score;
            }

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(bytes, hash);
            Span<char> hex = stackalloc char[64];
            if (!Convert.TryToHexStringLower(hash, hex, out _) || !hex.SequenceEqual(checksum))
                throw RagException.InvalidData();

            // The Windows store is f32le. Read in place and keep the original double accumulation order.
            var vector = MemoryMarshal.Cast<byte, float>(bytes);
            double score = 0;
            for (int i = 0; i < vector.Length; i++) score += query[i] * (double)vector[i];
            if (!double.IsFinite(score)) throw RagException.InvalidData();
            if (_verified.Count < 512 && (_verified.Count + 1) * bytes.Length <= Budget)
                _verified.Add(checksum, (bytes.ToArray(), score));
            return score;
        }
    }

    // Pending vectors are never joined by retrieval or publication. Keep only content keys in RAM.
    public async Task<HashSet<string>> PrepareVectorsAsync(string project, RagImportV1 input, string? source,
        CancellationToken token)
    {
        await ExecuteWriteAsync(async (db, tx) =>
        {
            using var clean = RagSql(db, tx, "delete from rag_pending_vectors where created_at < @cutoff",
                ("cutoff", FormatDate(DateTimeOffset.UtcNow.AddDays(-7))));
            await clean.ExecuteNonQueryAsync(token);
            if (source == null) return;
            using var reuse = RagSql(db, tx, """
                insert or ignore into rag_pending_vectors
                select @project,@name,@profile,c.content_hash,e.dimension,e.embedding,e.embedding_hash,@now
                """ + " " + Active + " and s.id=@source and s.name=@name collate nocase and p.id=@profile",
                ("project", project), ("source", source), ("name", input.Name),
                ("profile", input.ProfileId), ("now", FormatDate(DateTimeOffset.UtcNow)));
            await reuse.ExecuteNonQueryAsync(token);
        }, token);
        using var connection = await OpenConnectionAsync(token);
        using var keys = RagSql(connection, null, """
            select v.content_hash,v.embedding,v.embedding_hash,p.dimension
            from rag_pending_vectors v left join rag_embedding_profiles p on p.id=v.profile_id
            where v.project_id=@project and v.name=@name and v.profile_id=@profile
            """, ("project", project), ("name", input.Name), ("profile", input.ProfileId));
        using var row = await keys.ExecuteReaderAsync(token);
        var known = new HashSet<string>(StringComparer.Ordinal);
        while (await row.ReadAsync(token))
        {
            token.ThrowIfCancellationRequested();
            var bytes = (byte[])row[1];
            if ((!row.IsDBNull(3) && row.GetInt32(3) * sizeof(float) != bytes.Length) ||
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.GetString(2)) continue;
            known.Add(row.GetString(0));
        }
        return known;
    }

    public Task StageVectorsAsync(string project, RagImportV1 input, IReadOnlyList<RagVector> vectors,
        CancellationToken token) => ExecuteWriteAsync(async (db, tx) =>
    {
        using var insert = RagSql(db, tx, """
            insert or replace into rag_pending_vectors values(@project,@name,@profile,@hash,@dim,@bytes,@checksum,@now)
            """, ("project", project), ("name", input.Name), ("profile", input.ProfileId),
            ("now", FormatDate(DateTimeOffset.UtcNow)));
        var hash = insert.Parameters.Add("@hash", SqliteType.Text);
        var dim = insert.Parameters.Add("@dim", SqliteType.Integer);
        var data = insert.Parameters.Add("@bytes", SqliteType.Blob);
        var checksum = insert.Parameters.Add("@checksum", SqliteType.Text);
        foreach (var vector in vectors)
        {
            token.ThrowIfCancellationRequested();
            var bytes = new byte[vector.Vector.Length * sizeof(float)];
            Buffer.BlockCopy(vector.Vector, 0, bytes, 0, bytes.Length);
            hash.Value = vector.Hash;
            dim.Value = vector.Vector.Length;
            data.Value = bytes;
            checksum.Value = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await insert.ExecuteNonQueryAsync(token);
        }
    }, token);

    private static async Task ClearPendingAsync(SqliteConnection db, SqliteTransaction tx, string project,
        string source, CancellationToken token)
    {
        using var remove = RagSql(db, tx, """
            delete from rag_pending_vectors where project_id=@project and name=(
                select name from rag_sources where project_id=@project and id=@source)
            """, ("project", project), ("source", source));
        await remove.ExecuteNonQueryAsync(token);
    }
}
