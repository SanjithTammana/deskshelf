using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Data.Sqlite;

namespace DeskShelf.Context;

/// <summary>
/// Encrypted local SQLite3MC store (WAL, cache_size=-4000, temp_store=MEMORY, auto_vacuum=INCREMENTAL).
/// Threat model: protects confidentiality at rest against offline disk theft, multi-user snooping,
/// backup leaks, and naive plaintext scraping. Does NOT defend against active same-user infostealers
/// (TotalRecall Reloaded / Chrome ABE boundary).
/// </summary>
internal sealed class ContextDb : IDisposable
{
    public const string MinSqliteVersion = "3.50.2";
    private const int DekLengthBytes = 32;

    private readonly object _gate = new();
    private readonly string _dbPath;
    private readonly string _dekPath;
    private readonly byte[] _entropy;
    private SqliteConnection? _conn;
    private bool _disposed;

    public string DbPath => _dbPath;
    public string DekPath => _dekPath;
    public string SqliteVersion { get; private set; } = "";
    public string DbInstanceId { get; private set; } = "";
    public int AutoVacuumMode { get; private set; }

    public ContextDb(string directory, byte[]? testEntropy = null)
    {
        Directory.CreateDirectory(directory);
        _dbPath = Path.Combine(directory, "deskspace.db");
        _dekPath = Path.Combine(directory, "dek.bin");
        _entropy = testEntropy ?? "DeskSpace.ContextDb.DEK.v1"u8.ToArray();
    }

    public void Open()
    {
        lock (_gate)
        {
            if (_conn is not null) return;
            var dek = LoadOrCreateDek(_dekPath, _entropy);
            try
            {
                OpenWithKey(dek);
            }
            finally
            {
                // Zero transient DEK bytes immediately after open (managed SQL string lifetime stays minimal).
                CryptographicOperations.ZeroMemory(dek);
            }
        }
    }

    public void OpenWithRawKey(ReadOnlySpan<byte> rawDek)
    {
        if (rawDek.Length != DekLengthBytes) throw new ArgumentException("DEK must be 32 bytes.", nameof(rawDek));
        lock (_gate)
        {
            CloseCore();
            OpenWithKey(rawDek);
        }
    }

    private void OpenWithKey(ReadOnlySpan<byte> dek)
    {
        var isNew = !File.Exists(_dbPath) || new FileInfo(_dbPath).Length == 0;
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false // Required so Wipe closes OS file handles cleanly (F-S108).
        };
        var conn = new SqliteConnection(csb.ConnectionString);
        conn.Open();
        try
        {
            // 1. Raw 256-bit key literal in SQLite3MC hex syntax BEFORE any SELECT or schema check (F-S102).
            var hex = Convert.ToHexString(dek);
            ExecuteNonQuery(conn, $"PRAGMA key = \"x'{hex}'\";");

            // 2. Verify SQLite version >= 3.50.2 (mitigates CVE-2025-6965).
            var version = ExecuteScalarString(conn, "SELECT sqlite_version();");
            if (!IsVersionAtLeast(version, MinSqliteVersion))
                throw new InvalidOperationException($"SQLite version {version} is below required floor {MinSqliteVersion}.");
            SqliteVersion = version;

            // 3. On new empty DB, set auto_vacuum = INCREMENTAL BEFORE WAL and any DDL (F-S102).
            if (isNew)
                ExecuteNonQuery(conn, "PRAGMA auto_vacuum = INCREMENTAL;");

            // 4. Touch page 1 explicitly so a wrong key fails immediately (sqlite_version alone does not read page 1).
            _ = ExecuteScalarLong(conn, "SELECT count(*) FROM sqlite_master;");

            // 5. Bounded PRAGMAs (temp_store = MEMORY prevents plaintext %TEMP% spills; no mmap under encryption).
            ExecuteNonQuery(conn, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(conn, "PRAGMA synchronous = NORMAL;");
            ExecuteNonQuery(conn, "PRAGMA cache_size = -4000;");
            ExecuteNonQuery(conn, "PRAGMA temp_store = MEMORY;");
            ExecuteNonQuery(conn, "PRAGMA busy_timeout = 5000;");
            ExecuteNonQuery(conn, "PRAGMA foreign_keys = ON;");

            AutoVacuumMode = (int)ExecuteScalarLong(conn, "PRAGMA auto_vacuum;");
            if (isNew && AutoVacuumMode != 2)
                throw new InvalidOperationException($"Expected auto_vacuum=2 (INCREMENTAL), got {AutoVacuumMode}.");

            EnsureSchema(conn);
            DbInstanceId = EnsureDbInstanceId(conn);
            _conn = conn;
        }
        catch
        {
            conn.Dispose();
            SqliteConnection.ClearAllPools();
            throw;
        }
    }

