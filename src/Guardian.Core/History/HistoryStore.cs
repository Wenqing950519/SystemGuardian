using System.Globalization;
using Guardian.Core.Model;

namespace Guardian.Core.History;

/// <summary>
/// 以 Windows 內建 SQLite 實作的歷史儲存層。背景程式以讀寫模式開啟，儀表板以唯讀模式同時讀取（WAL）。
/// 所有時間皆為 Unix 毫秒（UTC）。
/// </summary>
/// <remarks>
/// 分鐘資料的寫入語意是「取代」：同一分鐘、同一指標再次寫入時，新值取代舊值並重算彙總，不會重複累計；
/// 該次未帶入的指標保留原值。含 NaN／無限大或 Samples ≤ 0 的點整筆略過。
/// 讀取的時間範圍為 [from, to)，包含 from 所在的區間。
/// </remarks>
public sealed class HistoryStore : IHistoryStore
{
    internal const int SchemaVersion = 1;
    private const long ApplicationId = 0x47554152; // "GUAR"
    private const long Minute = 60_000, Hour = 60 * Minute, Day = 24 * Hour;
    private const long EventKeep = 180 * Day;
    private const int EventCap = 5000, SessionCap = 10000;
    private const int PointBatch = 2000, RowBatch = 500;
    private const int WriterTimeoutMs = 3000, ReaderTimeoutMs = 2000;
    private const int CorruptFilesKept = 2;
    private const long WalLimit = 4 * 1024 * 1024;
    // 時鐘一次前進超過一天時，先觀察半小時再清理：開機時的錯誤時鐘不該清掉整份歷史。
    private const long SuspiciousJump = Day, PruneHold = 30 * Minute;

    /// <summary>
    /// 彙總層。Mark 記錄「早於此時間的資料曾被清除」，之後的區間才保證完整。
    /// </summary>
    private sealed class Tier(string table, long span, long keep, string? mark)
    {
        public long Span { get; } = span;
        public long Keep { get; } = keep;
        public string? Mark { get; } = mark;
        public string Get { get; } = $"SELECT avg, hot, n FROM {table} WHERE t = ?1 AND metric = ?2";
        public string Put { get; } = $"INSERT OR REPLACE INTO {table}(t, metric, avg, hi, lo, hot, n) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)";
        // 來源列已被清除而無法重算時使用：扣掉同一分鐘的舊值再併入新值。極值無法扣除，因此只會放寬。
        public string Fold { get; } = $"""
            INSERT INTO {table}(t, metric, avg, hi, lo, hot, n) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)
            ON CONFLICT(t, metric) DO UPDATE SET
              avg = max(min(lo, excluded.lo), min(max(hi, excluded.hi), (avg * n - ?8 * ?10 + excluded.avg * excluded.n) / (max(n - ?10, 0) + excluded.n))),
              hi = max(hi, excluded.hi), lo = min(lo, excluded.lo),
              hot = max(hot - ?9, 0) + excluded.hot, n = max(n - ?10, 0) + excluded.n
            """;
        public string RebuildFrom(string source) => $"""
            INSERT OR REPLACE INTO {table}(t, metric, avg, hi, lo, hot, n)
            SELECT ?1, metric, sum(avg * n) / sum(n), max(hi), min(lo), sum(hot), sum(n) FROM {source} WHERE t >= ?1 AND t < ?2 GROUP BY metric
            """;
        public string Series { get; } = $"SELECT t, avg, hi, lo, hot, n FROM {table} WHERE t >= ?1 AND t < ?2 AND metric = ?3 ORDER BY t";
        public string Scan { get; } = $"SELECT metric, t, avg, hi, lo, hot, n FROM {table} WHERE t >= ?1 AND t < ?2";
        public string LastBefore { get; } = $"SELECT max(t) FROM {table} WHERE t < ?1";
        // 以完整的分鐘為單位刪除最舊的一段，讓主索引前端的頁面整頁釋放。
        public string Prune { get; } = $"DELETE FROM {table} WHERE t < min(?1, coalesce((SELECT t + 1 FROM {table} ORDER BY t LIMIT 1 OFFSET {PointBatch}), ?1))";
    }

    private static readonly Tier M1 = new("m1", Minute, 48 * Hour, "pruned_m1");
    private static readonly Tier M10 = new("m10", 10 * Minute, 9 * Day, "pruned_m10");
    private static readonly Tier M60 = new("m60", Hour, 400 * Day, null);
    private static readonly Tier[] Tiers = [M1, M10, M60];
    private static readonly string RebuildM10 = M10.RebuildFrom("m1"), RebuildM60 = M60.RebuildFrom("m10");

