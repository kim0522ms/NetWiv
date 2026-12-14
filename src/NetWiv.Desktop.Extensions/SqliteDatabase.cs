using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Desktop.Extensions;

public enum SqliteValueKind { Null, Integer, Real, Text, Blob }
public sealed record SqliteValue
{
    private SqliteValue(SqliteValueKind kind) => Kind = kind;
    public SqliteValueKind Kind { get; }
    public long Integer { get; private init; }
    public double Real { get; private init; }
    public string? Text { get; private init; }
    public byte[]? Blob { get; private init; }
    public static SqliteValue Null { get; } = new(SqliteValueKind.Null);
    public static SqliteValue From(long value) => new(SqliteValueKind.Integer) { Integer = value };
    public static SqliteValue From(double value) => double.IsFinite(value) ? new(SqliteValueKind.Real) { Real = value } : throw new ArgumentOutOfRangeException(nameof(value));
    public static SqliteValue From(string value) => new(SqliteValueKind.Text) { Text = value ?? throw new ArgumentNullException(nameof(value)) };
    public static SqliteValue From(byte[] value) => new(SqliteValueKind.Blob) { Blob = value?.ToArray() ?? throw new ArgumentNullException(nameof(value)) };
}
public sealed record SqliteCommand(string Sql, IReadOnlyList<SqliteValue>? Parameters = null);
public sealed record SqliteExecution(int Changes, long LastInsertRowId);
public sealed record SqliteMigration(long Version, string Description, string Sql);

/// <summary>Serialized off-thread SQLite C ABI operations. SQL cannot attach another database or control host-owned transactions.</summary>
public sealed class SqliteDatabase : IAsyncDisposable
{
    private static readonly string[] Histories = [
        "__" + PersistentIdentity.Original.ToLowerInvariant() + "_migrations",
        "__appweb_migrations"
    ];
    private readonly SemaphoreSlim gate = new(1);
    private readonly int maximumBytes;
    private readonly int maximumRows;
    private nint database;
    internal nint NativeHandle => database;
    private bool disposed;
    private SqliteDatabase(int maximumBytes, int maximumRows) => (this.maximumBytes, this.maximumRows) = (maximumBytes, maximumRows);

