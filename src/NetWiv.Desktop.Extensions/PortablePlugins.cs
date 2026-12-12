using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Desktop.Extensions;

public sealed record EmptyRequest;
public sealed record PathRequest(string Path);
public sealed record FileWriteRequest(string Path, byte[] Data);
public sealed record FileMoveRequest(string Source, string Destination, bool Overwrite = false);
public sealed record FileWatchRequest(string Path = ".", bool Recursive = false);
public sealed record FileEntryResult(string Name, bool IsDirectory, string? Length);
public sealed record FileMetadataResult(string Path, string Kind, string? Length, DateTimeOffset? CreatedUtc, DateTimeOffset? ModifiedUtc, bool IsReadOnly);
public sealed record FileCopyRequest(string Source, string Destination, bool Overwrite = false);
public sealed record FileSizeRequest(string Path, bool Recursive = false);
public sealed record FileTruncateRequest(string Path, string Length);
public sealed record HttpRequest(string Method, Uri Destination, byte[]? Body = null, Dictionary<string, string>? Headers = null);
public sealed record HttpEvent(string Kind, int? Status = null, Uri? Destination = null, IReadOnlyDictionary<string, string[]>? Headers = null, byte[]? Data = null);
public sealed record ProcessRequest(string Alias, string[] Arguments);
public sealed record ProcessEvent(string Kind, byte[]? Data = null, int? ExitCode = null);
public sealed record SqlValue(string Kind, string? Integer = null, double? Real = null, string? Text = null, byte[]? Blob = null);
public sealed record SqlRequest(string Sql, SqlValue[]? Parameters = null);
public sealed record SqlExecutionResult(int Changes, string LastInsertRowId);
public sealed record SqlRowsResult(IReadOnlyList<IReadOnlyDictionary<string, SqlValue>> Rows);
public sealed record LogRequest(DesktopLogLevel Level, string Category, string Message);
public sealed record EnvironmentResult(string OperatingSystem, string Architecture, string RuntimeVersion, string NewLine, string OSVersion, string Locale, string UILocale);
public sealed record OpenUriRequest(Uri Destination);

