using System.Globalization;
using System.Text.Json.Serialization;

namespace NetWiv.Desktop.Extensions;

public sealed record FileOpenRequest(string Path, FileMode Mode = FileMode.Open, FileAccess Access = FileAccess.Read);
public sealed record FileHandleToken(string Token);
public sealed record FileHandleRead(string Token, int Count);
public sealed record FileHandleWrite(string Token, byte[] Data);
public sealed record FileHandleSeek(string Token, string Offset, SeekOrigin Origin = SeekOrigin.Begin);
public sealed record FileHandleLength(string Token, string Length);

/// <summary>Document-owned handles for a single host-selected filesystem. New document authority never inherits old tokens.</summary>
public sealed class FileHandlePlugin(string id, ScopedFileSystem files) : IDesktopPlugin
{
    private readonly DocumentResources<ScopedFileLease> resources = new();
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        var endpoints = registration.Endpoints;
        endpoints.Add(Id + ".open", FileHandleJson.Default.FileOpenRequest, FileHandleJson.Default.FileHandleToken,
            (request, context, token) => { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(new FileHandleToken(resources.Add(() => files.Open(request.Path, request.Mode, request.Access), context))); });
        endpoints.Add(Id + ".read", FileHandleJson.Default.FileHandleRead, FileHandleJson.Default.ByteArray,
            async (request, context, token) =>
            {
                if (request.Count is < 0 or > 65536) throw new ArgumentOutOfRangeException(nameof(request.Count));
                return await resources.Get(request.Token, context).ReadAsync(request.Count, token).ConfigureAwait(false);
            });
        endpoints.Add(Id + ".write", FileHandleJson.Default.FileHandleWrite, FileHandleJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).WriteAsync(request.Data, token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".seek", FileHandleJson.Default.FileHandleSeek, FileHandleJson.Default.String,
            async (request, context, token) => (await resources.Get(request.Token, context).SeekAsync(ParseInt64(request.Offset), request.Origin, token).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture));
        endpoints.Add(Id + ".length", FileHandleJson.Default.FileHandleToken, FileHandleJson.Default.String,
            async (request, context, token) => (await resources.Get(request.Token, context).GetLengthAsync(token).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture));
        endpoints.Add(Id + ".truncate", FileHandleJson.Default.FileHandleLength, FileHandleJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).SetLengthAsync(ParseInt64(request.Length), token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".flush", FileHandleJson.Default.FileHandleToken, FileHandleJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).FlushAsync(token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".close", FileHandleJson.Default.FileHandleToken, FileHandleJson.Default.Boolean,
            async (request, context, token) => { token.ThrowIfCancellationRequested(); await resources.RemoveAsync(request.Token, context).ConfigureAwait(false); return true; });
    }
    internal static long ParseInt64(string value) => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
        && parsed.ToString(CultureInfo.InvariantCulture) == value ? parsed : throw new ArgumentException("A canonical signed Int64 decimal string is required.");
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) => resources.DisposeAsync();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FileOpenRequest))]
[JsonSerializable(typeof(FileHandleToken))]
[JsonSerializable(typeof(FileHandleRead))]
[JsonSerializable(typeof(FileHandleWrite))]
[JsonSerializable(typeof(FileHandleSeek))]
[JsonSerializable(typeof(FileHandleLength))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
internal partial class FileHandleJson : JsonSerializerContext;
