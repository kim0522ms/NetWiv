using System.Security.Cryptography;

namespace NetWiv.Desktop;

public enum UpdateState { Checking, NotAvailable, Available, Downloading, Downloaded, Installing, Cancelled, Error }

public sealed record UpdateStatus(UpdateState State, UpdateRelease? Release = null, long BytesReceived = 0, Exception? Error = null);

/// <summary>One updater per application. Register with DesktopApplicationBuilder.Updater for automatic checks and installation.</summary>
public sealed class DesktopUpdater
{
    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false, MaxAutomaticRedirections = 5 });
    private readonly HttpClient client;
    private readonly string applicationId;
    private readonly Version current;
    private readonly Uri feed;
    private readonly string publicKey;
    private readonly string cache;
    private readonly string? originalCache;
    private readonly Action<string>? launch;
    private readonly string resultPath;
    private sealed record SignedUpdate(UpdateRelease Release, byte[] Feed);
    private readonly SemaphoreSlim operation = new(1, 1);
    private volatile SignedUpdate? available;
    private volatile SignedUpdate? downloaded;
    private volatile SignedUpdate? installRequested;

    public DesktopUpdater(string applicationId, Version currentVersion, Uri feed, string publicKeyPem)
        : this(applicationId, currentVersion, feed, publicKeyPem, Client,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create), PersistentIdentity.Neutral, "Updates"), null,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), PersistentIdentity.Original, "Updates")) { }

    internal DesktopUpdater(string applicationId, Version currentVersion, Uri feed, string publicKeyPem,
        HttpClient client, string cache, Action<string>? launch, string? originalCache = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        ArgumentNullException.ThrowIfNull(currentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);
        if (!feed.IsAbsoluteUri || feed.Scheme != Uri.UriSchemeHttps || feed.UserInfo.Length != 0)
            throw new ArgumentException("An HTTPS feed is required.", nameof(feed));
        this.applicationId = applicationId;
        current = currentVersion;
        this.feed = feed;
        publicKey = publicKeyPem;
        this.client = client;
        if (!Path.IsPathFullyQualified(cache)) throw new InvalidOperationException("A local update directory is required.");
        this.cache = cache;
        resultPath = Path.Combine(cache, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(applicationId))) + ".result");
        this.originalCache = originalCache;
        this.launch = launch;
    }

    /// <summary>Null disables background checks. Otherwise check immediately and repeat at this interval.</summary>
    public TimeSpan? CheckInterval
    {
        get => checkInterval;
        init
        {
            if (value?.TotalMilliseconds is < 1 or > 4294967294) throw new ArgumentOutOfRangeException(nameof(value));
            checkInterval = value;
        }
    }
    private readonly TimeSpan? checkInterval;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public bool AutoDownload { get; init; } = true;
    public bool AutoInstallOnQuit { get; init; } = true;
    public UpdateRelease? Downloaded => downloaded?.Release;
    /// <summary>Last installer outcome, including updates that completed after this app exited.</summary>
    public UpdateInstallation? LastInstallation => DesktopUpdateInstaller.Read(resultPath);

    internal void ConfirmStartup()
    {
        if (LastInstallation is not { State: UpdateInstallationState.Installed } result || result.Version != current) return;
        try { DesktopUpdateInstaller.Write(resultPath, result with { State = UpdateInstallationState.Started }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Report(e); }
    }

    public event Action<UpdateStatus>? StatusChanged;

    public async Task<UpdateRelease?> CheckForUpdatesAsync(CancellationToken token = default)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            StatusChanged?.Invoke(new(UpdateState.Checking));
            var update = await ReadFeedAsync(token).ConfigureAwait(false);
            var release = update.Release;
            if (release.Version <= current || (Downloaded is { } ready && release.Version < ready.Version))
            {
                available = null;
                StatusChanged?.Invoke(new(UpdateState.NotAvailable));
                return null;
            }
            available = update;
            StatusChanged?.Invoke(new(UpdateState.Available, release));
            if (AutoDownload && release != Downloaded) await DownloadAsync(update, token).ConfigureAwait(false);
            return release;
        }
        catch (Exception error) { Report(error); throw; }
        finally { operation.Release(); }
    }

    private async Task<SignedUpdate> ReadFeedAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await client.GetAsync(feed, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[65537];
        var length = await input.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token).ConfigureAwait(false);
        if (length == buffer.Length) throw new InvalidDataException("Update feed exceeds 64 KiB.");
        var signed = buffer[..length];
        return new(UpdateRelease.Verify(signed, publicKey, applicationId), signed);
    }

    public async Task DownloadUpdateAsync(CancellationToken token = default)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var update = available ?? throw new InvalidOperationException("Check for an available update first.");
            if (update.Release != Downloaded) await DownloadAsync(update, token).ConfigureAwait(false);
        }
        catch (Exception error) { Report(error); throw; }
        finally { operation.Release(); }
    }

    private void Report(Exception error) =>
        StatusChanged?.Invoke(new(error is OperationCanceledException ? UpdateState.Cancelled : UpdateState.Error, Error: error));

    private string Installer(UpdateRelease release) => Path.Combine(cache,
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(applicationId))) + release.Extension);

    private static void VerifyHash(UpdateRelease release, byte[] hash)
    {
        if (!Convert.ToHexString(hash).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installer SHA-256 mismatch.");
    }

    private async Task DownloadAsync(SignedUpdate update, CancellationToken token)
    {
        var release = update.Release;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        token = timeout.Token;
        Directory.CreateDirectory(cache);
        var path = Installer(release);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            var previous = originalCache is null ? null : Path.Combine(originalCache, Path.GetFileName(path));
            if (await MatchesAsync(path).ConfigureAwait(false) ||
                (previous is not null && await ImportAsync(previous).ConfigureAwait(false)))
            {
                downloaded = update;
                StatusChanged?.Invoke(new(UpdateState.Downloaded, release, release.Size));
                return;
            }

            async Task<bool> MatchesAsync(string candidate)
            {
                if (new FileInfo(candidate) is not { Exists: true } file || file.Length != release.Size) return false;
                using var input = File.OpenRead(candidate);
                var digest = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
                return Convert.ToHexString(digest).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
            }

            async Task<bool> ImportAsync(string candidate)
            {
                if (new FileInfo(candidate) is not { Exists: true } file || file.Length != release.Size) return false;
                using (var input = File.OpenRead(candidate))
                await using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    await input.CopyToAsync(copy, token).ConfigureAwait(false);
                if (!await MatchesAsync(temporary).ConfigureAwait(false))
                {
                    File.Delete(temporary);
                    return false;
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, true);
                return true;
            }
            StatusChanged?.Invoke(new(UpdateState.Downloading, release));
            using var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long size && size != release.Size)
                throw new InvalidDataException("Installer size mismatch.");
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long received = 0;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    received += count;
                    if (received > release.Size) throw new InvalidDataException("Installer exceeds declared size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    StatusChanged?.Invoke(new(UpdateState.Downloading, release, received));
                }
            }
            token.ThrowIfCancellationRequested();
            if (received != release.Size) throw new InvalidDataException("Incomplete installer.");
            VerifyHash(release, hash.GetHashAndReset());
            File.Move(temporary, path, true);
            downloaded = update;
            StatusChanged?.Invoke(new(UpdateState.Downloaded, release, received));
        }
        finally { File.Delete(temporary); }
    }

    internal async Task RunAsync(TimeSpan interval, CancellationToken token)
    {
        using var timer = new PeriodicTimer(interval, Clock);
        try
        {
            do
            {
                try { await CheckForUpdatesAsync(token).ConfigureAwait(false); }
                catch (Exception) { /* Reported via StatusChanged. Retry next tick unless stopping. */ }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void QuitAndInstall(DesktopSession session)
    {
        if (session.Updater != this) throw new InvalidOperationException("Register this updater with the application builder.");
        installRequested = downloaded ?? throw new InvalidOperationException("No verified update is ready.");
        session.RequestStop();
    }

    internal void InstallOnExit()
    {
        var requested = installRequested;
        var update = requested ?? (AutoInstallOnQuit ? downloaded : null);
        if (update is null) return;
        var release = update.Release;
        try
        {
            var path = Installer(release);
            using var file = File.OpenRead(path);
            if (file.Length != release.Size) throw new InvalidDataException("Installer size mismatch.");
            VerifyHash(release, SHA256.HashData(file));
            StatusChanged?.Invoke(new(UpdateState.Installing, release));
            if (launch is not null) launch(path);
            else
            {
                var installer = new DesktopUpdateInstaller(resultPath, current, release, publicKey, update.Feed);
                installer.Install(path, requested is not null);
            }
            installRequested = null;
            downloaded = null;
        }
        catch (Exception error) { Report(error); throw; }
    }
}
