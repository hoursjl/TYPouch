using System.IO;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed class FlyingMouseClipboardCache(string defaultRoot)
{
    private const string OwnerMarker = ".typouch-cache-entry";
    private const string DeliveredMarker = ".typouch-drop-delivered";
    private static readonly TimeSpan TargetReadGrace = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _readers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _retired = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _retiredArchives = new(StringComparer.OrdinalIgnoreCase);
    private long _nextPrune;
    private readonly HashSet<string> _roots = new(StringComparer.OrdinalIgnoreCase) { defaultRoot };
    private string _root = defaultRoot;
    internal string DefaultRoot { get; } = defaultRoot;
    internal string Root { get { lock (_gate) return _root; } }

    internal void SetRoot(string root, IEnumerable<string> previousRoots)
    {
        lock (_gate)
        {
            _roots.UnionWith(previousRoots);
            _roots.Add(root);
            _root = root;
        }
    }

    internal static string ValidateRoot(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        ClipboardBundle.AssertLocalPath(root);
        // Verify write access before saving the choice.
        using var probe = new FileStream(Path.Combine(root, $".typouch-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        return root;
    }

    internal Lease Allocate()
    {
        lock (_gate)
        {
            string ancestor = _root;
            while (!Directory.Exists(ancestor))
                ancestor = Path.GetDirectoryName(ancestor) ?? throw new DirectoryNotFoundException(_root);
            ClipboardBundle.AssertLocalPath(ancestor);
            string path = Path.Combine(_root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            try { using var marker = File.Create(Path.Combine(path, OwnerMarker)); }
            catch { Remove(path); throw; }
            _active.Add(path);
            if (Environment.TickCount64 >= _nextPrune)
            {
                _nextPrune = Environment.TickCount64 + 3600000;
                _ = Task.Run(Prune);
            }
            return new(this, path);
        }
    }

    private static IEnumerable<string> Walk(string path)
    {
        foreach (string item in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(item);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("缓存目录包含重解析点。");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (string child in Walk(item)) yield return child;
            }
            else yield return item;
        }
    }

    internal static void Remove(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            ClipboardBundle.AssertLocalPath(path);
            _ = Walk(path).Count();
            Directory.Delete(path, true);
        }
        catch (Exception e) when (CacheError(e)) { }
    }

    private static bool CacheError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException;

    private IEnumerable<string> Entries()
    {
        foreach (string root in _roots)
        {
            string[] entries;
            try
            {
                if (!Directory.Exists(root)) continue;
                ClipboardBundle.AssertLocalPath(root);
                entries = Directory.GetDirectories(root);
            }
            catch (Exception e) when (CacheError(e)) { continue; }
            foreach (string path in entries)
                if (Guid.TryParseExact(Path.GetFileName(path), "N", out _) &&
                    (root.Equals(DefaultRoot, StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(path, OwnerMarker))))
                    yield return path;
        }
    }

    internal long Usage()
    {
        string[] paths;
        lock (_gate) paths = Entries().ToArray();
        long bytes = 0;
        foreach (string path in paths)
        {
            try
            {
                ClipboardBundle.AssertLocalPath(path);
                foreach (string file in Walk(path)) bytes += new FileInfo(file).Length;
            }
            catch (Exception e) when (CacheError(e)) { }
        }
        return bytes;
    }

    private bool IsBusy(string path) => _active.Contains(path) || _readers.ContainsKey(path);

    internal IDisposable Hold(string path)
    {
        lock (_gate)
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("飞鼠缓存已清理或不可用。");
            _readers[path] = _readers.GetValueOrDefault(path) + 1;
            return new Reader(this, path);
        }
    }

    internal void Retire(string path)
    {
        lock (_gate)
        {
            if (IsBusy(path)) _retired.Add(path);
            else DeleteEntry(path);
        }
    }

    internal void RetireArchive(string path)
    {
        lock (_gate)
        {
            if (IsBusy(path)) _retiredArchives.Add(path);
            else DeleteArchive(path);
        }
    }

    private static void DeleteArchive(string path)
    {
        try { File.Delete(Path.Combine(path, "bundle.zip")); }
        catch (Exception e) when (CacheError(e)) { }
    }

    private void ApplyRetirement(string path)
    {
        if (IsBusy(path)) return;
        bool archive = _retiredArchives.Remove(path);
        if (_retired.Remove(path)) DeleteEntry(path);
        else if (archive) DeleteArchive(path);
    }

    private static void DeleteEntry(string path)
    {
        // Keep the ownership marker discoverable after partial deletion of locked files.
        string marker = Path.Combine(path, OwnerMarker);
        bool marked = File.Exists(marker);
        Remove(path);
        if (!marked || !Directory.Exists(path) || File.Exists(marker)) return;
        try { ClipboardBundle.AssertLocalPath(path); using var restored = File.Create(marker); }
        catch (Exception e) when (CacheError(e)) { }
    }

    private sealed class Reader(FlyingMouseClipboardCache owner, string path) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (--owner._readers[path] != 0) return;
                owner._readers.Remove(path);
                owner.ApplyRetirement(path);
            }
        }
    }

    private static bool CanDeleteDelivered(string path)
    {
        try
        {
            ClipboardBundle.AssertLocalPath(path);
            foreach (string item in Walk(path))
            {
                // Some targets keep a file open after OLE returns COPY.
                using var stream = File.Open(item, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            return true;
        }
        catch (Exception e) when (CacheError(e)) { return false; }
    }

    internal int Clean(bool expiredOnly = false)
    {
        lock (_gate)
        {
            int remaining = 0;
            foreach (string path in Entries())
            {
                if (IsBusy(path)) { remaining++; continue; }
                try
                {
                    var delivered = new FileInfo(Path.Combine(path, DeliveredMarker));
                    if (delivered.Exists)
                    {
                        if (expiredOnly && delivered.LastWriteTimeUtc + TargetReadGrace > DateTime.UtcNow) continue;
                        if (!CanDeleteDelivered(path)) { remaining++; continue; }
                    }
                    else if (expiredOnly && Directory.GetLastWriteTimeUtc(path) >= DateTime.UtcNow.AddDays(-7)) continue;
                }
                catch (Exception e) when (CacheError(e)) { remaining++; continue; }
                DeleteEntry(path);
                if (Directory.Exists(path)) remaining++;
            }
            return remaining;
        }
    }

    internal void Prune() => Clean(expiredOnly: true);

    internal void ReclaimAfterReadGrace(string path)
    {
        try { using var marker = File.Create(Path.Combine(path, DeliveredMarker)); }
        catch (Exception e) when (CacheError(e)) { }
        _ = ReclaimDeliveredAsync(path);
    }

    internal void ReclaimItemsAfterReadGrace(string path) => _ = ReclaimDeliveredAsync(path, Path.Combine(path, "items"));

    private async Task ReclaimDeliveredAsync(string path, string? items = null)
    {
        await Task.Delay(TargetReadGrace).ConfigureAwait(false);
        string target = items ?? path;
        while (Directory.Exists(target))
        {
            lock (_gate)
                if (!IsBusy(path) && CanDeleteDelivered(target))
                {
                    if (items is null) DeleteEntry(path);
                    else Remove(items);
                }
            if (!Directory.Exists(target)) return;
            await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        }
    }

    internal sealed class Lease(FlyingMouseClipboardCache owner, string path) : IDisposable
    {
        internal string Path { get; } = path;
        internal bool Keep;

        internal void DropArchive() => DeleteArchive(Path);

        internal void CompleteDelivery()
        {
            Keep = true;
            DropArchive();
            owner.ReclaimAfterReadGrace(Path);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!owner._active.Remove(Path)) return;
                if (!Keep) owner._retired.Add(Path);
                owner.ApplyRetirement(Path);
            }
        }
    }
}