    // 主鍵以時間為先：每分鐘只會動到各表最後一兩頁；若以指標為先，每分鐘要改寫約 90 頁。
    private static readonly string[] Schema =
    [
        "CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value INTEGER NOT NULL) WITHOUT ROWID",
        "CREATE TABLE IF NOT EXISTS m1(t INTEGER NOT NULL, metric INTEGER NOT NULL, avg REAL NOT NULL, hi REAL NOT NULL, lo REAL NOT NULL, hot REAL NOT NULL, n INTEGER NOT NULL, PRIMARY KEY(t, metric)) WITHOUT ROWID",
        "CREATE TABLE IF NOT EXISTS m10(t INTEGER NOT NULL, metric INTEGER NOT NULL, avg REAL NOT NULL, hi REAL NOT NULL, lo REAL NOT NULL, hot REAL NOT NULL, n INTEGER NOT NULL, PRIMARY KEY(t, metric)) WITHOUT ROWID",
        "CREATE TABLE IF NOT EXISTS m60(t INTEGER NOT NULL, metric INTEGER NOT NULL, avg REAL NOT NULL, hi REAL NOT NULL, lo REAL NOT NULL, hot REAL NOT NULL, n INTEGER NOT NULL, PRIMARY KEY(t, metric)) WITHOUT ROWID",
        """
        CREATE TABLE IF NOT EXISTS events(
          id INTEGER PRIMARY KEY AUTOINCREMENT, component TEXT NOT NULL, component_name TEXT NOT NULL, level INTEGER NOT NULL, kind INTEGER NOT NULL,
          rule TEXT NOT NULL, title TEXT NOT NULL, detail TEXT NOT NULL, advice TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER,
          interrupted INTEGER NOT NULL, peak_temp REAL, avg_temp REAL, updated_ms INTEGER NOT NULL)
        """,
        "CREATE INDEX IF NOT EXISTS events_time ON events(start_ms, id, end_ms)",
        """
        CREATE TABLE IF NOT EXISTS event_processes(
          event_id INTEGER NOT NULL REFERENCES events(id) ON DELETE CASCADE, seq INTEGER NOT NULL, name TEXT NOT NULL, pid INTEGER NOT NULL, path TEXT, parents TEXT,
          instances INTEGER NOT NULL, cpu_avg REAL NOT NULL, cpu_peak REAL NOT NULL, gpu_avg REAL NOT NULL, gpu_peak REAL NOT NULL, vram_mb REAL NOT NULL, ram_mb REAL NOT NULL,
          io_mbs REAL NOT NULL, first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL, ended INTEGER NOT NULL, PRIMARY KEY(event_id, seq)) WITHOUT ROWID
        """,
        """
        CREATE TABLE IF NOT EXISTS sessions(
          id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, pid INTEGER NOT NULL, path TEXT, parents TEXT, start_ms INTEGER NOT NULL, last_seen INTEGER NOT NULL,
          ended INTEGER NOT NULL, cpu_avg REAL NOT NULL, cpu_peak REAL NOT NULL, gpu_avg REAL NOT NULL, gpu_peak REAL NOT NULL, vram_mb REAL NOT NULL, ram_mb REAL NOT NULL,
          cpu_temp REAL, gpu_temp REAL, samples INTEGER NOT NULL DEFAULT 0)
        """,
        "CREATE INDEX IF NOT EXISTS sessions_time ON sessions(start_ms, id, last_seen, ended)",
    ];

    private const string MetaPut = "INSERT INTO meta(key, value) VALUES(?1, ?2) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
    private const string MetaGet = "SELECT value FROM meta WHERE key = ?1";
    private const string LastMinute = "last_minute", LastPrune = "last_prune", PruneAfter = "prune_after";