/// <summary>Captures one host-created file scope. No guest argument selects or extends the scope.</summary>
public sealed class FileSystemPlugin(string id, ScopedFileSystem files) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(files);
        var endpoints = registration.Endpoints;
        endpoints.AddBinary(Id + ".read", ExtensionJson.Default.PathRequest, async (request, _, token) =>
            new MemoryStream(await files.ReadAsync(request.Path, token).ConfigureAwait(false), false));
        endpoints.Add(Id + ".write", ExtensionJson.Default.FileWriteRequest, ExtensionJson.Default.Boolean, async (request, _, token) =>
        { await files.WriteAsync(request.Path, request.Data, token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".list", ExtensionJson.Default.PathRequest, ExtensionJson.Default.FileEntryResultArray, (request, _, token) =>
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(files.Enumerate(request.Path).Select(entry => new FileEntryResult(entry.Name, entry.IsDirectory,
                entry.Length?.ToString(CultureInfo.InvariantCulture))).ToArray());
        });
        endpoints.Add(Id + ".mkdir", ExtensionJson.Default.PathRequest, ExtensionJson.Default.Boolean, (request, _, token) =>
        { token.ThrowIfCancellationRequested(); files.CreateDirectory(request.Path); return ValueTask.FromResult(true); });
        endpoints.Add(Id + ".deleteFile", ExtensionJson.Default.PathRequest, ExtensionJson.Default.Boolean, (request, _, token) =>
        { token.ThrowIfCancellationRequested(); files.DeleteFile(request.Path); return ValueTask.FromResult(true); });
        endpoints.Add(Id + ".deleteDirectory", ExtensionJson.Default.PathRequest, ExtensionJson.Default.Boolean, (request, _, token) =>
        { token.ThrowIfCancellationRequested(); files.DeleteDirectory(request.Path); return ValueTask.FromResult(true); });
        endpoints.Add(Id + ".move", ExtensionJson.Default.FileMoveRequest, ExtensionJson.Default.Boolean, (request, _, token) =>
        { token.ThrowIfCancellationRequested(); files.MoveFile(request.Source, request.Destination, request.Overwrite); return ValueTask.FromResult(true); });
        endpoints.AddStream(Id + ".watch", ExtensionJson.Default.FileWatchRequest, ExtensionJson.Default.FileChange, WatchAsync);
        endpoints.Add(Id + ".stat", ExtensionJson.Default.PathRequest, ExtensionJson.Default.FileMetadataResult,
            async (request, _, token) => ToResult(await Task.Run(() => files.Stat(request.Path), token).ConfigureAwait(false)));
        endpoints.Add(Id + ".lstat", ExtensionJson.Default.PathRequest, ExtensionJson.Default.FileMetadataResult,
            async (request, _, token) => ToResult(await Task.Run(() => files.LStat(request.Path), token).ConfigureAwait(false)));
        endpoints.Add(Id + ".size", ExtensionJson.Default.FileSizeRequest, ExtensionJson.Default.String,
            async (request, _, token) => (await Task.Run(() => files.Size(request.Path, request.Recursive), token).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture));
        endpoints.Add(Id + ".listTree", ExtensionJson.Default.PathRequest, ExtensionJson.Default.FileMetadataResultArray,
            async (request, _, token) => await Task.Run(() => files.EnumerateRecursive(request.Path).Select(ToResult).ToArray(), token).ConfigureAwait(false));
        endpoints.Add(Id + ".copy", ExtensionJson.Default.FileCopyRequest, ExtensionJson.Default.Boolean,
            async (request, _, token) => { await files.CopyFileAsync(request.Source, request.Destination, request.Overwrite, token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".copyTree", ExtensionJson.Default.FileCopyRequest, ExtensionJson.Default.Boolean,
            async (request, _, token) => { await Task.Run(() => files.CopyDirectoryAsync(request.Source, request.Destination, request.Overwrite, token), token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".removeTree", ExtensionJson.Default.PathRequest, ExtensionJson.Default.Boolean,
            async (request, _, token) => { await Task.Run(() => files.DeleteRecursive(request.Path, token), token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".truncate", ExtensionJson.Default.FileTruncateRequest, ExtensionJson.Default.Boolean,
            async (request, _, token) => { await files.TruncateAsync(request.Path, FileHandlePlugin.ParseInt64(request.Length), token).ConfigureAwait(false); return true; });
    }
    private static FileMetadataResult ToResult(FileMetadata metadata) => new(metadata.Path, metadata.Kind.ToString(), metadata.Length?.ToString(CultureInfo.InvariantCulture),
        metadata.CreatedUtc, metadata.ModifiedUtc, metadata.IsReadOnly);
    private async IAsyncEnumerable<FileChange> WatchAsync(FileWatchRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var watch = files.Watch(request.Path, request.Recursive);
        await foreach (var change in watch.ReadAllAsync(cancellation).ConfigureAwait(false)) yield return change;
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) { files.Dispose(); return ValueTask.CompletedTask; }
}

public sealed class HttpPlugin(string id, ScopedHttpClient client) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration) => registration.Endpoints.AddStream(
        Id + ".send", ExtensionJson.Default.HttpRequest, ExtensionJson.Default.HttpEvent, SendAsync);
    private async IAsyncEnumerable<HttpEvent> SendAsync(HttpRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        await using var response = await client.SendStreamingAsync(new(request.Method), request.Destination, request.Body ?? [], request.Headers, cancellation).ConfigureAwait(false);
        yield return new("headers", (int)response.Status, response.Destination, response.Headers);
        var buffer = new byte[32768];
        while (true)
        {
            var count = await response.Body.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (count == 0) yield break;
            yield return new("body", Data: buffer.AsSpan(0, count).ToArray());
        }
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) { client.Dispose(); return ValueTask.CompletedTask; }
}

public sealed class ProcessPlugin(string id, ProcessService processes) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        registration.Endpoints.Add(Id + ".run", ExtensionJson.Default.ProcessRequest, ExtensionJson.Default.ProcessResult,
            async (request, _, token) => await processes.RunAsync(request.Alias, request.Arguments, maximumOutputBytes: 256 * 1024, cancellation: token).ConfigureAwait(false));
        registration.Endpoints.AddStream(Id + ".output", ExtensionJson.Default.ProcessRequest, ExtensionJson.Default.ProcessEvent, OutputAsync);
    }
    private async IAsyncEnumerable<ProcessEvent> OutputAsync(ProcessRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        await using var process = processes.Start(request.Alias, request.Arguments, cancellation: cancellation);
        process.CloseInput();
        await foreach (var output in process.ReadOutputAsync(cancellation).ConfigureAwait(false))
            yield return new(output.Kind == ProcessOutputKind.StandardOutput ? "stdout" : "stderr", output.Data);
        yield return new("exit", ExitCode: await process.Completion.ConfigureAwait(false));
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) => processes.DisposeAsync();
}

public sealed class JsonStorePlugin(string id, JsonStore<JsonElement> store) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        registration.Endpoints.Add(Id + ".load", ExtensionJson.Default.EmptyRequest, ExtensionJson.Default.JsonElement,
            async (_, _, token) => await store.LoadAsync(token).ConfigureAwait(false));
        registration.Endpoints.Add(Id + ".save", ExtensionJson.Default.JsonElement, ExtensionJson.Default.JsonElement,
            async (value, _, token) => await store.UpdateAsync(_ => value, token).ConfigureAwait(false));
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) => store.DisposeAsync();
}