    public void Rekey(ReadOnlySpan<byte> newRawDek)
    {
        if (newRawDek.Length != DekLengthBytes) throw new ArgumentException("DEK must be 32 bytes.", nameof(newRawDek));
        lock (_gate)
        {
            var conn = RequireOpen();
            // Verify WAL checkpoint completed with busy == 0 before rekeying (F-C13).
            using (var ckpt = conn.CreateCommand())
            {
                ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var r = ckpt.ExecuteReader();
                if (r.Read() && !r.IsDBNull(0) && r.GetInt64(0) != 0)
                    throw new IOException("Cannot rekey while WAL checkpoint is busy.");
            }
            // Write wrapped new DEK to temp file BEFORE rekeying DB so disk-full cannot orphan DB (F-C13).
            var newTmp = _dekPath + ".rekey";
            var backup = _dekPath + ".bak";
            SaveDek(newTmp, newRawDek, _entropy);
            var hex = Convert.ToHexString(newRawDek);
            try
            {
                ExecuteNonQuery(conn, $"PRAGMA rekey = \"x'{hex}'\";");
                if (File.Exists(_dekPath)) File.Copy(_dekPath, backup, overwrite: true);
                File.Move(newTmp, _dekPath, overwrite: true);
                try { File.Delete(backup); } catch { }
            }
            catch
            {
                try { if (File.Exists(newTmp)) File.Delete(newTmp); } catch { }
                throw;
            }
        }
    }

    public void FlushBatch(IReadOnlyList<RawContextEvent> batch, Func<RawContextEvent, bool> canCommit)
    {
        if (batch.Count == 0) return;
        lock (_gate)
        {
            var conn = RequireOpen();
            using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            try
            {
                foreach (var ev in batch)
                {
                    if (!canCommit(ev))
                    {
                        tx.Rollback();
                        return;
                    }
                    UpsertEventCore(conn, tx, ev);
                }
                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { }
                throw;
            }
        }
    }