    private const string EventColumns = "component, component_name, level, kind, rule, title, detail, advice, start_ms, end_ms, interrupted, peak_temp, avg_temp";
    private const string EventInsert = $"INSERT INTO events(id, {EventColumns}, updated_ms) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15)";
    private const string EventUpsert = EventInsert + """
         ON CONFLICT(id) DO UPDATE SET component = excluded.component, component_name = excluded.component_name, level = excluded.level, kind = excluded.kind,
          rule = excluded.rule, title = excluded.title, detail = excluded.detail, advice = excluded.advice, start_ms = excluded.start_ms, end_ms = excluded.end_ms,
          interrupted = excluded.interrupted, peak_temp = excluded.peak_temp, avg_temp = excluded.avg_temp, updated_ms = excluded.updated_ms
        """;
    private const string EventSelect = $"SELECT id, {EventColumns} FROM events WHERE start_ms <= ?2 AND (end_ms IS NULL OR end_ms >= ?1) AND level >= ?4 ORDER BY start_ms DESC, id DESC LIMIT ?3";
    private const string ProcessColumns = "name, pid, path, parents, instances, cpu_avg, cpu_peak, gpu_avg, gpu_peak, vram_mb, ram_mb, io_mbs, first_seen, last_seen, ended";
    private const string ProcessDelete = "DELETE FROM event_processes WHERE event_id = ?1";
    private const string ProcessInsert = $"INSERT INTO event_processes({ProcessColumns}, event_id, seq) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17)";
    private const string ProcessSelect = $"SELECT {ProcessColumns} FROM event_processes WHERE event_id = ?1 ORDER BY seq";
    private const string SessionColumns = "name, pid, path, parents, start_ms, last_seen, ended, cpu_avg, cpu_peak, gpu_avg, gpu_peak, vram_mb, ram_mb, cpu_temp, gpu_temp";
    private const string SessionUpsert = $"""
        INSERT INTO sessions(id, {SessionColumns}, samples) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17)
        ON CONFLICT(id) DO UPDATE SET name = excluded.name, pid = excluded.pid, path = excluded.path, parents = excluded.parents, start_ms = excluded.start_ms,
          last_seen = excluded.last_seen, ended = excluded.ended, cpu_avg = excluded.cpu_avg, cpu_peak = excluded.cpu_peak, gpu_avg = excluded.gpu_avg,
          gpu_peak = excluded.gpu_peak, vram_mb = excluded.vram_mb, ram_mb = excluded.ram_mb, cpu_temp = excluded.cpu_temp, gpu_temp = excluded.gpu_temp,
          samples = excluded.samples
        """;
    private const string SessionFind = $"SELECT id, {SessionColumns}, samples FROM sessions WHERE start_ms = ?1 AND pid = ?2 ORDER BY id DESC LIMIT 1";
    private const string SessionSelect = $"SELECT id, {SessionColumns} FROM sessions WHERE start_ms <= ?2 AND (ended = 0 OR last_seen >= ?1) AND (?4 IS NULL OR instr(lower(name), lower(?4)) > 0 OR instr(lower(path), lower(?4)) > 0) ORDER BY start_ms DESC, id DESC LIMIT ?3";

    // 進行中的事件與程序永遠不清除，否則後續更新會失去對象。
    private const string EventExpire = "DELETE FROM events WHERE id IN (SELECT id FROM events WHERE start_ms < ?1 AND end_ms < ?1 ORDER BY start_ms LIMIT ?2)";
    private const string EventTrim = "DELETE FROM events WHERE id IN (SELECT id FROM events WHERE end_ms IS NOT NULL ORDER BY start_ms LIMIT min(?2, max(0, (SELECT count(*) FROM events) - ?1)))";
    private const string SessionExpire = "DELETE FROM sessions WHERE id IN (SELECT id FROM sessions WHERE start_ms < ?1 AND last_seen < ?1 AND ended <> 0 ORDER BY start_ms LIMIT ?2)";
    private const string SessionTrim = "DELETE FROM sessions WHERE id IN (SELECT id FROM sessions WHERE ended <> 0 ORDER BY start_ms LIMIT min(?2, max(0, (SELECT count(*) FROM sessions) - ?1)))";

    private readonly Lock _gate = new();
    private readonly SqliteConnection _db;
    private readonly string _path;
    private readonly bool _readOnly;

    private HistoryStore(SqliteConnection db, string path, bool readOnly) { _db = db; _path = path; _readOnly = readOnly; }

    /// <summary>測試與量測用；使用時不得與其他執行緒並行。</summary>
    internal SqliteConnection Connection => _db;