    public static async Task<SqliteDatabase> OpenAsync(ScopedFileSystem files, string path,
        int maximumResultBytes = 16 * 1024 * 1024, int maximumRows = 10000, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (maximumResultBytes <= 0 || maximumRows <= 0) throw new ArgumentOutOfRangeException(nameof(maximumResultBytes));
        var resolved = files.Resolve(path, FilePermissions.Read | FilePermissions.Write);
        var result = new SqliteDatabase(maximumResultBytes, maximumRows);
        try
        {
            await Task.Run(() => result.OpenCore(resolved), cancellation).ConfigureAwait(false);
            return result;
        }
        catch { await result.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private unsafe void OpenCore(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* pointer = bytes)
        {
            var status = SqliteNative.Open(pointer, out database);
            if (status != SqliteNative.Ok) throw Error();
        }
        SqliteNative.Limit(database, 0, maximumBytes); // SQLITE_LIMIT_LENGTH
        SqliteNative.Limit(database, 1, Math.Min(maximumBytes, 1024 * 1024)); // SQL_LENGTH
        SqliteNative.Limit(database, 2, 512); // COLUMN
        SqliteNative.Limit(database, 10, 1000); // TRIGGER_DEPTH
        if (SqliteNative.BusyTimeout(database, 5000) != SqliteNative.Ok || SqliteNative.SetAuthorizer(database, &Authorize) != SqliteNative.Ok) throw Error();
    }

    public Task<SqliteExecution> ExecuteAsync(SqliteCommand command, CancellationToken cancellation = default) =>
        RunAsync(() => ExecuteCore(command, cancellation), cancellation);
    public Task<IReadOnlyList<IReadOnlyDictionary<string, SqliteValue>>> QueryAsync(SqliteCommand command, CancellationToken cancellation = default) =>
        RunAsync(() => QueryCore(command, cancellation), cancellation);

    public Task<IReadOnlyList<SqliteExecution>> ExecuteTransactionAsync(IReadOnlyList<SqliteCommand> commands, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var snapshot = commands.ToArray();
        return RunAsync<IReadOnlyList<SqliteExecution>>(() => Transaction(() => snapshot.Select(command => ExecuteCore(command, cancellation)).ToArray(), cancellation), cancellation);
    }

    public Task ApplyMigrationsAsync(IReadOnlyList<SqliteMigration> migrations, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        var snapshot = migrations.ToArray();
        long previous = 0;
        foreach (var migration in snapshot)
        {
            if (migration.Version <= previous || string.IsNullOrWhiteSpace(migration.Description) || migration.Description.Contains('\0'))
                throw new ArgumentException("Migration versions must be positive/increasing and descriptions nonempty.", nameof(migrations));
            ValidateSql(migration.Sql);
            previous = migration.Version;
        }
        return RunAsync(() => Transaction(() =>
        {
            // Both pre-transition binaries must see a complete prefix on downgrade.
            // Validate both histories before applying any SQL. Never replay the longer prefix.
            var counts = new int[Histories.Length];
            for (int i = 0; i < Histories.Length; i++)
            {
                var name = Histories[i];
                HostSql($"CREATE TABLE IF NOT EXISTS main.{name} (version INTEGER PRIMARY KEY, description TEXT NOT NULL, checksum TEXT NOT NULL)", cancellation);
                var history = HostQuery(new($"SELECT version, description, checksum FROM main.{name} ORDER BY version"), cancellation);
                if (history.Count > snapshot.Length) throw new InvalidOperationException("Applied migrations are missing from the registered history.");
                for (int index = 0; index < history.Count; index++)
                {
                    var item = snapshot[index];
                    if (history[index]["version"].Integer != item.Version || history[index]["description"].Text != item.Description || history[index]["checksum"].Text != Checksum(item))
                        throw new InvalidOperationException("The registered migration history differs from the database.");
                }
                counts[i] = history.Count;
            }
            var applied = counts.Max();
            for (int index = counts.Min(); index < snapshot.Length; index++)
            {
                var migration = snapshot[index];
                if (index >= applied) ExecuteScript(migration.Sql, cancellation);
                for (int i = 0; i < Histories.Length; i++)
                    if (index >= counts[i])
                        HostCommand(new($"INSERT INTO main.{Histories[i]} (version, description, checksum) VALUES (?1,?2,?3)",
                            [SqliteValue.From(migration.Version), SqliteValue.From(migration.Description), SqliteValue.From(Checksum(migration))]), cancellation);
            }
            return true;
        }, cancellation), cancellation);
    }

    private static string Checksum(SqliteMigration migration) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(migration.Sql)));

    private async Task<T> RunAsync<T>(Func<T> operation, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                try { return operation(); }
                catch { cancellation.ThrowIfCancellationRequested(); throw; }
            }, cancellation).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private T Transaction<T>(Func<T> action, CancellationToken cancellation)
    {
        HostSql("BEGIN IMMEDIATE", cancellation);
        try
        {
            var result = action();
            cancellation.ThrowIfCancellationRequested();
            // A successful commit is returned as success, even if cancellation races its completion.
            HostSql("COMMIT", CancellationToken.None);
            return result;
        }
        catch
        {
            if (!SqliteNative.IsAutoCommit(database)) HostSql("ROLLBACK", CancellationToken.None);
            throw;
        }
    }

    private SqliteExecution ExecuteCore(SqliteCommand command, CancellationToken cancellation)
    {
        using var interrupt = cancellation.Register(() => SqliteNative.Interrupt(database));
        cancellation.ThrowIfCancellationRequested();
        var statement = Prepare(command);
        try
        {
            int status;
            while ((status = SqliteNative.Step(statement)) == SqliteNative.Row) cancellation.ThrowIfCancellationRequested();
            if (status != SqliteNative.Done) throw Error();
            return new(SqliteNative.Changes(database), SqliteNative.LastInsertId(database));
        }
        finally { SqliteNative.Finalize(statement); }
    }

    private unsafe IReadOnlyList<IReadOnlyDictionary<string, SqliteValue>> QueryCore(SqliteCommand command, CancellationToken cancellation)
    {
        using var interrupt = cancellation.Register(() => SqliteNative.Interrupt(database));
        cancellation.ThrowIfCancellationRequested();
        if (SqliteNative.SetAuthorizer(database, &AuthorizeReadOnly) != SqliteNative.Ok) throw Error();
        nint statement = 0;
        try
        {
            statement = Prepare(command);
            return ReadRows(statement, cancellation);
        }
        finally
        {
            if (statement != 0) SqliteNative.Finalize(statement);
            SqliteNative.SetAuthorizer(database, &Authorize);
        }
    }

    private IReadOnlyList<IReadOnlyDictionary<string, SqliteValue>> ReadRows(nint statement, CancellationToken cancellation)
    {
        var rows = new List<IReadOnlyDictionary<string, SqliteValue>>();
        long totalBytes = 0;
        var columns = SqliteNative.ColumnCount(statement);
        var names = Enumerable.Range(0, columns).Select(index => Marshal.PtrToStringUTF8(SqliteNative.ColumnName(statement, index)) ?? "").ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new InvalidOperationException("Query columns must have unique names.");
        int status;
        while ((status = SqliteNative.Step(statement)) == SqliteNative.Row)
        {
            cancellation.ThrowIfCancellationRequested();
            if (rows.Count == maximumRows) throw new IOException("The query row limit was exceeded.");
            var row = new Dictionary<string, SqliteValue>(StringComparer.Ordinal);
            for (var index = 0; index < columns; index++)
            {
                var size = SqliteNative.ColumnBytes(statement, index);
                totalBytes += size + names[index].Length * 2L + 32;
                if (totalBytes > maximumBytes) throw new IOException("The query result limit was exceeded.");
                row.Add(names[index], ReadValue(statement, index, size));
            }
            rows.Add(row);
        }
        if (status != SqliteNative.Done) throw Error();
        return rows;
    }
    private static SqliteValue ReadValue(nint statement, int index, int size)
    {
        switch (SqliteNative.ColumnType(statement, index))
        {
            case SqliteNative.Integer: return SqliteValue.From(SqliteNative.ColumnInt64(statement, index));
            case SqliteNative.Float: return SqliteValue.From(SqliteNative.ColumnDouble(statement, index));
            case SqliteNative.Text: return SqliteValue.From(Marshal.PtrToStringUTF8(SqliteNative.ColumnText(statement, index), size) ?? "");
            case SqliteNative.Blob:
                var bytes = new byte[size];
                if (size > 0) Marshal.Copy(SqliteNative.ColumnBlob(statement, index), bytes, 0, size);
                return SqliteValue.From(bytes);
            default: return SqliteValue.Null;
        }
    }

    private unsafe nint Prepare(SqliteCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateSql(command.Sql);
        var bytes = Encoding.UTF8.GetBytes(command.Sql + "\0");
        fixed (byte* pointer = bytes)
        {
            var status = SqliteNative.PrepareScript(database, pointer, out var statement, out var tail);
            try
            {
                if (status != SqliteNative.Ok) throw Error();
                if (statement == 0) throw new ArgumentException("SQL must contain a statement.", nameof(command));
                while (*tail != 0) { if (!char.IsWhiteSpace((char)*tail++)) throw new ArgumentException("Only one SQL statement is permitted.", nameof(command)); }
                var parameters = command.Parameters ?? [];
                if (parameters.Count != SqliteNative.BindCount(statement)) throw new ArgumentException("The SQL parameter count differs from the supplied values.", nameof(command));
                for (var index = 0; index < parameters.Count; index++) Bind(statement, index + 1, parameters[index]);
                return statement;
            }
            catch { if (statement != 0) SqliteNative.Finalize(statement); throw; }
        }
    }
    private static void ValidateSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Contains('\0')) throw new ArgumentException("SQL must be nonempty and contain no NUL characters.", nameof(sql));
    }
    private unsafe void Bind(nint statement, int index, SqliteValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int status;
        switch (value.Kind)
        {
            case SqliteValueKind.Null: status = SqliteNative.BindNull(statement, index); break;
            case SqliteValueKind.Integer: status = SqliteNative.BindInt64(statement, index, value.Integer); break;
            case SqliteValueKind.Real: status = SqliteNative.BindDouble(statement, index, value.Real); break;
            default:
                var bytes = value.Kind == SqliteValueKind.Blob ? value.Blob! : Encoding.UTF8.GetBytes(value.Text!);
                // A non-null pointer distinguishes empty text/blob from SQL NULL.
                var buffer = bytes.Length == 0 ? new byte[1] : bytes;
                fixed (byte* pointer = buffer) status = value.Kind == SqliteValueKind.Blob
                    ? SqliteNative.BindBlob(statement, index, pointer, bytes.Length) : SqliteNative.BindText(statement, index, pointer, bytes.Length);
                break;
        }
        if (status != SqliteNative.Ok) throw Error();
    }

    private unsafe void ExecuteScript(string sql, CancellationToken cancellation)
    {
        using var interrupt = cancellation.Register(() => SqliteNative.Interrupt(database));
        cancellation.ThrowIfCancellationRequested();
        var bytes = Encoding.UTF8.GetBytes(sql + "\0");
        fixed (byte* pointer = bytes)
        {
            var current = pointer;
            while (*current != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var status = SqliteNative.PrepareScript(database, current, out var statement, out var tail);
                try
                {
                    if (status != SqliteNative.Ok) throw Error();
                    if (statement != 0)
                    {
                        while ((status = SqliteNative.Step(statement)) == SqliteNative.Row) cancellation.ThrowIfCancellationRequested();
                        if (status != SqliteNative.Done) throw Error();
                    }
                }
                finally { if (statement != 0) SqliteNative.Finalize(statement); }
                current = tail;
            }
        }
    }

    private void HostSql(string sql, CancellationToken cancellation) => HostCommand(new(sql), cancellation);
    private unsafe SqliteExecution HostCommand(SqliteCommand command, CancellationToken cancellation)
    {
        SqliteNative.SetAuthorizer(database, null);
        try { return ExecuteCore(command, cancellation); }
        finally { SqliteNative.SetAuthorizer(database, &Authorize); }
    }
    private unsafe IReadOnlyList<IReadOnlyDictionary<string, SqliteValue>> HostQuery(SqliteCommand command, CancellationToken cancellation)
    {
        SqliteNative.SetAuthorizer(database, null);
        nint statement = 0;
        try { statement = Prepare(command); return ReadRows(statement, cancellation); }
        finally { if (statement != 0) SqliteNative.Finalize(statement); SqliteNative.SetAuthorizer(database, &Authorize); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Authorize(nint user, int action, nint first, nint second, nint db, nint trigger) =>
        action is 19 or 22 or 24 or 25 or 32 ||
        IsHistory(first) || IsHistory(second) ? 1 : 0;

    private static bool IsHistory(nint name) =>
        name != 0 && Histories.Contains(Marshal.PtrToStringUTF8(name), StringComparer.OrdinalIgnoreCase);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AuthorizeReadOnly(nint user, int action, nint first, nint second, nint db, nint trigger) =>
        action is 20 or 21 or 31 or 33 ? 0 : 1;
    private InvalidOperationException Error() => new(database == 0 ? "SQLite could not open the database." : Marshal.PtrToStringUTF8(SqliteNative.Error(database)) ?? "SQLite operation failed.");

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            if (database != 0) { SqliteNative.Close(database); database = 0; }
        }
        finally { gate.Release(); }
    }
}
