using System.Runtime.InteropServices;
using System.Text;

namespace Verso.Core;

internal sealed class SqliteDatabase : IDisposable
{
    private const int Ok = 0;
    private const int RowReady = 100;
    private const int Done = 101;
    private const int OpenReadWrite = 0x02;
    private const int OpenCreate = 0x04;
    private const int OpenFullMutex = 0x10000;
    private static readonly byte[] EmptyText = [0];
    private readonly IntPtr _database;
    private Dictionary<string, IntPtr>? transactionStatements;

    static SqliteDatabase()
    {
        if (OperatingSystem.IsMacOS())
            NativeLibrary.SetDllImportResolver(typeof(SqliteDatabase).Assembly, (name, _, _) =>
                name == "winsqlite3.dll" ? NativeLibrary.Load("/usr/lib/libsqlite3.dylib") : IntPtr.Zero);
    }

    public SqliteDatabase(string path)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Verso requires Windows or macOS.");

        try
        {
            Check(Native.Open(path, out _database, OpenReadWrite | OpenCreate | OpenFullMutex, IntPtr.Zero));
            Check(Native.BusyTimeout(_database, 5000));
            ExecuteScript("PRAGMA foreign_keys = ON; PRAGMA trusted_schema = OFF; PRAGMA temp_store = MEMORY;");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void ExecuteScript(string sql)
    {
        var result = Native.Exec(_database, sql, IntPtr.Zero, IntPtr.Zero, out var error);
        try
        {
            if (result != Ok) throw Error(result, Marshal.PtrToStringUTF8(error));
        }
        finally
        {
            if (error != IntPtr.Zero) Native.Free(error);
        }
    }

    public void Execute(string sql, params object?[] values) => Query(sql, _ => false, values);

    public List<T> Query<T>(string sql, Func<Row, T> projection, params object?[] values)
    {
        var results = new List<T>();
        var cache = transactionStatements;
        if (cache is null || !cache.Remove(sql, out var statement))
            Check(Native.Prepare(_database, sql, -1, out statement, IntPtr.Zero));
        try
        {
            for (var index = 0; index < values.Length; index++)
                Bind(statement, index + 1, values[index]);
            var row = new Row(statement);
            int result;
            while ((result = Native.Step(statement)) == RowReady)
                results.Add(projection(row));
            if (result != Done) throw Error(result);
            return results;
        }
        finally
        {
            if (cache is null)
                Native.Finalize(statement);
            else
            {
                Native.Reset(statement);
                Native.ClearBindings(statement);
                if (!cache.TryAdd(sql, statement)) Native.Finalize(statement);
            }
        }
    }

    public T Transaction<T>(Func<T> action)
    {
        ExecuteScript("BEGIN IMMEDIATE;");
        transactionStatements = new(StringComparer.Ordinal);
        try
        {
            var result = action();
            ExecuteScript("COMMIT;");
            return result;
        }
        catch
        {
            if (Native.GetAutocommit(_database) == 0) ExecuteScript("ROLLBACK;");
            throw;
        }
        finally
        {
            foreach (var statement in transactionStatements.Values) Native.Finalize(statement);
            transactionStatements = null;
        }
    }

    private void Bind(IntPtr statement, int index, object? value)
    {
        switch (value)
        {
            case null:
                Check(Native.BindNull(statement, index));
                break;
            case int integer:
                Check(Native.BindInt(statement, index, integer));
                break;
            case bool flag:
                Check(Native.BindInt(statement, index, flag ? 1 : 0));
                break;
            case string text:
                // SQLite distinguishes NULL from an empty string by the pointer, even at zero length.
                var bytes = text.Length == 0 ? EmptyText : Encoding.UTF8.GetBytes(text);
                Check(Native.BindText(statement, index, bytes, text.Length == 0 ? 0 : bytes.Length, new IntPtr(-1)));
                break;
            default:
                throw new ArgumentException($"Unsupported SQLite parameter type {value.GetType().Name}.", nameof(value));
        }
    }

    private void Check(int result)
    {
        if (result != Ok) throw Error(result);
    }

    private InvalidOperationException Error(int result, string? message = null) => new(
        $"SQLite ({result}): {message ?? (_database == IntPtr.Zero ? "Unable to open the database." : Marshal.PtrToStringUTF8(Native.ErrorMessage(_database)))}");

    public void Dispose()
    {
        if (_database != IntPtr.Zero) Native.Close(_database);
    }

    internal readonly struct Row(IntPtr statement)
    {
        public string? Text(int index)
        {
            var text = Native.ColumnText(statement, index);
            return text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(text, Native.ColumnBytes(statement, index));
        }

        public int Integer(int index) => Native.ColumnInt(statement, index);
        public long Integer64(int index) => Native.ColumnInt64(statement, index);
        public bool Flag(int index) => Integer(index) != 0;
    }

    private static class Native
    {
        private const string Library = "winsqlite3.dll";

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Close(IntPtr database);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BusyTimeout(IntPtr database, int milliseconds);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
            IntPtr callback, IntPtr data, out IntPtr error);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Free(IntPtr value);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr ErrorMessage(IntPtr database);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_get_autocommit", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetAutocommit(IntPtr database);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
            int bytes, out IntPtr statement, IntPtr tail);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Step(IntPtr statement);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_reset", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Reset(IntPtr statement);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_clear_bindings", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ClearBindings(IntPtr statement);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Finalize(IntPtr statement);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindNull(IntPtr statement, int index);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_bind_int", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindInt(IntPtr statement, int index, int value);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindText(IntPtr statement, int index, byte[] value, int bytes, IntPtr destructor);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr ColumnText(IntPtr statement, int index);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ColumnBytes(IntPtr statement, int index);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Library, EntryPoint = "sqlite3_column_int", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ColumnInt(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long ColumnInt64(IntPtr statement, int index);
    }
}
