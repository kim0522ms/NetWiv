using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace NetWiv.Desktop.Integration;

/// <summary>Trusted registration storage. Implementations must serialize cooperating registration transactions.</summary>
public interface IUserRegistrationStore
{
    IDisposable AcquireLock();
    byte[]? Read(string address);
    void Write(string address, byte[] content);
    void Delete(string address);
}

/// <summary>Per-user files and HKCU string values. The optional registry prefix isolates test registrations.</summary>
public sealed class UserRegistrationStore : IUserRegistrationStore
{
    private readonly string _stateDirectory;
    private readonly string? _originalDirectory;
    private readonly string _registryPrefix;
    private string? _receiptPath;
    public UserRegistrationStore(string? stateDirectory = null, string windowsRegistryPrefix = "")
    {
        if (stateDirectory is null)
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _originalDirectory = Path.Combine(root, PersistentIdentity.Original, "registration");
            stateDirectory = Path.Combine(root, PersistentIdentity.Neutral, "registration");
        }
        _stateDirectory = Path.GetFullPath(stateDirectory);
        if (windowsRegistryPrefix.Any(c => c is '\0' or '|' or '\r' or '\n') || windowsRegistryPrefix.StartsWith('\\'))
            throw new ArgumentException("Registry prefix must be an HKCU-relative key.", nameof(windowsRegistryPrefix));
        _registryPrefix = windowsRegistryPrefix.TrimEnd('\\');
    }

    public IDisposable AcquireLock()
    {
        if (_originalDirectory is null) return LockDirectory(_stateDirectory);
        var first = LockDirectory(_originalDirectory);
        try
        {
            var locks = new RegistrationLocks(first, LockDirectory(_stateDirectory));
            _receiptPath = null;
            return locks;
        }
        catch { first.Dispose(); throw; }
    }

    private sealed class RegistrationLocks(FileStream first, FileStream second) : IDisposable
    {
        public void Dispose()
        {
            try { second.Dispose(); }
            finally { first.Dispose(); }
        }
    }

    private static FileStream LockDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory, privateMode);
            if ((File.GetUnixFileMode(directory) & ~privateMode) != 0) throw new UnauthorizedAccessException("Registration state directory must be private to the current user.");
        }
        else Directory.CreateDirectory(directory);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(directory, "registration.lock"), options);
    }

    public byte[]? Read(string address)
    {
        if (address.StartsWith("registry:", StringComparison.Ordinal))
        { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Registry registration is Windows-only."); return ReadRegistry(address); }
        var path = ResolveFile(address);
        if (!File.Exists(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 2 * 1024 * 1024) throw new InvalidDataException("Registration artifact exceeds the size limit.");
        var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes); return bytes;
    }

    public void Write(string address, byte[] content)
    {
        if (content.Length > 2 * 1024 * 1024) throw new InvalidDataException("Registration artifact exceeds the size limit.");
        if (address.StartsWith("registry:", StringComparison.Ordinal))
        { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Registry registration is Windows-only."); WriteRegistry(address, content); return; }
        var path = ResolveFile(address);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temporary, options)) { output.Write(content); output.Flush(flushToDisk: true); }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Delete(string address)
    {
        if (address.StartsWith("registry:", StringComparison.Ordinal))
        { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Registry registration is Windows-only."); DeleteRegistry(address); return; }
        File.Delete(ResolveFile(address));
    }

    private string ResolveFile(string address)
    {
        if (address.StartsWith("state:", StringComparison.Ordinal))
        {
            var name = address[6..];
            if (name.Length == 0 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-'))
                throw new ArgumentException("Invalid registration state address.");
            var current = Path.Combine(_stateDirectory, name);
            if (_originalDirectory is null) return current;
            if (_receiptPath is not null && Path.GetFileName(_receiptPath) == name) return _receiptPath;
            var original = Path.Combine(_originalDirectory, name);
            if (!File.Exists(original)) return current;
            if (File.Exists(current)) throw new IOException("Conflicting registration receipts. Resolve ownership before modifying the registration.");
            // Keep the original receipt in place, under both locks, including on rollback.
            return _receiptPath = original;
        }
        if (!address.StartsWith("file:", StringComparison.Ordinal) || !Path.IsPathFullyQualified(address[5..]))
            throw new ArgumentException("Invalid registration file address.");
        return Path.GetFullPath(address[5..]);
    }

    private string RegistryPath(string address, out string valueName)
    {
        var parts = address[9..].Split('|');
        if (parts.Length != 2 || !parts[0].StartsWith("Software\\", StringComparison.Ordinal) || parts.Any(p => p.Contains('\0')))
            throw new ArgumentException("Invalid registration registry address.");
        valueName = parts[1];
        return _registryPrefix.Length == 0 ? parts[0] : _registryPrefix + "\\" + parts[0];
    }

    [SupportedOSPlatform("windows")]
    private byte[]? ReadRegistry(string address)
    {
        var path = RegistryPath(address, out var value);
        using var key = Registry.CurrentUser.OpenSubKey(path);
        var existing = key?.GetValue(value, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (existing is null) return null;
        if (existing is not string text || key!.GetValueKind(value) != RegistryValueKind.String)
            throw new IOException("An incompatible registry value occupies the registration address.");
        return Encoding.UTF8.GetBytes(text);
    }

    [SupportedOSPlatform("windows")]
    private void WriteRegistry(string address, byte[] content)
    {
        var path = RegistryPath(address, out var value);
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
        key.SetValue(value, new UTF8Encoding(false, true).GetString(content), RegistryValueKind.String);
    }

    [SupportedOSPlatform("windows")]
    private void DeleteRegistry(string address)
    {
        var path = RegistryPath(address, out var value);
        using (var key = Registry.CurrentUser.OpenSubKey(path, writable: true)) key?.DeleteValue(value, false);
        // Remove only empty keys, stopping before any shared registry parent.
        while (path.Contains('\\'))
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path))
                if (key is null || key.SubKeyCount != 0 || key.ValueCount != 0) break;
            var split = path.LastIndexOf('\\');
            using var parent = Registry.CurrentUser.OpenSubKey(path[..split], writable: true);
            parent?.DeleteSubKey(path[(split + 1)..], false);
            path = path[..split];
            if (path == "Software" || path == _registryPrefix) break;
        }
    }

}