/// <summary>One host-selected database. Writable endpoints are registered only when the host enables them; grants remain separate.</summary>
public sealed class SqlitePlugin(string id, Func<CancellationToken, Task<SqliteDatabase>> openDatabase, bool writable = false) : IDesktopPlugin
{
    private SqliteDatabase? database;
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(openDatabase);
        registration.Endpoints.Add(Id + ".query", ExtensionJson.Default.SqlRequest, ExtensionJson.Default.SqlRowsResult, async (request, _, token) =>
        {
            var rows = await Database.QueryAsync(Command(request), token).ConfigureAwait(false);
            return new(rows.Select(row => (IReadOnlyDictionary<string, SqlValue>)row.ToDictionary(pair => pair.Key, pair => ToWire(pair.Value))).ToArray());
        });
        if (writable)
        {
            registration.Endpoints.Add(Id + ".execute", ExtensionJson.Default.SqlRequest, ExtensionJson.Default.SqlExecutionResult, async (request, _, token) =>
            {
                var result = await Database.ExecuteAsync(Command(request), token).ConfigureAwait(false);
                return new(result.Changes, result.LastInsertRowId.ToString(CultureInfo.InvariantCulture));
            });
            registration.Endpoints.Add(Id + ".transaction", ExtensionJson.Default.SqlRequestArray, ExtensionJson.Default.SqlExecutionResultArray, async (requests, _, token) =>
                (await Database.ExecuteTransactionAsync(requests.Select(Command).ToArray(), token).ConfigureAwait(false))
                    .Select(result => new SqlExecutionResult(result.Changes, result.LastInsertRowId.ToString(CultureInfo.InvariantCulture))).ToArray());
        }
    }
    private SqliteDatabase Database => database ?? throw new InvalidOperationException("The database plugin has not started.");
    private static SqliteCommand Command(SqlRequest request) => new(request.Sql, request.Parameters?.Select(FromWire).ToArray());
    internal static SqliteValue FromWire(SqlValue value) => value switch
    {
        { Kind: "null", Integer: null, Real: null, Text: null, Blob: null } => SqliteValue.Null,
        { Kind: "integer", Integer: { } integer, Real: null, Text: null, Blob: null } when
            long.TryParse(integer, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) && parsed.ToString(CultureInfo.InvariantCulture) == integer => SqliteValue.From(parsed),
        { Kind: "real", Integer: null, Real: { } real, Text: null, Blob: null } => SqliteValue.From(real),
        { Kind: "text", Integer: null, Real: null, Text: { } text, Blob: null } => SqliteValue.From(text),
        { Kind: "blob", Integer: null, Real: null, Text: null, Blob: { } bytes } => SqliteValue.From(bytes),
        _ => throw new ArgumentException("A SQL value requires exactly one field matching its kind, with canonical signed Int64 decimal strings.")
    };
    internal static SqlValue ToWire(SqliteValue value) => value.Kind switch
    {
        SqliteValueKind.Null => new("null"),
        SqliteValueKind.Integer => new("integer", Integer: value.Integer.ToString(CultureInfo.InvariantCulture)),
        SqliteValueKind.Real => new("real", Real: value.Real),
        SqliteValueKind.Text => new("text", Text: value.Text),
        SqliteValueKind.Blob => new("blob", Blob: value.Blob),
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };
    public async ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => database = await openDatabase(cancellation).ConfigureAwait(false);
    public async ValueTask StopAsync(CancellationToken cancellation)
    {
        if (database is not null) await database.DisposeAsync().ConfigureAwait(false);
        database = null;
    }
}