    /// <summary>
    /// 開啟歷史資料庫。讀寫模式會視需要建立檔案；檔案損毀時改名保留並重新開始。
    /// 唯讀模式不建立也不修復任何檔案，資料庫不存在或尚未初始化時擲出 <see cref="HistoryException"/>。
    /// </summary>
    public static HistoryStore Open(string path, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        if (readOnly) return OpenReader(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try { return OpenWriter(path); }
            catch (HistoryException e) when (e.Kind == HistoryErrorKind.Corrupt) { Quarantine(path); }
            return OpenWriter(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new HistoryException(HistoryErrorKind.Io, $"無法準備歷史資料庫檔案：{e.Message}", 0, e); }
    }

    private static HistoryStore OpenReader(string path)
    {
        if (!File.Exists(path)) throw new HistoryException(HistoryErrorKind.NotFound, "尚未建立歷史資料庫");
        var db = SqliteConnection.Open(path, readOnly: true, ReaderTimeoutMs);
        try
        {
            db.CheckpointOnClose = false;
            Configure(db);
            if (CheckVersion(db) == 0) throw new HistoryException(HistoryErrorKind.NotReady, "歷史資料庫尚未完成初始化");
            return new HistoryStore(db, path, true);
        }
        catch { db.Dispose(); throw; }
    }

    private static HistoryStore OpenWriter(string path)
    {
        var db = SqliteConnection.Open(path, readOnly: false, WriterTimeoutMs);
        try
        {
            // 驗證通過之前不合併 WAL，損毀時才能原樣保留現場。
            db.CheckpointOnClose = false;
            Configure(db);
            var version = CheckVersion(db);
            if (version != 0)
            {
                var check = db.Query("PRAGMA quick_check(1)");
                if (check != "ok") throw new HistoryException(HistoryErrorKind.Corrupt, $"歷史資料庫完整性檢查失敗：{check}", 11);
            }
            else
            {
                db.Execute("PRAGMA page_size = 4096");
                db.Execute("PRAGMA auto_vacuum = INCREMENTAL");
            }
            db.Execute("PRAGMA journal_mode = WAL");
            db.Execute("PRAGMA synchronous = NORMAL");
            db.Execute("PRAGMA wal_autocheckpoint = 256");
            db.Execute("PRAGMA journal_size_limit = 1048576");
            db.Execute("PRAGMA foreign_keys = ON");
            if (version == 0 && db.Scalar("PRAGMA auto_vacuum") != 2) db.Execute("VACUUM");
            if (version == 0 || db.Scalar("SELECT count(*) FROM sqlite_master WHERE name IN ('meta', 'm1', 'm10', 'm60', 'events', 'events_time', 'event_processes', 'sessions', 'sessions_time')") != Schema.Length)
            {
                using var tx = new Transaction(db, write: true);
                foreach (var sql in Schema) db.Execute(sql);
                db.Execute($"PRAGMA application_id = {ApplicationId}");
                db.Execute($"PRAGMA user_version = {SchemaVersion}");
                tx.Commit();
            }
            // 只附加有預設值的欄位，舊版程式仍能讀寫，因此不需提高結構版本。
            if (db.Scalar("SELECT count(*) FROM pragma_table_info('sessions') WHERE name = 'samples'") == 0) db.Execute("ALTER TABLE sessions ADD COLUMN samples INTEGER NOT NULL DEFAULT 0");
            db.CheckpointOnClose = true;
            return new HistoryStore(db, path, false);
        }
        catch { db.Dispose(); throw; }
    }

    private static void Configure(SqliteConnection db)
    {
        db.Execute("PRAGMA cache_size = -512");
        db.Execute("PRAGMA mmap_size = 0");
        db.Execute("PRAGMA temp_store = MEMORY");
    }

    /// <summary>回傳結構版本，0 代表全新的空資料庫。無法辨識的檔案一律拒絕，不視為損毀。</summary>
    private static long CheckVersion(SqliteConnection db)
    {
        using var tx = new Transaction(db, write: false);
        var version = db.Scalar("PRAGMA user_version") ?? 0;
        var application = db.Scalar("PRAGMA application_id") ?? 0;
        var objects = db.Scalar("SELECT count(*) FROM sqlite_master") ?? 0;
        tx.Commit();
        if (application != ApplicationId && (application != 0 || version != 0 || objects != 0)) throw new HistoryException(HistoryErrorKind.Incompatible, "指定的檔案是其他程式的資料庫，未做任何更動");
        if (version > SchemaVersion) throw new HistoryException(HistoryErrorKind.Incompatible, $"歷史資料庫由較新版本建立（結構版本 {version}，目前支援 {SchemaVersion}），請更新 System Guardian");
        return version;
    }

    private static void Quarantine(string path)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        var target = $"{path}.corrupt-{stamp}";
        for (var i = 1; File.Exists(target); i++) target = $"{path}.corrupt-{stamp}-{i}";

        // 儀表板或防毒軟體可能短暫占用檔案。
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(path, target); break; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(100); }
        }
        try
        {
            foreach (var suffix in (string[])["-wal", "-shm"])
                if (File.Exists(path + suffix)) File.Move(path + suffix, target + suffix);
        }
        catch (IOException)
        {
            // 舊 WAL 不能留給新資料庫使用；移不走就整組還原，下次再試。
            if (File.Exists(target + "-wal")) File.Move(target + "-wal", path + "-wal");
            File.Move(target, path);
            throw;
        }

        var older = Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt-*")
            .Where(f => !f.EndsWith("-wal", StringComparison.Ordinal) && !f.EndsWith("-shm", StringComparison.Ordinal) && !f.Equals(target, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f, StringComparer.Ordinal).Skip(CorruptFilesKept - 1).ToList();
        foreach (var file in older)
            foreach (var suffix in (string[])["", "-wal", "-shm"])
                try { File.Delete(file + suffix); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private readonly ref struct Transaction
    {
        private readonly SqliteConnection _db;
        public Transaction(SqliteConnection db, bool write) { _db = db; db.Run(write ? "BEGIN IMMEDIATE" : "BEGIN"); }
        public void Commit() => _db.Run("COMMIT");
        public void Dispose() => _db.Rollback();
    }

    private Transaction Write()
    {
        if (_readOnly) throw new HistoryException(HistoryErrorKind.ReadOnly, "歷史資料庫以唯讀模式開啟，無法寫入");
        return new Transaction(_db, write: true);
    }

    private static long Floor(long time, long span) => time - time % span;
    private static double Finite(double value) => double.IsFinite(value) ? value : 0;
    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    private long? Meta(string key)
    {
        using var q = _db.Use(MetaGet).Bind(1, key);
        return q.Step() ? q.Long(0) : null;
    }
    private void Meta(string key, long value) { using var q = _db.Use(MetaPut).Bind(1, key).Bind(2, value); q.Run(); }

    public void WriteMinute(long minuteStart, IReadOnlyList<(Metric Metric, AggregatePoint Point)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegative(minuteStart);
        var t = Floor(minuteStart, Minute);
        lock (_gate)
        {
            var prune = false;
            using (var tx = Write())
            {
                var previous = Meta(LastMinute);
                long ten = Floor(t, M10.Span), hour = Floor(t, M60.Span);
                // 正常情況從下一層重算，天生不會重複累計；只有時鐘倒退到已清除的區間時才增量合併。
                bool rebuildTen = ten >= (Meta(M1.Mark!) ?? 0), rebuildHour = hour >= (Meta(M10.Mark!) ?? 0), any = false;
                foreach (var (metric, p) in points)
                {
                    if (!float.IsFinite(p.Avg) || !float.IsFinite(p.Max) || !float.IsFinite(p.Min) || !float.IsFinite(p.HotSeconds) || p.Samples <= 0) continue;
                    any = true;
                    (double Avg, double Hot, long N) old = default;
                    if (!rebuildTen || !rebuildHour)
                    {
                        using var q = _db.Use(M1.Get).Bind(1, t).Bind(2, (long)metric);
                        if (q.Step()) old = (q.Double(0), q.Double(1), q.Long(2));
                    }
                    Put(M1.Put, t, metric, p);
                    if (!rebuildTen) Fold(M10, ten, metric, p, old);
                    if (!rebuildHour) Fold(M60, hour, metric, p, old);
                }
                if (any && rebuildTen) Rebuild(RebuildM10, ten, M10.Span);
                if (any && rebuildHour) Rebuild(RebuildM60, hour, M60.Span);

                Meta(LastMinute, t);
                prune = PruneDue(t, previous);
                tx.Commit();
            }
            if (!prune) return;
            // 這一分鐘已寫入；清理遇到忙碌或磁碟已滿時留待下次，不讓呼叫端誤以為資料遺失。
            try { Prune(t); }
            catch (HistoryException e) when (e.Kind is HistoryErrorKind.Locked or HistoryErrorKind.DiskFull) { }
        }
    }

    private void Put(string sql, long t, Metric metric, in AggregatePoint p)
    {
        using var q = Bind(_db.Use(sql), t, metric, p);
        q.Run();
    }

    private void Fold(Tier tier, long bucket, Metric metric, in AggregatePoint p, (double Avg, double Hot, long N) old)
    {
        using var q = Bind(_db.Use(tier.Fold), bucket, metric, p).Bind(8, old.Avg).Bind(9, old.Hot).Bind(10, old.N);
        q.Run();
    }

    private static SqliteStatement Bind(SqliteStatement q, long t, Metric metric, in AggregatePoint p) =>
        q.Bind(1, t).Bind(2, (long)metric).Bind(3, (double)p.Avg).Bind(4, (double)p.Max).Bind(5, (double)p.Min).Bind(6, (double)Math.Max(p.HotSeconds, 0)).Bind(7, p.Samples);

    private void Rebuild(string sql, long bucket, long span) { using var q = _db.Use(sql).Bind(1, bucket).Bind(2, bucket + span); q.Run(); }

    /// <summary>判斷是否該清理，並在同一交易中記下時間，重新啟動也不會提早。</summary>
    private bool PruneDue(long now, long? previous)
    {
        var after = Meta(PruneAfter) ?? 0;
        if (previous is { } last && now - last > SuspiciousJump) Meta(PruneAfter, after = now + PruneHold);
        else if (previous > now && after > now) Meta(PruneAfter, after = now);

        // 時鐘倒退後，未來的「上次清理時間」不可讓清理停擺。
        if (Meta(LastPrune) is not { } pruned || pruned > now) { Meta(LastPrune, now); return false; }
        if (now < after || now - pruned < Hour) return false;
        Meta(LastPrune, now);
        return true;
    }

    /// <summary>每批一個短交易，讓儀表板與磁碟都不會被長時間占用。</summary>
    private void Prune(long now)
    {
        foreach (var tier in Tiers)
        {
            var cutoff = Floor(Math.Max(now - tier.Keep, 0), Hour);
            while (true)
            {
                using var tx = Write();
                long? last;
                using (var q = _db.Use(tier.LastBefore).Bind(1, cutoff)) last = q.Step() && !q.IsNull(0) ? q.Long(0) : null;
                if (last is null) break;
                if (tier.Mark is { } mark) Meta(mark, Math.Max(Meta(mark) ?? 0, Floor(last.Value, Hour) + Hour));
                using (var q = _db.Use(tier.Prune).Bind(1, cutoff)) q.Run();
                tx.Commit();
            }
        }
        Delete(EventExpire, now - EventKeep);
        Delete(EventTrim, EventCap);
        Delete(SessionExpire, now - EventKeep);
        Delete(SessionTrim, SessionCap);

        // 平時留著空頁重複使用；只有大量清除後才逐步把空間還給系統。
        if (_db.Scalar("PRAGMA freelist_count") > 512) _db.Run("PRAGMA incremental_vacuum(256)");
        TruncateLargeWal();
    }

    /// <summary>
    /// 讀取端若不間斷地讀取，自動合併會一直排不到空檔，WAL 便持續變大。
    /// 超過上限時主動等待讀取端讓出並截斷；等不到就留待下次，資料不受影響。
    /// </summary>
    private void TruncateLargeWal()
    {
        var wal = new FileInfo(_path + "-wal");
        if (wal.Exists && wal.Length > WalLimit) _db.Query("PRAGMA wal_checkpoint(TRUNCATE)");
    }

    private void Delete(string sql, long limit)
    {
        int removed;
        do
        {
            using var tx = Write();
            using (var q = _db.Use(sql).Bind(1, limit).Bind(2, RowBatch)) q.Run();
            removed = _db.Changes;
            tx.Commit();
        } while (removed == RowBatch);
    }

    public IReadOnlyList<AggregatePoint> ReadSeries(Metric metric, long from, long to, HistoryRange range)
    {
        var tier = range switch { HistoryRange.HalfHour or HistoryRange.Day => M1, HistoryRange.Week => M10, _ => M60 };
        from = Math.Max(from, 0);
        var result = new List<AggregatePoint>();
        if (to < from) return result;
        lock (_gate)
        {
            using var q = _db.Use(tier.Series).Bind(1, Floor(from, tier.Span)).Bind(2, Math.Max(to, from + 1)).Bind(3, (long)metric);
            while (q.Step()) result.Add(new(q.Long(0), (float)q.Double(1), (float)q.Double(2), (float)q.Double(3), (float)q.Double(4), (int)Math.Min(q.Long(5), int.MaxValue)));
        }
        return result;
    }

    private sealed class Summary { public double Weighted, Max, Min, Hot; public long Samples, MaxTime; }

    /// <summary>只從單一彙總層讀取，因此不會重複計算；選用能完整涵蓋 from 之後資料的最細一層。</summary>
    public IReadOnlyList<MetricSummary> ReadSummaries(IReadOnlyList<Metric> metrics, long from, long to)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var found = new Dictionary<int, Summary?>(metrics.Count);
        foreach (var metric in metrics) found[(int)metric] = null;
        from = Math.Max(from, 0);
        if (to >= from && found.Count > 0)
            lock (_gate)
            {
                using var tx = new Transaction(_db, write: false);
                var tier = from >= (Meta(M1.Mark!) ?? 0) ? M1 : from >= (Meta(M10.Mark!) ?? 0) ? M10 : M60;
                using (var q = _db.Use(tier.Scan).Bind(1, Floor(from, tier.Span)).Bind(2, Math.Max(to, from + 1)))
                    while (q.Step())
                    {
                        var metric = (int)q.Long(0);
                        if (!found.TryGetValue(metric, out var s)) continue;
                        double max = q.Double(3), min = q.Double(4);
                        if (s is null) found[metric] = s = new Summary { Max = double.MinValue, Min = double.MaxValue };
                        if (max > s.Max) { s.Max = max; s.MaxTime = q.Long(1); }
                        s.Min = Math.Min(s.Min, min);
                        var samples = q.Long(6);
                        s.Weighted += q.Double(2) * samples;
                        s.Samples += samples;
                        s.Hot += q.Double(5);
                    }
                tx.Commit();
            }
        return metrics.Select(m => found[(int)m] is { } s
            ? new MetricSummary(m, s.Weighted / s.Samples, s.Max, s.Min, s.Hot, s.Samples, s.MaxTime)
            : new MetricSummary(m, null, null, null, 0, 0, null)).ToList();
    }

    public long OpenEvent(HealthEvent e) => WriteEvent(e, null);

    /// <summary>取代整筆事件與其程序清單。找不到該編號時（例如資料庫損毀重建後）直接補寫，事件不會遺失。</summary>
    public void UpdateEvent(HealthEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Id <= 0) throw new HistoryException(HistoryErrorKind.Other, "事件尚未建立，無法更新");
        WriteEvent(e, e.Id);
    }

    private long WriteEvent(HealthEvent e, long? id)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_gate)
        {
            using var tx = Write();
            using (var q = _db.Use(id is null ? EventInsert : EventUpsert))
            {
                q.Bind(1, id).Bind(2, e.Component).Bind(3, e.ComponentName).Bind(4, (long)e.PeakLevel).Bind(5, (long)e.Kind)
                    .Bind(6, e.RuleId).Bind(7, e.Title).Bind(8, e.Detail).Bind(9, e.Advice).Bind(10, e.Start).Bind(11, e.End)
                    .Bind(12, e.Interrupted ? 1 : 0).Bind(13, Finite(e.PeakTemp)).Bind(14, Finite(e.AvgTemp)).Bind(15, UpdatedAt(e)).Run();
            }
            var key = id ?? _db.LastInsertId;
            if (id is not null) using (var q = _db.Use(ProcessDelete).Bind(1, key)) q.Run();
            for (var i = 0; i < e.Processes.Count; i++)
            {
                var p = e.Processes[i];
                using var q = _db.Use(ProcessInsert);
                q.Bind(1, p.Name).Bind(2, p.Pid).Bind(3, p.Path).Bind(4, p.ParentChain).Bind(5, p.InstanceCount)
                    .Bind(6, Finite(p.CpuAvg)).Bind(7, Finite(p.CpuPeak)).Bind(8, Finite(p.GpuAvg)).Bind(9, Finite(p.GpuPeak))
                    .Bind(10, Finite(p.VramPeakMb)).Bind(11, Finite(p.RamPeakMb)).Bind(12, Finite(p.IoPeakMBs))
                    .Bind(13, p.FirstSeen).Bind(14, p.LastSeen).Bind(15, p.Ended ? 1 : 0).Bind(16, key).Bind(17, i).Run();
            }
            tx.Commit();
            return key;
        }
    }

    /// <summary>
    /// 事件最後更新的時間。以資料本身的時間為準；系統時鐘與資料相差五分鐘內才採用，
    /// 避免加速播放的模擬資料被蓋上真實時間。
    /// </summary>
    private long UpdatedAt(HealthEvent e)
    {
        var known = e.Start;
        foreach (var p in e.Processes) known = Math.Max(known, p.LastSeen);
        var lag = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Math.Max(known, Meta(LastMinute) ?? 0);
        return lag is >= 0 and <= 5 * Minute ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : known;
    }

    /// <summary>與 [from, to] 重疊的事件，新到舊；進行中的事件視為持續到現在。</summary>
    public IReadOnlyList<HealthEvent> ReadEvents(long from, long to, int limit, HealthLevel minimum = HealthLevel.Unavailable)
    {
        var result = new List<HealthEvent>();
        if (limit <= 0) return result;
        lock (_gate)
        {
            using var tx = new Transaction(_db, write: false);
            using (var q = _db.Use(EventSelect).Bind(1, from).Bind(2, to).Bind(3, limit).Bind(4, (long)minimum))
                while (q.Step())
                {
                    var id = q.Long(0);
                    result.Add(new HealthEvent
                    {
                        Id = id, Component = q.Text(1)!, ComponentName = q.Text(2)!, PeakLevel = (HealthLevel)q.Long(3), Kind = (FindingKind)q.Long(4),
                        RuleId = q.Text(5)!, Title = q.Text(6)!, Detail = q.Text(7)!, Advice = q.Text(8)!, Start = q.Long(9), End = q.IsNull(10) ? null : q.Long(10),
                        Interrupted = q.Long(11) != 0, PeakTemp = q.DoubleOrNull(12), AvgTemp = q.DoubleOrNull(13), Processes = ReadProcesses(id),
                    });
                }
            tx.Commit();
        }
        return result;
    }

    private List<EventProcess> ReadProcesses(long eventId)
    {
        var result = new List<EventProcess>();
        using var q = _db.Use(ProcessSelect).Bind(1, eventId);
        while (q.Step())
            result.Add(new EventProcess
            {
                Name = q.Text(0)!, Pid = (uint)q.Long(1), Path = q.Text(2), ParentChain = q.Text(3), InstanceCount = (int)q.Long(4),
                CpuAvg = q.Double(5), CpuPeak = q.Double(6), GpuAvg = q.Double(7), GpuPeak = q.Double(8), VramPeakMb = q.Double(9), RamPeakMb = q.Double(10),
                IoPeakMBs = q.Double(11), FirstSeen = q.Long(12), LastSeen = q.Long(13), Ended = q.Long(14) != 0,
            });
        return result;
    }

    public long SaveSession(ProcessSession s)
    {
        ArgumentNullException.ThrowIfNull(s);
        lock (_gate)
        {
            using var tx = Write();
            using (var q = _db.Use(SessionUpsert))
                q.Bind(1, s.Id == 0 ? null : (long?)s.Id).Bind(2, s.Name).Bind(3, s.Pid).Bind(4, s.Path).Bind(5, s.ParentChain).Bind(6, s.Start).Bind(7, s.LastSeen)
                    .Bind(8, s.Ended ? 1 : 0).Bind(9, Finite(s.CpuAvg)).Bind(10, Finite(s.CpuPeak)).Bind(11, Finite(s.GpuAvg)).Bind(12, Finite(s.GpuPeak))
                    .Bind(13, Finite(s.VramPeakMb)).Bind(14, Finite(s.RamPeakMb)).Bind(15, Finite(s.CpuTempPeak)).Bind(16, Finite(s.GpuTempPeak)).Bind(17, s.Samples).Run();
            var id = s.Id == 0 ? _db.LastInsertId : s.Id;
            tx.Commit();
            return id;
        }
    }

    /// <summary>與 [from, to] 重疊的程序紀錄，新到舊。</summary>
    private static ProcessSession ReadSession(SqliteStatement q) => new()
    {
        Id = q.Long(0), Name = q.Text(1)!, Pid = (uint)q.Long(2), Path = q.Text(3), ParentChain = q.Text(4), Start = q.Long(5), LastSeen = q.Long(6), Ended = q.Long(7) != 0,
        CpuAvg = q.Double(8), CpuPeak = q.Double(9), GpuAvg = q.Double(10), GpuPeak = q.Double(11), VramPeakMb = q.Double(12), RamPeakMb = q.Double(13),
        CpuTempPeak = q.DoubleOrNull(14), GpuTempPeak = q.DoubleOrNull(15),
    };

    public ProcessSession? FindSession(uint pid, long start)
    {
        lock (_gate)
        {
            using var q = _db.Use(SessionFind).Bind(1, start).Bind(2, pid);
            return q.Step() ? ReadSession(q) with { Samples = (int)q.Long(16) } : null;
        }
    }

    public IReadOnlyList<ProcessSession> ReadSessions(long from, long to, int limit, string? search = null)
    {
        var result = new List<ProcessSession>();
        if (limit <= 0) return result;
        lock (_gate)
        {
            using var q = _db.Use(SessionSelect).Bind(1, from).Bind(2, to).Bind(3, limit).Bind(4, string.IsNullOrWhiteSpace(search) ? null : search.Trim());
            while (q.Step()) result.Add(ReadSession(q));
        }
        return result;
    }

    public void RecoverInterrupted()
    {
        lock (_gate)
        {
            using var tx = Write();
            // 採用「最後寫入」而非「時間最大」的分鐘：時鐘曾經超前時，後者會是錯誤的未來時間。
            var last = Meta(LastMinute) ?? 0;
            using (var q = _db.Use("UPDATE events SET end_ms = max(start_ms, updated_ms, ?1), interrupted = 1 WHERE end_ms IS NULL").Bind(1, last)) q.Run();
            using (var q = _db.Use("UPDATE sessions SET last_seen = max(start_ms, last_seen, ?1), ended = 1 WHERE ended = 0").Bind(1, last)) q.Run();
            tx.Commit();
        }
    }

    /// <summary>資料庫與 WAL 實際占用的磁碟空間。</summary>
    public long SizeBytes
    {
        get
        {
            long total = 0;
            foreach (var suffix in (string[])["", "-wal", "-shm"])
                try { if (new FileInfo(_path + suffix) is { Exists: true } file) total += file.Length; } catch (IOException) { }
            return total;
        }
    }

    public void Dispose() { lock (_gate) _db.Dispose(); }
}