    public long UpsertEvent(RawContextEvent ev)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var tx = conn.BeginTransaction(deferred: false);
            var id = UpsertEventCore(conn, tx, ev);
            tx.Commit();
            return id;
        }
    }

    private static long UpsertEventCore(SqliteConnection conn, SqliteTransaction tx, RawContextEvent ev)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO context_entities(kind, canonical_key, title, domain_or_exe, opener_type, tokens_json, decay_weight, last_seen)
            VALUES ($kind, $key, $title, $dom, $opener, '[]', 1.0, $ts)
            ON CONFLICT(canonical_key) DO UPDATE SET
                title = excluded.title,
                domain_or_exe = excluded.domain_or_exe,
                last_seen = MAX(context_entities.last_seen, excluded.last_seen),
                decay_weight = MIN(10.0, context_entities.decay_weight * 0.95 + 0.15)
            RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$kind", ev.Kind);
        cmd.Parameters.AddWithValue("$key", TextBounds.Clip(ev.CanonicalKey, TextBounds.CanonicalKeyMax));
        cmd.Parameters.AddWithValue("$title", TextBounds.Clip(ev.Title, TextBounds.TitleMax));
        cmd.Parameters.AddWithValue("$dom", TextBounds.Clip(ev.DomainOrExe, TextBounds.DomainOrExeMax));
        cmd.Parameters.AddWithValue("$opener", TextBounds.Clip(ev.OpenerType, 64));
        cmd.Parameters.AddWithValue("$ts", ev.TsUnixSec);
        var entityId = Convert.ToInt64(cmd.ExecuteScalar());

        if (!string.IsNullOrEmpty(ev.Anchors) || !string.IsNullOrEmpty(ev.Excerpt))
        {
            using var snap = conn.CreateCommand();
            snap.Transaction = tx;
            snap.CommandText = """
                INSERT INTO semantic_snapshots(entity_id, ts, source, anchors, excerpt, keywords_csv, project_hint, prefix_ctx)
                VALUES ($eid, $ts, $src, $anc, $exc, $kw, $proj, $ctx);
                """;
            snap.Parameters.AddWithValue("$eid", entityId);
            snap.Parameters.AddWithValue("$ts", ev.TsUnixSec);
            snap.Parameters.AddWithValue("$src", ev.Source);
            snap.Parameters.AddWithValue("$anc", TextBounds.Clip(ev.Anchors, TextBounds.AnchorsMax));
            snap.Parameters.AddWithValue("$exc", TextBounds.Clip(ev.Excerpt, TextBounds.ExcerptMax));
            snap.Parameters.AddWithValue("$kw", TextBounds.Clip(ev.KeywordsCsv, TextBounds.KeywordsCsvMax));
            snap.Parameters.AddWithValue("$proj", (object?)TextBounds.Clip(ev.ProjectHint, TextBounds.ProjectHintMax) ?? DBNull.Value);
            snap.Parameters.AddWithValue("$ctx", TextBounds.Clip(ev.PrefixCtx, TextBounds.PrefixCtxMax));
            snap.ExecuteNonQuery();
        }
        return entityId;
    }

    public long SaveEpisode(Episode ep)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            if (ep.Id <= 0)
            {
                cmd.CommandText = """
                    INSERT INTO episodes(started_at, ended_at, boundary_src, continued_from_id, explicit_task_label,
                        micro_switches_json, tokens_json, entity_ids_json, transition_seq_json, receipt)
                    VALUES ($s, $e, $b, $c, $lbl, $ms, $tok, $ent, $tr, $r)
                    RETURNING id;
                    """;
            }
            else
            {
                cmd.CommandText = """
                    UPDATE episodes SET ended_at=$e, boundary_src=$b, continued_from_id=$c, explicit_task_label=$lbl,
                        micro_switches_json=$ms, tokens_json=$tok, entity_ids_json=$ent, transition_seq_json=$tr, receipt=$r
                    WHERE id=$id RETURNING id;
                    """;
                cmd.Parameters.AddWithValue("$id", ep.Id);
            }
            cmd.Parameters.AddWithValue("$s", ep.StartedAt);
            cmd.Parameters.AddWithValue("$e", (object?)ep.EndedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$b", ep.BoundarySrc);
            cmd.Parameters.AddWithValue("$c", (object?)ep.ContinuedFromId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$lbl", (object?)TextBounds.Clip(ep.ExplicitTaskLabel, TextBounds.LabelMax) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ms", TextBounds.Clip(ep.MicroSwitchesJson, TextBounds.TokensJsonMax));
            cmd.Parameters.AddWithValue("$tok", TextBounds.Clip(ep.TokensJson, TextBounds.TokensJsonMax));
            cmd.Parameters.AddWithValue("$ent", TextBounds.Clip(ep.EntityIdsJson, TextBounds.TokensJsonMax));
            cmd.Parameters.AddWithValue("$tr", TextBounds.Clip(ep.TransitionSeqJson, 8192));
            cmd.Parameters.AddWithValue("$r", TextBounds.Clip(ep.Receipt, TextBounds.ReceiptMax));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public IReadOnlyList<Episode> GetRecentEpisodes(long sinceUnixSec, int limit = 20)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            var list = new List<Episode>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, started_at, ended_at, boundary_src, continued_from_id, explicit_task_label,
                       micro_switches_json, tokens_json, entity_ids_json, transition_seq_json, receipt
                FROM episodes WHERE started_at >= $since ORDER BY started_at DESC LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$since", sinceUnixSec);
            cmd.Parameters.AddWithValue("$lim", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new Episode(
                    r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2),
                    r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10)));
            }
            return list;
        }
    }

    public void UpsertWorkflowEdge(WorkflowEdge edge)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO workflow_edges(src_id, dst_id, kind, weight, last_active_day, hour_hist_blob,
                    weekday_ratio, t_valid, t_invalid, t_created, t_expired, updated_at)
                VALUES ($src, $dst, $kind, $w, $day, $hist, $wr, $tv, $ti, $tc, $te, $up)
                ON CONFLICT(src_id, dst_id, kind, t_valid) DO UPDATE SET
                    weight = excluded.weight,
                    last_active_day = excluded.last_active_day,
                    hour_hist_blob = excluded.hour_hist_blob,
                    weekday_ratio = excluded.weekday_ratio,
                    t_invalid = excluded.t_invalid,
                    t_expired = excluded.t_expired,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$src", edge.SrcId);
            cmd.Parameters.AddWithValue("$dst", edge.DstId);
            cmd.Parameters.AddWithValue("$kind", edge.Kind);
            cmd.Parameters.AddWithValue("$w", edge.Weight);
            cmd.Parameters.AddWithValue("$day", edge.LastActiveDay);
            cmd.Parameters.AddWithValue("$hist", edge.HourHistBlob);
            cmd.Parameters.AddWithValue("$wr", edge.WeekdayRatio);
            cmd.Parameters.AddWithValue("$tv", edge.TValid);
            cmd.Parameters.AddWithValue("$ti", (object?)edge.TInvalid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tc", edge.TCreated);
            cmd.Parameters.AddWithValue("$te", (object?)edge.TExpired ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$up", edge.UpdatedAt);
            cmd.ExecuteNonQuery();
        }
    }

    public long? TryGetEntityIdByKey(string canonicalKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalKey)) return null;
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM context_entities WHERE canonical_key = $k LIMIT 1;";
            cmd.Parameters.AddWithValue("$k", TextBounds.Clip(canonicalKey, TextBounds.CanonicalKeyMax));
            var val = cmd.ExecuteScalar();
            return val is null or DBNull ? null : Convert.ToInt64(val);
        }
    }

    public IReadOnlyList<(long DstId, double Weight, int LastActiveDay)> GetActiveWorkflowNeighbors(long srcEntityId, int limit = 10)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            var list = new List<(long, double, int)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT dst_id, weight, last_active_day
                FROM workflow_edges
                WHERE src_id = $src AND t_invalid IS NULL
                ORDER BY weight DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$src", srcEntityId);
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 50));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetInt64(0), r.GetDouble(1), r.GetInt32(2)));
            return list;
        }
    }

    public void RecordFriction(FrictionEvent ev)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO friction_events(ts, kind, entity_id, episode_id, discard_reason, propensity, features_blob)
                VALUES ($ts, $kind, $eid, $epid, $reason, $prop, $feat);
                """;
            cmd.Parameters.AddWithValue("$ts", ev.Ts);
            cmd.Parameters.AddWithValue("$kind", ev.Kind);
            cmd.Parameters.AddWithValue("$eid", (object?)ev.EntityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$epid", (object?)ev.EpisodeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$reason", (object?)ev.DiscardReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$prop", (object?)ev.Propensity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$feat", (object?)ev.FeaturesBlob ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public bool UpsertIaOverride(IaOverrideRule rule)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ia_overrides(primitive, target_key, value_json, rev, deleted, updated_at)
                VALUES ($p, $k, $v, $rev, $del, $up)
                ON CONFLICT(primitive, target_key) DO UPDATE SET
                    value_json = excluded.value_json,
                    rev = excluded.rev,
                    deleted = excluded.deleted,
                    updated_at = excluded.updated_at
                WHERE excluded.rev > ia_overrides.rev
                   OR (excluded.rev = ia_overrides.rev AND excluded.deleted > ia_overrides.deleted)
                   OR (excluded.rev = ia_overrides.rev AND excluded.deleted = ia_overrides.deleted AND excluded.updated_at >= ia_overrides.updated_at);
                """;
            cmd.Parameters.AddWithValue("$p", rule.Primitive);
            cmd.Parameters.AddWithValue("$k", TextBounds.Clip(rule.TargetKey, TextBounds.CanonicalKeyMax));
            cmd.Parameters.AddWithValue("$v", TextBounds.Clip(rule.ValueJson, TextBounds.IaValueJsonMax));
            cmd.Parameters.AddWithValue("$rev", rule.Rev);
            cmd.Parameters.AddWithValue("$del", rule.Deleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$up", rule.UpdatedAt);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public IReadOnlyList<IaOverrideRule> GetIaOverrides(bool includeDeleted = false)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            var list = new List<IaOverrideRule>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = includeDeleted
                ? "SELECT primitive, target_key, value_json, rev, deleted, updated_at FROM ia_overrides;"
                : "SELECT primitive, target_key, value_json, rev, deleted, updated_at FROM ia_overrides WHERE deleted = 0;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new IaOverrideRule(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4) != 0, r.GetInt64(5)));
            return list;
        }
    }

    public IReadOnlyList<FeedEntry> GetRecentFeed(int limit = 200)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            var list = new List<FeedEntry>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT e.id, e.last_seen, e.kind,
                       COALESCE((SELECT source FROM semantic_snapshots s WHERE s.entity_id = e.id ORDER BY s.ts DESC LIMIT 1), 'meta'),
                       e.title, e.canonical_key,
                       COALESCE((SELECT anchors FROM semantic_snapshots s WHERE s.entity_id = e.id ORDER BY s.ts DESC LIMIT 1), '')
                FROM context_entities e
                ORDER BY e.last_seen DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new FeedEntry(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)));
            return list;
        }
    }

    public IReadOnlyList<(long EntityId, string Title, string CanonicalKey, double Bm25)> SearchFts(string query, int limit = 50)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            var list = new List<(long, string, string, double)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                WITH ranked AS MATERIALIZED (
                    SELECT s.entity_id, e.title, e.canonical_key, bm25(snapshots_fts) AS score
                    FROM snapshots_fts
                    JOIN semantic_snapshots s ON s.id = snapshots_fts.rowid
                    JOIN context_entities e ON e.id = s.entity_id
                    WHERE snapshots_fts MATCH $q
                )
                SELECT entity_id, title, canonical_key, MIN(score) AS best_score
                FROM ranked
                GROUP BY entity_id
                ORDER BY best_score ASC
                LIMIT $lim;
                """;
            var safeQuery = SanitizeFtsQuery(query);
            if (safeQuery is null) return list;
            cmd.Parameters.AddWithValue("$q", safeQuery);
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetDouble(3)));
            return list;
        }
    }

    internal static string? SanitizeFtsQuery(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var span = raw.Length > 512 ? raw.AsSpan(0, 512) : raw.AsSpan();
        var tokens = new List<string>(16);
        var start = -1;
        for (var i = 0; i <= span.Length && tokens.Count < 16; i++)
        {
            var isWord = i < span.Length && (char.IsLetterOrDigit(span[i]) || span[i] == '_');
            if (isWord && start < 0) start = i;
            else if (!isWord && start >= 0)
            {
                var len = Math.Min(64, i - start);
                var tok = span.Slice(start, len).ToString().ToLowerInvariant();
                if (tok.Length >= 1 && tok != "and" && tok != "or" && tok != "not" && tok != "near")
                    tokens.Add($"\"{tok}\"");
                start = -1;
            }
        }
        return tokens.Count == 0 ? null : string.Join(" OR ", tokens.Distinct(StringComparer.Ordinal));
    }

    public void SaveModelState(string name, int version, byte[] blob)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Model name required.", nameof(name));
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO model_state(name, version, blob, updated_at)
                VALUES ($name, $ver, $blob, $ts)
                ON CONFLICT(name) DO UPDATE SET
                    version = excluded.version,
                    blob = excluded.blob,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$ver", version);
            cmd.Parameters.AddWithValue("$blob", blob);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public (int Version, byte[] Blob)? LoadModelState(string name)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT version, blob FROM model_state WHERE name = $name LIMIT 1;";
            cmd.Parameters.AddWithValue("$name", name);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return (r.GetInt32(0), (byte[])r.GetValue(1));
        }
    }

    public int DeleteEntity(long entityId)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var tx = conn.BeginTransaction(deferred: false);
            // Delete child semantic_snapshots explicitly inside the tx so trg_snapshots_ad always fires cleanly
            // (never rely on ON DELETE CASCADE firing FTS5 triggers).
            using (var delSnaps = conn.CreateCommand())
            {
                delSnaps.Transaction = tx;
                delSnaps.CommandText = "DELETE FROM semantic_snapshots WHERE entity_id = $id;";
                delSnaps.Parameters.AddWithValue("$id", entityId);
                delSnaps.ExecuteNonQuery();
            }
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM context_entities WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", entityId);
            var n = cmd.ExecuteNonQuery();
            tx.Commit();
            return n;
        }
    }

    public int DeleteEntityByKey(string canonicalKey)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            using var tx = conn.BeginTransaction(deferred: false);
            using (var delSnaps = conn.CreateCommand())
            {
                delSnaps.Transaction = tx;
                delSnaps.CommandText = "DELETE FROM semantic_snapshots WHERE entity_id IN (SELECT id FROM context_entities WHERE canonical_key = $k);";
                delSnaps.Parameters.AddWithValue("$k", canonicalKey);
                delSnaps.ExecuteNonQuery();
            }
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM context_entities WHERE canonical_key = $k;";
            cmd.Parameters.AddWithValue("$k", canonicalKey);
            var n = cmd.ExecuteNonQuery();
            tx.Commit();
            return n;
        }
    }

    /// <summary>
    /// Prunes entities beyond cap and expired snapshots/events, then runs incremental_vacuum.
    /// </summary>
    public int Compact(int maxEntities = TextBounds.MaxActiveEntities, int vacuumPages = 128)
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            var removed = 0;
            using (var tx = conn.BeginTransaction(deferred: false))
            {
                using (var delSnaps = conn.CreateCommand())
                {
                    delSnaps.Transaction = tx;
                    delSnaps.CommandText = """
                        DELETE FROM semantic_snapshots
                        WHERE entity_id NOT IN (
                            SELECT id FROM context_entities ORDER BY last_seen DESC LIMIT $cap
                        );
                        """;
                    delSnaps.Parameters.AddWithValue("$cap", maxEntities);
                    delSnaps.ExecuteNonQuery();
                }
                using (var prune = conn.CreateCommand())
                {
                    prune.Transaction = tx;
                    prune.CommandText = """
                        DELETE FROM context_entities
                        WHERE id NOT IN (
                            SELECT id FROM context_entities ORDER BY last_seen DESC LIMIT $cap
                        );
                        """;
                    prune.Parameters.AddWithValue("$cap", maxEntities);
                    removed = prune.ExecuteNonQuery();
                }
                // Also prune expired friction_events (> 30 d) and stale workflow_edges (> 90 d) (F-C13).
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using (var pruneFr = conn.CreateCommand())
                {
                    pruneFr.Transaction = tx;
                    pruneFr.CommandText = "DELETE FROM friction_events WHERE ts < $cut;";
                    pruneFr.Parameters.AddWithValue("$cut", now - 30L * 86400L);
                    pruneFr.ExecuteNonQuery();
                }
                using (var pruneEd = conn.CreateCommand())
                {
                    pruneEd.Transaction = tx;
                    pruneEd.CommandText = "DELETE FROM workflow_edges WHERE t_invalid IS NOT NULL AND t_invalid < $cut;";
                    pruneEd.Parameters.AddWithValue("$cut", now - 90L * 86400L);
                    pruneEd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            ExecuteNonQuery(conn, $"PRAGMA incremental_vacuum({Math.Max(1, vacuumPages)});");
            ExecuteNonQuery(conn, "PRAGMA wal_checkpoint(PASSIVE);");
            return removed;
        }
    }

    public void VerifyFtsIntegrity()
    {
        lock (_gate)
        {
            var conn = RequireOpen();
            ExecuteNonQuery(conn, "INSERT INTO snapshots_fts(snapshots_fts) VALUES('integrity-check');");
        }
    }

    public long EntityCount()
    {
        lock (_gate) return ExecuteScalarLong(RequireOpen(), "SELECT count(*) FROM context_entities;");
    }

    public long SnapshotCount()
    {
        lock (_gate) return ExecuteScalarLong(RequireOpen(), "SELECT count(*) FROM semantic_snapshots;");
    }

    public long DbSizeBytes()
    {
        long total = 0;
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            if (File.Exists(path)) total += new FileInfo(path).Length;
        return total;
    }

    public void ExecuteRawForTest(string sql)
    {
        lock (_gate) ExecuteNonQuery(RequireOpen(), sql);
    }

    /// <summary>Closes all connections, clears pools, overwrites and deletes DB/WAL/SHM/DEK.</summary>
    public void WipeAllFiles()
    {
        lock (_gate)
        {
            CloseCore();
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm", _dekPath })
            {
                if (!File.Exists(path)) continue;
                ShredFile(path);
            }
        }
    }

    private static void ShredFile(string path)
    {
        try
        {
            var len = new FileInfo(path).Length;
            if (len > 0)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                var buf = new byte[Math.Min(len, 65536)];
                long written = 0;
                while (written < len)
                {
                    var chunk = (int)Math.Min(buf.Length, len - written);
                    fs.Write(buf, 0, chunk);
                    written += chunk;
                }
                fs.Flush(true);
            }
        }
        catch { /* Best effort overwrite before unlink. */ }
        File.Delete(path);
    }

    private void CloseCore()
    {
        if (_conn is null) return;
        try { _conn.Close(); } catch { }
        try { _conn.Dispose(); } catch { }
        _conn = null;
        SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CloseCore();
        }
    }

    private SqliteConnection RequireOpen() =>
        _conn ?? throw new InvalidOperationException("ContextDb is not open.");

    private static void EnsureSchema(SqliteConnection conn)
    {
        const string ddl = """
            CREATE TABLE IF NOT EXISTS schema_meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS context_entities (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                kind          TEXT NOT NULL CHECK (kind IN ('url','app','file','repo','workspace','task')),
                canonical_key TEXT NOT NULL UNIQUE CHECK (length(canonical_key) <= 512),
                title         TEXT NOT NULL CHECK (length(title) <= 512),
                domain_or_exe TEXT NOT NULL CHECK (length(domain_or_exe) <= 256),
                opener_type   TEXT NOT NULL DEFAULT 'unknown',
                tokens_json   TEXT NOT NULL DEFAULT '[]' CHECK (length(tokens_json) <= 4096),
                decay_weight  REAL NOT NULL DEFAULT 1.0,
                last_seen     INTEGER NOT NULL,
                embedding     BLOB NULL
            );
            CREATE INDEX IF NOT EXISTS idx_entities_last_seen ON context_entities(last_seen);

            CREATE TABLE IF NOT EXISTS semantic_snapshots (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                entity_id    INTEGER NOT NULL REFERENCES context_entities(id) ON DELETE CASCADE,
                ts           INTEGER NOT NULL,
                source       TEXT NOT NULL CHECK (source IN ('dom','uia','ide','git','pdf','agent')),
                anchors      TEXT NOT NULL CHECK (length(anchors) <= 300),
                excerpt      TEXT NOT NULL CHECK (length(excerpt) <= 1800),
                keywords_csv TEXT NOT NULL CHECK (length(keywords_csv) <= 512),
                project_hint TEXT NULL CHECK (project_hint IS NULL OR length(project_hint) <= 256),
                prefix_ctx   TEXT NOT NULL CHECK (length(prefix_ctx) <= 512)
            );
            CREATE INDEX IF NOT EXISTS idx_snapshots_entity_ts ON semantic_snapshots(entity_id, ts DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS snapshots_fts USING fts5(
                prefix_ctx, anchors, excerpt, keywords_csv,
                content='semantic_snapshots', content_rowid='id',
                tokenize='porter unicode61'
            );

            CREATE TRIGGER IF NOT EXISTS trg_snapshots_ai AFTER INSERT ON semantic_snapshots BEGIN
                INSERT INTO snapshots_fts(rowid, prefix_ctx, anchors, excerpt, keywords_csv)
                VALUES (new.id, new.prefix_ctx, new.anchors, new.excerpt, new.keywords_csv);
            END;
            CREATE TRIGGER IF NOT EXISTS trg_snapshots_ad AFTER DELETE ON semantic_snapshots BEGIN
                INSERT INTO snapshots_fts(snapshots_fts, rowid, prefix_ctx, anchors, excerpt, keywords_csv)
                VALUES ('delete', old.id, old.prefix_ctx, old.anchors, old.excerpt, old.keywords_csv);
            END;
            CREATE TRIGGER IF NOT EXISTS trg_snapshots_au AFTER UPDATE ON semantic_snapshots BEGIN
                INSERT INTO snapshots_fts(snapshots_fts, rowid, prefix_ctx, anchors, excerpt, keywords_csv)
                VALUES ('delete', old.id, old.prefix_ctx, old.anchors, old.excerpt, old.keywords_csv);
                INSERT INTO snapshots_fts(rowid, prefix_ctx, anchors, excerpt, keywords_csv)
                VALUES (new.id, new.prefix_ctx, new.anchors, new.excerpt, new.keywords_csv);
            END;
            -- Child semantic_snapshots are always deleted explicitly before context_entities (never double-delete via CASCADE).
            DROP TRIGGER IF EXISTS trg_entities_bd_fts;

            CREATE TABLE IF NOT EXISTS episodes (
                id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                started_at          INTEGER NOT NULL,
                ended_at            INTEGER NULL,
                boundary_src        TEXT NOT NULL CHECK (boundary_src IN ('afk','bocpd','focus','workspace')),
                continued_from_id   INTEGER NULL REFERENCES episodes(id) ON DELETE SET NULL,
                explicit_task_label TEXT NULL CHECK (explicit_task_label IS NULL OR length(explicit_task_label) <= 256),
                micro_switches_json TEXT NOT NULL DEFAULT '[]' CHECK (length(micro_switches_json) <= 4096),
                tokens_json         TEXT NOT NULL DEFAULT '[]' CHECK (length(tokens_json) <= 4096),
                entity_ids_json     TEXT NOT NULL DEFAULT '[]' CHECK (length(entity_ids_json) <= 4096),
                transition_seq_json TEXT NOT NULL DEFAULT '[]' CHECK (length(transition_seq_json) <= 8192),
                receipt             TEXT NOT NULL DEFAULT '' CHECK (length(receipt) <= 1024)
            );

            CREATE TABLE IF NOT EXISTS workflow_edges (
                src_id          INTEGER NOT NULL REFERENCES context_entities(id) ON DELETE CASCADE,
                dst_id          INTEGER NOT NULL REFERENCES context_entities(id) ON DELETE CASCADE,
                kind            TEXT NOT NULL CHECK (kind IN ('co_occur','transition','task_member')),
                weight          REAL NOT NULL,
                last_active_day INTEGER NOT NULL,
                hour_hist_blob  BLOB NOT NULL,
                weekday_ratio   REAL NOT NULL DEFAULT 0.5,
                t_valid         INTEGER NOT NULL,
                t_invalid       INTEGER NULL,
                t_created       INTEGER NOT NULL,
                t_expired       INTEGER NULL,
                updated_at      INTEGER NOT NULL,
                PRIMARY KEY (src_id, dst_id, kind, t_valid)
            );
            CREATE INDEX IF NOT EXISTS idx_edges_src_weight ON workflow_edges(src_id, weight DESC) WHERE t_invalid IS NULL;

            CREATE TABLE IF NOT EXISTS friction_events (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                ts             INTEGER NOT NULL,
                kind           TEXT NOT NULL CHECK (kind IN (
                    'tab_thrash','reload_after_sleep','distraction_hit',
                    'suggest_accept','suggest_dismiss','focus_override',
                    'regimen_relax','friction_pause_resume'
                )),
                entity_id      INTEGER NULL REFERENCES context_entities(id) ON DELETE SET NULL,
                episode_id     INTEGER NULL REFERENCES episodes(id) ON DELETE SET NULL,
                discard_reason TEXT NULL,
                propensity     REAL NULL,
                features_blob  BLOB NULL
            );
            CREATE INDEX IF NOT EXISTS idx_friction_ts ON friction_events(ts DESC);

            CREATE TABLE IF NOT EXISTS ia_overrides (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                primitive  TEXT NOT NULL CHECK (primitive IN ('partition','hierarchy','order','vocabulary')),
                target_key TEXT NOT NULL CHECK (length(target_key) <= 512),
                value_json TEXT NOT NULL CHECK (length(value_json) <= 4096),
                rev        INTEGER NOT NULL DEFAULT 1,
                deleted    INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL,
                UNIQUE(primitive, target_key)
            );

            CREATE TABLE IF NOT EXISTS model_state (
                name       TEXT PRIMARY KEY,
                version    INTEGER NOT NULL,
                blob       BLOB NOT NULL,
                updated_at INTEGER NOT NULL
            );

            INSERT OR REPLACE INTO schema_meta(key, value) VALUES('schema_version', '1');
            """;
        ExecuteNonQuery(conn, ddl);
    }

    private static string EnsureDbInstanceId(SqliteConnection conn)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM schema_meta WHERE key = 'db_instance_id' LIMIT 1;";
            if (cmd.ExecuteScalar() is string existing && existing.Length >= 8)
                return existing;
        }
        var fresh = Guid.NewGuid().ToString("N");
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = "INSERT OR REPLACE INTO schema_meta(key, value) VALUES('db_instance_id', $id);";
            ins.Parameters.AddWithValue("$id", fresh);
            ins.ExecuteNonQuery();
        }
        return fresh;
    }

    internal static byte[] LoadOrCreateDek(string dekPath, byte[] entropy)
    {
        if (File.Exists(dekPath))
        {
            var wrapped = File.ReadAllBytes(dekPath);
            var raw = ProtectedData.Unprotect(wrapped, entropy, DataProtectionScope.CurrentUser);
            if (raw.Length != DekLengthBytes)
                throw new CryptographicException("Unwrapped DEK has invalid length.");
            return raw;
        }
        var dek = new byte[DekLengthBytes];
        RandomNumberGenerator.Fill(dek);
        SaveDek(dekPath, dek, entropy);
        return dek;
    }

    private static void SaveDek(string dekPath, ReadOnlySpan<byte> rawDek, byte[] entropy)
    {
        var copy = rawDek.ToArray();
        try
        {
            var wrapped = ProtectedData.Protect(copy, entropy, DataProtectionScope.CurrentUser);
            var tmp = dekPath + ".tmp";
            File.WriteAllBytes(tmp, wrapped);
            RestrictFileToCurrentUser(tmp);
            File.Move(tmp, dekPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    private static void RestrictFileToCurrentUser(string path)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user is null) return;
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(sec);
        }
        catch { /* Non-fatal on restricted FS. */ }
    }

    internal static bool IsVersionAtLeast(string actual, string minimum)
    {
        if (!Version.TryParse(actual.Split('-')[0], out var a)) return false;
        if (!Version.TryParse(minimum, out var m)) return false;
        return a >= m;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long ExecuteScalarLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string ExecuteScalarString(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }
}