public sealed class UtilityPlugin(string id, DesktopLogger logger, ParsedArguments arguments) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        registration.Endpoints.Add(Id + ".environment", ExtensionJson.Default.EmptyRequest, ExtensionJson.Default.EnvironmentResult,
            (_, _, token) => { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(new EnvironmentResult(DesktopEnvironment.OperatingSystem.ToString(),
                DesktopEnvironment.Architecture.ToString(), DesktopEnvironment.RuntimeVersion.ToString(), DesktopEnvironment.NewLine,
                DesktopEnvironment.OSVersion.ToString(), DesktopEnvironment.Locale, DesktopEnvironment.UILocale)); });
        registration.Endpoints.Add(Id + ".arguments", ExtensionJson.Default.EmptyRequest, ExtensionJson.Default.ParsedArguments,
            (_, _, token) => { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(arguments); });
        registration.Endpoints.Add(Id + ".log", ExtensionJson.Default.LogRequest, ExtensionJson.Default.Boolean,
            (request, _, token) => { token.ThrowIfCancellationRequested(); logger.Write(request.Level, request.Category, request.Message); return ValueTask.FromResult(true); });
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) => ValueTask.CompletedTask;
}

public sealed class OpenerPlugin(string id, DesktopOpener opener, ScopedFileSystem? files = null) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        registration.Endpoints.Add(Id + ".uri", ExtensionJson.Default.OpenUriRequest, ExtensionJson.Default.OpenSubmission,
            async (request, _, token) => await opener.OpenUriAsync(request.Destination, token).ConfigureAwait(false));
        if (files is not null) registration.Endpoints.Add(Id + ".file", ExtensionJson.Default.PathRequest, ExtensionJson.Default.OpenSubmission,
            async (request, _, token) => await opener.OpenFileAsync(files, request.Path, token).ConfigureAwait(false));
        if (files is not null) registration.Endpoints.Add(Id + ".reveal", ExtensionJson.Default.PathRequest, ExtensionJson.Default.RevealSubmission,
            async (request, _, token) => await opener.RevealFileAsync(files, request.Path, token).ConfigureAwait(false));
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) => ValueTask.CompletedTask;
}

internal static class PluginIds
{
    internal static string Validate(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')))
            throw new ArgumentException("Plugin IDs must be bounded ASCII names.", nameof(id));
        return id;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(PathRequest))]
[JsonSerializable(typeof(FileWriteRequest))]
[JsonSerializable(typeof(FileMoveRequest))]
[JsonSerializable(typeof(FileWatchRequest))]
[JsonSerializable(typeof(FileEntryResult[]))]
[JsonSerializable(typeof(FileMetadataResult))]
[JsonSerializable(typeof(FileMetadataResult[]))]
[JsonSerializable(typeof(FileCopyRequest))]
[JsonSerializable(typeof(FileSizeRequest))]
[JsonSerializable(typeof(FileTruncateRequest))]
[JsonSerializable(typeof(FileChange))]
[JsonSerializable(typeof(HttpRequest))]
[JsonSerializable(typeof(HttpEvent))]
[JsonSerializable(typeof(ProcessRequest))]
[JsonSerializable(typeof(ProcessResult))]
[JsonSerializable(typeof(ProcessEvent))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(SqlRequest))]
[JsonSerializable(typeof(SqlRequest[]))]
[JsonSerializable(typeof(SqlExecutionResult))]
[JsonSerializable(typeof(SqlExecutionResult[]))]
[JsonSerializable(typeof(SqlRowsResult))]
[JsonSerializable(typeof(LogRequest))]
[JsonSerializable(typeof(EnvironmentResult))]
[JsonSerializable(typeof(ParsedArguments))]
[JsonSerializable(typeof(OpenUriRequest))]
[JsonSerializable(typeof(OpenSubmission))]
[JsonSerializable(typeof(RevealSubmission))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(SocketConnectRequest))]
[JsonSerializable(typeof(SocketLease))]
[JsonSerializable(typeof(SocketSendRequest))]
[JsonSerializable(typeof(SocketMessage))]
[JsonSerializable(typeof(bool))]
internal partial class ExtensionJson : JsonSerializerContext;
