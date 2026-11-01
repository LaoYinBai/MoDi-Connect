using System.Text.RegularExpressions;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

/// <summary>One trusted owner directory, never exported to plugins. The provider retains one instance per owner.
/// Atomic bounded file operations run outside service-registry locks. Not protection from same-user hostile code.</summary>
public sealed class FilePluginDataStore : IPluginDataStore
{
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _prepared;
    public FilePluginDataStore(string ownedDirectory)
    {
        if (!Path.IsPathFullyQualified(ownedDirectory)) throw new ArgumentException("Absolute owned data directory required");
        _root = Path.GetFullPath(ownedDirectory);
    }
    public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        key = NormalizeKey(key);
        return Operation<byte[]?>(token => {
            var path = Path.Combine(_root, key); CheckUnlinked(path);
            if (!File.Exists(path)) return null;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > PluginDataLimits.MaximumValueBytes) throw new IOException("Stored value exceeds budget");
            var result = new byte[checked((int)input.Length)]; input.ReadExactly(result);
            if (input.ReadByte() != -1) throw new IOException("Stored value changed while reading");
            token.ThrowIfCancellationRequested(); return result;
        }, cancellationToken);
    }
    public Task WriteAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
    {
        key = NormalizeKey(key);
        if (value.Length > PluginDataLimits.MaximumValueBytes) throw new ArgumentException("Value exceeds plugin data limit");
        var captured = value.ToArray();
        return Operation(token => {
            var target = Path.Combine(_root, key); CheckUnlinked(target);
            var entries = Directory.EnumerateFileSystemEntries(_root).Take(PluginDataLimits.MaximumKeys + 1).ToArray();
            long bytes = captured.Length; var count = 1;
            foreach (var entry in entries)
            {
                CheckUnlinked(entry);
                if (Directory.Exists(entry)) throw new IOException("Data contains an unexpected subdirectory");
                if (Path.GetFileName(entry) == key) continue;
                count++; bytes += new FileInfo(entry).Length;
            }
            if (count > PluginDataLimits.MaximumKeys || bytes > PluginDataLimits.MaximumStoredBytes) throw new IOException("Plugin data quota exceeded");
            var temporary = Path.Combine(_root, ".pending-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
                { output.Write(captured); output.Flush(flushToDisk: true); }
                token.ThrowIfCancellationRequested(); CheckUnlinked(target);
                File.Move(temporary, target, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return true;
        }, cancellationToken);
    }
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        key = NormalizeKey(key);
        return Operation(token => { var path = Path.Combine(_root, key); CheckUnlinked(path); token.ThrowIfCancellationRequested(); File.Delete(path); return true; }, cancellationToken);
    }
    private async Task<T> Operation<T>(Func<CancellationToken, T> action, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => {
                token.ThrowIfCancellationRequested(); CheckUnlinked(_root); Directory.CreateDirectory(_root); CheckUnlinked(_root);
                if (!_prepared)
                {
                    // Profile's native owner must have sole process ownership. Only this SDK's
                    // reserved, unselectable temporary filenames are reconciled, never user keys.
                    foreach (var path in Directory.EnumerateFiles(_root, ".pending-*").Take(129))
                    {
                        CheckUnlinked(path);
                        if (!Regex.IsMatch(Path.GetFileName(path), "\\A[.]pending-[0-9a-f]{32}\\z")) throw new IOException("Unrecognized staging entry");
                        File.Delete(path);
                    }
                    _prepared = true;
                }
                return action(token);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
    private static string NormalizeKey(string key)
    {
        if (key == null || !Regex.IsMatch(key, "\\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\\z") || key.EndsWith('.') ||
            Regex.IsMatch(key.Split('.')[0], "\\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("Expected a portable flat plugin data key", nameof(key));
        return key.ToLowerInvariant();
    }
    private static void CheckUnlinked(string path)
    {
        for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked plugin data path"); }
            catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
        }
    }
}
