using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("Guardian.Tests")]

namespace Guardian.Core.History;

public enum HistoryErrorKind
{
    Other = 0,
    /// <summary>資料庫檔案不存在。</summary>
    NotFound = 1,
    /// <summary>檔案存在，但背景程式尚未完成初始化；稍後重試即可。</summary>
    NotReady = 2,
    Locked = 3,
    DiskFull = 4,
    Corrupt = 5,
    /// <summary>由較新版本建立，或是其他程式的資料庫；檔案不會被更動。</summary>
    Incompatible = 6,
    ReadOnly = 7,
    Io = 8,
}

/// <summary>歷史資料庫的所有失敗。除 Corrupt 外，擲出後儲存層仍可繼續使用（交易已還原）。</summary>
public sealed class HistoryException(HistoryErrorKind kind, string message, int resultCode = 0, Exception? inner = null) : Exception(message, inner)
{
    public HistoryErrorKind Kind { get; } = kind;
    /// <summary>SQLite 延伸結果碼；非 SQLite 錯誤時為 0。</summary>
    public int ResultCode { get; } = resultCode;
}

/// <summary>Windows 內建 winsqlite3.dll 的精簡包裝。本身不具執行緒安全，由呼叫端鎖定。</summary>
internal sealed unsafe partial class SqliteConnection : IDisposable
{
    // x86 版為 stdcall、x64 只有一種呼叫慣例；LibraryImport 預設的平台慣例兩者皆正確。
    // 唯一例外是可變參數的 sqlite3_db_config（cdecl），在 x64 上與一般呼叫相同。
    private const string Dll = "winsqlite3.dll";
    private const DllImportSearchPath System32 = DllImportSearchPath.System32;
    internal const int Ok = 0, Row = 100, Done = 101;
    private const int OpenReadOnly = 0x1, OpenReadWrite = 0x2, OpenCreate = 0x4, OpenNoMutex = 0x8000;
    private const int NoCheckpointOnClose = 1006;
    private const uint PreparePersistent = 1;

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_open_v2(string path, out nint db, int flags, nint vfs);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_close_v2(nint db);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_extended_result_codes(nint db, int on);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_busy_timeout(nint db, int ms);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_db_config(nint db, int option, int value, int* result);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial nint sqlite3_errmsg(nint db);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_get_autocommit(nint db);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial long sqlite3_last_insert_rowid(nint db);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_changes(nint db);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_db_status(nint db, int option, out int current, out int peak, int reset);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_prepare_v3(nint db, byte* sql, int bytes, uint flags, out nint statement, nint tail);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_step(nint statement);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_reset(nint statement);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_clear_bindings(nint statement);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] private static partial int sqlite3_finalize(nint statement);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_bind_int64(nint statement, int index, long value);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_bind_double(nint statement, int index, double value);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_bind_null(nint statement, int index);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_bind_text16(nint statement, int index, char* text, int bytes, nint destructor);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_column_type(nint statement, int column);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial long sqlite3_column_int64(nint statement, int column);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial double sqlite3_column_double(nint statement, int column);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial char* sqlite3_column_text16(nint statement, int column);
    [LibraryImport(Dll), DefaultDllImportSearchPaths(System32)] internal static partial int sqlite3_column_bytes16(nint statement, int column);

    private nint _db;
    private readonly Dictionary<string, SqliteStatement> _statements = new(StringComparer.Ordinal);

    private SqliteConnection(nint db) => _db = db;

    public static SqliteConnection Open(string path, bool readOnly, int busyTimeoutMs)
    {
        var rc = sqlite3_open_v2(path, out var db, (readOnly ? OpenReadOnly : OpenReadWrite | OpenCreate) | OpenNoMutex, 0);
        var connection = new SqliteConnection(db);
        try
        {
            if (rc != Ok) throw connection.Error(rc);
            connection.Check(sqlite3_extended_result_codes(db, 1));
            connection.Check(sqlite3_busy_timeout(db, busyTimeoutMs));
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>設為 false 時，最後一個連線關閉不會合併或刪除 WAL。</summary>
    public bool CheckpointOnClose { set => Check(sqlite3_db_config(_db, NoCheckpointOnClose, value ? 0 : 1, null)); }
    public int BusyTimeout { set => Check(sqlite3_busy_timeout(_db, value)); }
    public long LastInsertId => sqlite3_last_insert_rowid(_db);
    public int Changes => sqlite3_changes(_db);
    public int CachedStatements => _statements.Count;
    /// <summary>頁面快取目前占用的位元組數。</summary>
    public int CacheUsed { get { Check(sqlite3_db_status(_db, 1, out var used, out _, 0)); return used; } }

    /// <summary>取得快取的敘述；用 using 歸還（重設並清除參數），連線關閉時才真正釋放。</summary>
    /// <param name="sql">必須是固定字串，否則快取會無限成長。</param>
    public SqliteStatement Use(string sql)
    {
        ObjectDisposedException.ThrowIf(_db == 0, this);
        if (_statements.TryGetValue(sql, out var cached)) return cached;
        var statement = new SqliteStatement(this, Prepare(sql));
        _statements.Add(sql, statement);
        return statement;
    }

    /// <summary>執行一次性敘述（不快取）。</summary>
    public void Execute(string sql) => Query(sql);

    /// <summary>執行一次性敘述（不快取），回傳第一列第一欄的文字。</summary>
    public string? Query(string sql)
    {
        ObjectDisposedException.ThrowIf(_db == 0, this);
        var handle = Prepare(sql);
        try
        {
            var statement = new SqliteStatement(this, handle);
            if (!statement.Step()) return null;
            var first = statement.Text(0);
            statement.Run();
            return first;
        }
        finally { sqlite3_finalize(handle); }
    }

    public void Run(string cachedSql) { using var q = Use(cachedSql); q.Run(); }

    public long? Scalar(string cachedSql)
    {
        using var q = Use(cachedSql);
        return q.Step() && !q.IsNull(0) ? q.Long(0) : null;
    }

    private nint Prepare(string sql)
    {
        var utf8 = System.Text.Encoding.UTF8.GetBytes(sql);
        nint handle;
        fixed (byte* p = utf8) Check(sqlite3_prepare_v3(_db, p, utf8.Length, PreparePersistent, out handle, 0));
        return handle;
    }

    /// <summary>還原未完成的交易。磁碟已滿等錯誤可能已讓 SQLite 自行還原，因此先檢查狀態。</summary>
    public void Rollback()
    {
        if (_db == 0 || sqlite3_get_autocommit(_db) != 0) return;
        try { Run("ROLLBACK"); } catch (HistoryException) { }
    }

    public void Check(int rc) { if (rc != Ok) throw Error(rc); }

    public HistoryException Error(int rc)
    {
        var detail = _db == 0 ? "" : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "";
        var (kind, text) = (rc & 0xFF) switch
        {
            5 or 6 => (HistoryErrorKind.Locked, "歷史資料庫忙碌中"),
            8 => (HistoryErrorKind.ReadOnly, "歷史資料庫為唯讀"),
            10 => (HistoryErrorKind.Io, "歷史資料庫讀寫失敗"),
            11 or 26 => (HistoryErrorKind.Corrupt, "歷史資料庫已損毀"),
            13 => (HistoryErrorKind.DiskFull, "磁碟空間不足，無法寫入歷史資料"),
            14 => (HistoryErrorKind.Io, "無法開啟歷史資料庫"),
            _ => (HistoryErrorKind.Other, "歷史資料庫發生錯誤"),
        };
        return new HistoryException(kind, $"{text}（SQLite {rc}：{detail}）", rc);
    }

    public void Dispose()
    {
        if (_db != 0)
        {
            foreach (var statement in _statements.Values) sqlite3_finalize(statement.Handle);
            _statements.Clear();
            sqlite3_close_v2(_db);
            _db = 0;
        }
        GC.SuppressFinalize(this);
    }
    ~SqliteConnection() => Dispose();
}

/// <summary>快取中的預備敘述。Dispose 只歸還給快取，不釋放。</summary>
internal sealed unsafe class SqliteStatement(SqliteConnection connection, nint handle) : IDisposable
{
    private const nint Transient = -1;
    internal nint Handle { get; } = handle;

    public SqliteStatement Bind(int index, long value) { connection.Check(SqliteConnection.sqlite3_bind_int64(Handle, index, value)); return this; }
    public SqliteStatement Bind(int index, long? value) => value is { } v ? Bind(index, v) : BindNull(index);
    public SqliteStatement Bind(int index, double value) { connection.Check(SqliteConnection.sqlite3_bind_double(Handle, index, value)); return this; }
    public SqliteStatement Bind(int index, double? value) => value is { } v ? Bind(index, v) : BindNull(index);
    public SqliteStatement Bind(int index, string? value)
    {
        if (value is null) return BindNull(index);
        fixed (char* p = value) connection.Check(SqliteConnection.sqlite3_bind_text16(Handle, index, p, value.Length * 2, Transient));
        return this;
    }
    private SqliteStatement BindNull(int index) { connection.Check(SqliteConnection.sqlite3_bind_null(Handle, index)); return this; }

    /// <summary>true 表示有一列資料可讀，false 表示已結束。</summary>
    public bool Step() => SqliteConnection.sqlite3_step(Handle) switch
    {
        SqliteConnection.Row => true,
        SqliteConnection.Done => false,
        var rc => throw connection.Error(rc),
    };
    public void Run() { while (Step()) { } }

    public bool IsNull(int column) => SqliteConnection.sqlite3_column_type(Handle, column) == 5;
    public long Long(int column) => SqliteConnection.sqlite3_column_int64(Handle, column);
    public double Double(int column) => SqliteConnection.sqlite3_column_double(Handle, column);
    public double? DoubleOrNull(int column) => IsNull(column) ? null : Double(column);
    public string? Text(int column)
    {
        var p = SqliteConnection.sqlite3_column_text16(Handle, column);
        return p == null ? null : new string(p, 0, SqliteConnection.sqlite3_column_bytes16(Handle, column) / 2);
    }

    public void Dispose()
    {
        SqliteConnection.sqlite3_reset(Handle);
        SqliteConnection.sqlite3_clear_bindings(Handle);
    }
}
