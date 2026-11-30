namespace Stratum.Engine.IO;

internal enum FileSystemOperation
{
    CreateDirectory,
    Exists,
    Create,
    Open,
    Read,
    Write,
    Truncate,
    Flush,
    Rename,
    Delete,
    List,
    SyncDirectory,
    Lock,
}

internal enum FaultTiming
{
    Before,
    After,
}

/// <summary>Per-file ordered write persistence; the next write may be torn or leave a zero-filled extent.</summary>
/// <remarks>PersistedWrites counts writes and truncations since the last flush. Null with a torn prefix
/// persists all operations preceding the final pending operation; null without tearing persists none.
/// Pages contains zero-based page indices and overrides seeded selection for this file.</remarks>
internal sealed record FileCrashOptions(int? PersistedWrites = null, int TornWriteBytes = 0,
    bool ZeroFillExtent = false, IReadOnlySet<int>? Pages = null);

/// <summary>Deterministic damage to data and namespace operations not protected by successful syncs.</summary>
/// <remarks>Files selects damage per full path; omitted files lose unsynced data. Without Files,
/// TargetPath limits the global data settings. DirectoryOperations selects zero-based indices since
/// each directory's last sync, applied in original order. An empty set loses every pending operation.
/// Reordered selections use Seed and ordinal path ordering. Flushed bytes are never discarded.</remarks>
internal sealed record CrashOptions(int TornWriteBytes = 0, bool ReorderUnsyncedPages = false, int PageSize = 4096,
    int Seed = 0, string? TargetPath = null, IReadOnlyDictionary<string, FileCrashOptions>? Files = null,
    IReadOnlyDictionary<string, IReadOnlySet<int>>? DirectoryOperations = null, bool ReorderDirectoryOperations = false);

/// <summary>A distinguishable abrupt-stop error; every handle from before the crash is invalidated.</summary>
internal sealed class SimulatedCrashException : IOException
{
    internal SimulatedCrashException() : base("Simulated storage crash.")
    {
    }
}

internal readonly record struct FileSystemBoundary(FileSystemOperation Operation, FaultTiming Timing, string Path);

/// <summary>
/// Models inodes independently from names: file flushes persist inode bytes, directory syncs persist
/// name-to-inode mappings, and open handles survive rename/unlink until disposal or a simulated crash.
/// This model uses Unix namespace persistence, the stricter explicit ordering used by callers on all platforms.
/// </summary>
internal sealed class InMemoryFileSystem : IFileSystem
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MemoryDirectory> _directories = new(StringComparer.Ordinal);
    private readonly HashSet<MemoryNode> _nodes = [];
    private readonly HashSet<string> _locks = new(StringComparer.Ordinal);
    private readonly List<FileSystemBoundary> _boundaries = [];
    private readonly HashSet<string> _durableDirectories = new(StringComparer.Ordinal);
    private Fault? _fault;
    private int _epoch;

    /// <summary>Captures a database lifetime; a crash permanently rejects its namespace operations.</summary>
    internal IFileSystem CreateCrashSession()
    {
        lock (_gate) { return new CrashSession(this, _epoch); }
    }

    private sealed class CrashSession(InMemoryFileSystem owner, int epoch) : IFileSystem
    {
        private object Gate => owner._gate;

        private void Check()
        {
            if (epoch != owner._epoch) { throw new SimulatedCrashException(); }
        }

        private T Run<T>(Func<T> action)
        {
            lock (owner._gate)
            {
                Check();
                return action();
            }
        }

        private void Run(Action action) => Run(() => { action(); return true; });
        public void CreateDirectory(string path) => Run(() => owner.CreateDirectory(path));
        public bool FileExists(string path) => Run(() => owner.FileExists(path));
        public IRandomAccessFile CreateFile(string path) => Run(() => new SessionFile(this, owner.CreateFile(path)));
        public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false) => Run(() => new SessionFile(this, owner.OpenFile(path, writable, inspection)));
        public void RenameFile(string source, string destination, bool replace = false) => Run(() => owner.RenameFile(source, destination, replace));
        public void DeleteFile(string path) => Run(() => owner.DeleteFile(path));
        public string[] ListFiles(string directory) => Run(() => owner.ListFiles(directory));
        public void SyncDirectory(string directory) => Run(() => owner.SyncDirectory(directory));
        public IDisposable AcquireLock(string directory, bool readOnly = false) => Run(() => owner.AcquireLock(directory, readOnly));

        private sealed class SessionFile(CrashSession session, IRandomAccessFile file) : IRandomAccessFile
        {
            public long Length => session.Run(() => file.Length);
            public int Read(Span<byte> destination, long offset)
            {
                lock (session.Gate) { session.Check(); return file.Read(destination, offset); }
            }
            public void Write(ReadOnlySpan<byte> source, long offset)
            {
                lock (session.Gate) { session.Check(); file.Write(source, offset); }
            }
            public void SetLength(long length) => session.Run(() => file.SetLength(length));
            public void FlushToDisk() => session.Run(file.FlushToDisk);
            public void Dispose() => file.Dispose();
        }
    }

    internal bool WriteThroughRenames { get; init; }

    internal int NodeCount
    {
        get
        {
            lock (_gate)
            {
                return _nodes.Count;
            }
        }
    }

    internal void ClearBoundaries()
    {
        lock (_gate)
        {
            _boundaries.Clear();
        }
    }

    internal FileSystemBoundary[] Boundaries
    {
        get
        {
            lock (_gate)
            {
                return [.. _boundaries];
            }
        }
    }

    /// <summary>Injects one error or crash at the selected occurrence, relative to this call.</summary>
    internal void InjectFault(FileSystemOperation operation, int occurrence = 1,
        FaultTiming timing = FaultTiming.Before, bool crash = false, CrashOptions? damage = null, Func<string, bool>? pathPredicate = null, bool discardUnsyncedOnFlushFailure = false, Func<CrashOptions>? crashDamageFactory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        ValidateDamage(damage);
        lock (_gate)
        {
            _fault = new Fault(operation, occurrence, timing, crash, damage ?? new CrashOptions(), pathPredicate, discardUnsyncedOnFlushFailure, crashDamageFactory);
        }
    }

    internal void ClearFault()
    {
        lock (_gate)
        {
            _fault = null;
        }
    }

    internal void Crash(CrashOptions? damage = null)
    {
        ValidateDamage(damage);
        lock (_gate)
        {
            CrashCore(damage ?? new CrashOptions());
        }
    }

    public void CreateDirectory(string path)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.CreateDirectory, path);
            string full = Normalize(path);
            if (!_directories.ContainsKey(full))
            {
                string? parent = Path.GetDirectoryName(full);
                if (parent is null)
                {
                    _directories.Add(full, new MemoryDirectory());
                    _durableDirectories.Add(full);
                }
                else
                {
                    CreateDirectory(parent);
                    _directories.Add(full, new MemoryDirectory());
                    SyncDirectory(parent);
                }
            }

            After(FileSystemOperation.CreateDirectory, path, boundary);
        }
    }

    public bool FileExists(string path)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.Exists, path);
            Split(path, out string directory, out string name);
            bool exists = _directories.TryGetValue(directory, out MemoryDirectory? parent) && parent.Entries.ContainsKey(name);
            After(FileSystemOperation.Exists, path, boundary);
            return exists;
        }
    }

    public IRandomAccessFile CreateFile(string path)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.Create, path);
            Split(path, out string directory, out string name);
            MemoryDirectory parent = GetDirectory(directory);
            CheckLock(directory, name);
            if (parent.Entries.ContainsKey(name))
            {
                throw new IOException("The file already exists.");
            }

            var node = new MemoryNode { Path = Normalize(path) };
            _nodes.Add(node);
            parent.Entries.Add(name, node);
            parent.Pending.Add(new NamespaceChange(null, name, node));
            var handle = new MemoryFile(this, node, writable: true, _epoch);
            node.Handles.Add(handle);
            CompleteOpen(FileSystemOperation.Create, path, handle, boundary);
            return handle;
        }
    }

    public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.Open, path);
            Split(path, out string directory, out string name);
            CheckLock(directory, name);
            MemoryNode node = FindNode(directory, name);
            foreach (MemoryFile existing in node.Handles)
            {
                if (writable && existing.Writable)
                {
                    throw new IOException("The file's sharing mode prohibits this open.");
                }
            }

            var handle = new MemoryFile(this, node, writable, _epoch);
            node.Handles.Add(handle);
            CompleteOpen(FileSystemOperation.Open, path, handle, boundary);
            return handle;
        }
    }

    public void RenameFile(string source, string destination, bool replace = false)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.Rename, destination);
            Split(source, out string sourceDirectory, out string sourceName);
            Split(destination, out string destinationDirectory, out string destinationName);
            if (!string.Equals(sourceDirectory, destinationDirectory, StringComparison.Ordinal))
            {
                throw new IOException("Database file renames must stay within one directory.");
            }

            ProtectLockName(sourceName);
            ProtectLockName(destinationName);
            MemoryDirectory directory = GetDirectory(sourceDirectory);
            MemoryNode node = FindNode(sourceDirectory, sourceName);
            if (!string.Equals(sourceName, destinationName, StringComparison.Ordinal))
            {
                if (!replace && directory.Entries.ContainsKey(destinationName))
                {
                    throw new IOException("The destination already exists.");
                }

                directory.Entries[destinationName] = node;
                directory.Entries.Remove(sourceName);
                node.Path = Normalize(destination);
                var change = new NamespaceChange(sourceName, destinationName, node);
                directory.Pending.Add(change);
                if (WriteThroughRenames)
                {
                    foreach (NamespaceChange pending in directory.Pending)
                    {
                        ApplyNamespace(directory.DurableEntries, pending);
                    }

                    directory.Pending.Clear();
                }

                PruneNodes();
            }

            After(FileSystemOperation.Rename, destination, boundary);
        }
    }

    public void DeleteFile(string path)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.Delete, path);
            Split(path, out string directory, out string name);
            ProtectLockName(name);
            MemoryDirectory parent = GetDirectory(directory);
            if (parent.Entries.Remove(name))
            {
                parent.Pending.Add(new NamespaceChange(name, null, null));
            }

            PruneNodes();
            After(FileSystemOperation.Delete, path, boundary);
        }
    }

    public string[] ListFiles(string directory)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.List, directory);
            string normalized = Normalize(directory);
            MemoryDirectory parent = GetDirectory(normalized);
            string[] result = new string[parent.Entries.Count];
            int index = 0;
            foreach (string name in parent.Entries.Keys)
            {
                result[index++] = Path.Combine(normalized, name);
            }

            Array.Sort(result, StringComparer.Ordinal);
            After(FileSystemOperation.List, directory, boundary);
            return result;
        }
    }

    public void SyncDirectory(string directory)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.SyncDirectory, directory);
            MemoryDirectory parent = GetDirectory(Normalize(directory));
            parent.DurableEntries = new Dictionary<string, MemoryNode>(parent.Entries, StringComparer.Ordinal);
            parent.Pending.Clear();
            foreach (string child in _directories.Keys)
            {
                if (string.Equals(Path.GetDirectoryName(child), Normalize(directory), StringComparison.Ordinal))
                {
                    _durableDirectories.Add(child);
                }
            }

            PruneNodes();
            After(FileSystemOperation.SyncDirectory, directory, boundary);
        }
    }

    public IDisposable AcquireLock(string directory, bool readOnly = false)
    {
        lock (_gate)
        {
            using BoundaryScope boundary = Before(FileSystemOperation.Lock, directory);
            string normalized = Normalize(directory);
            MemoryDirectory parent = GetDirectory(normalized);
            if (_locks.Contains(normalized))
            {
                throw new DatabaseLockedException("The database directory is already open.");
            }

            if (!parent.Entries.TryGetValue("LOCK", out MemoryNode? node))
            {
                if (readOnly)
                {
                    throw new FileNotFoundException("Read-only database open requires an existing lock file.");
                }

                node = new MemoryNode { Path = Path.Combine(normalized, "LOCK") };
                _nodes.Add(node);
                parent.Entries.Add("LOCK", node);
                parent.Pending.Add(new NamespaceChange(null, "LOCK", node));
            }

            if (node.Handles.Count != 0)
            {
                throw new DatabaseLockedException("The database lock file is already open.");
            }

            _locks.Add(normalized);
            var handle = new MemoryLock(this, normalized, _epoch);
            CompleteOpen(FileSystemOperation.Lock, directory, handle, boundary);
            return handle;
        }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static void Split(string path, out string directory, out string name)
    {
        string normalized = Path.GetFullPath(path);
        directory = Path.GetDirectoryName(normalized) ?? throw new ArgumentException("A file path is required.", nameof(path));
        name = Path.GetFileName(normalized);
        ArgumentException.ThrowIfNullOrEmpty(name, nameof(path));
    }

    private static void ProtectLockName(string name)
    {
        if (PhysicalFileSystem.IsLockName(name))
        {
            throw new IOException("The database lock file must never be removed or renamed.");
        }
    }

    private void CheckLock(string directory, string name)
    {
        if (PhysicalFileSystem.IsLockName(name) && _locks.Contains(directory))
        {
            throw new IOException("The database lock file is held exclusively.");
        }
    }

    private MemoryDirectory GetDirectory(string path) => _directories.TryGetValue(path, out MemoryDirectory? directory)
        ? directory : throw new DirectoryNotFoundException("The directory does not exist.");

    private MemoryNode FindNode(string directory, string name) => GetDirectory(directory).Entries.TryGetValue(name, out MemoryNode? node)
        ? node : throw new FileNotFoundException("The file does not exist.");

    private BoundaryScope Before(FileSystemOperation operation, string path, MemoryNode? node = null)
    {
        path = Normalize(path);
        _boundaries.Add(new FileSystemBoundary(operation, FaultTiming.Before, path));
        Fault? selected = null;
        if (_fault is { } fault && fault.Operation == operation && fault.Remaining > 0 && (fault.PathPredicate?.Invoke(path) ?? true)
            && --fault.Remaining == 0)
        {
            selected = fault;
            if (fault.Timing == FaultTiming.Before)
            {
                ThrowFault(fault, node);
            }
        }

        return new BoundaryScope(this, selected);
    }

    private void After(FileSystemOperation operation, string path, BoundaryScope boundary, MemoryNode? node = null)
    {
        path = Normalize(path);
        _boundaries.Add(new FileSystemBoundary(operation, FaultTiming.After, path));
        if (boundary.Selected is { Timing: FaultTiming.After } fault && ReferenceEquals(_fault, fault))
        {
            ThrowFault(fault, node);
        }
    }

    private sealed class BoundaryScope(InMemoryFileSystem owner, Fault? selected) : IDisposable
    {
        internal Fault? Selected { get; } = selected;

        public void Dispose()
        {
            // A selected operation that failed cannot leave a silently exhausted fault armed.
            if (Selected is not null && ReferenceEquals(owner._fault, Selected))
            {
                owner._fault = null;
            }
        }
    }

    private void CompleteOpen(FileSystemOperation operation, string path, IDisposable handle, BoundaryScope boundary)
    {
        try
        {
            After(operation, path, boundary);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void ThrowFault(Fault fault, MemoryNode? node)
    {
        _fault = null;
        if (fault.DiscardUnsyncedOnFlushFailure && fault.Operation == FileSystemOperation.Flush && node is not null)
        {
            node.Bytes = (byte[])node.Durable.Clone();
            node.Pending.Clear();
        }

        if (fault.Crash)
        {
            CrashCore(fault.CrashDamageFactory?.Invoke() ?? fault.Damage);
            throw new SimulatedCrashException();
        }

        throw new IOException("Injected storage failure.");
    }

    private static void ValidateDamage(CrashOptions? damage)
    {
        if (damage is not null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(damage.TornWriteBytes);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(damage.PageSize);
            if (damage.Files is not null)
            {
                foreach (FileCrashOptions plan in damage.Files.Values)
                {
                    ArgumentOutOfRangeException.ThrowIfNegative(plan.TornWriteBytes);
                    if (plan.PersistedWrites is int count) { ArgumentOutOfRangeException.ThrowIfNegative(count); }
                    if (plan.Pages is not null)
                    {
                        foreach (int page in plan.Pages) { ArgumentOutOfRangeException.ThrowIfNegative(page); }
                    }
                }
            }
        }
    }

    private static void ApplyNamespace(Dictionary<string, MemoryNode> entries, NamespaceChange change)
    {
        if (change.Removed is not null)
        {
            entries.Remove(change.Removed);
        }

        if (change.Added is not null && change.Node is not null)
        {
            entries[change.Added] = change.Node;
        }
    }

    private void PruneNodes()
    {
        var referenced = new HashSet<MemoryNode>();
        foreach (MemoryDirectory directory in _directories.Values)
        {
            referenced.UnionWith(directory.Entries.Values);
            referenced.UnionWith(directory.DurableEntries.Values);
            foreach (NamespaceChange change in directory.Pending)
            {
                if (change.Node is not null) { referenced.Add(change.Node); }
            }
        }

        _nodes.RemoveWhere(node => node.Handles.Count == 0 && !referenced.Contains(node));
    }

    private static void ApplyWrite(ref byte[] bytes, PendingWrite write, int count, bool zeroFillExtent)
    {
        if (write.Length is int length)
        {
            Array.Resize(ref bytes, length);
            return;
        }

        int end = checked(write.Offset + (zeroFillExtent ? write.Bytes.Length : count));
        if (end > bytes.Length) { Array.Resize(ref bytes, end); }
        write.Bytes.AsSpan(0, count).CopyTo(bytes.AsSpan(write.Offset));
    }

    private static int MixPageSeed(int seed)
    {
        // SplitMix64 avalanches adjacent seeds before the first page selection.
        unchecked
        {
            ulong mixed = (ulong)(long)seed + 0x9E3779B97F4A7C15UL;
            mixed = (mixed ^ (mixed >> 30)) * 0xBF58476D1CE4E5B9UL;
            mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EBUL;
            mixed ^= mixed >> 31;
            return (int)(mixed ^ (mixed >> 32));
        }
    }

    private void CrashCore(CrashOptions damage)
    {
        var random = new Random(damage.Seed);
        var pageRandom = new Random(MixPageSeed(damage.Seed));
        foreach (MemoryNode node in _nodes.OrderBy(node => node.Path, StringComparer.Ordinal))
        {
            byte[] recovered = (byte[])node.Durable.Clone();
            bool selected = damage.TargetPath is null || Normalize(damage.TargetPath) == node.Path;
            FileCrashOptions? plan = null;
            if (damage.Files is not null)
            {
                foreach (KeyValuePair<string, FileCrashOptions> pair in damage.Files)
                {
                    if (Normalize(pair.Key) == node.Path) { plan = pair.Value; break; }
                }

                selected = plan is not null;
            }

            if (selected)
            {
                int torn = plan?.TornWriteBytes ?? damage.TornWriteBytes;
                int prefix = Math.Min(plan?.PersistedWrites ?? (torn > 0 ? Math.Max(0, node.Pending.Count - 1) : 0), node.Pending.Count);
                for (int index = 0; index < prefix; index++)
                {
                    PendingWrite write = node.Pending[index];
                    ApplyWrite(ref recovered, write, write.Bytes.Length, false);
                }

                if (prefix < node.Pending.Count && (torn > 0 || plan?.ZeroFillExtent == true))
                {
                    PendingWrite write = node.Pending[prefix];
                    ApplyWrite(ref recovered, write, Math.Min(torn, write.Bytes.Length), plan?.ZeroFillExtent == true);
                }

                if (damage.ReorderUnsyncedPages || plan?.Pages is not null)
                {
                    for (int page = 0; (long)page * damage.PageSize < node.Bytes.Length; page++)
                    {
                        if (!(plan?.Pages?.Contains(page) ?? pageRandom.Next(2) == 1)) { continue; }
                        int offset = checked(page * damage.PageSize);
                        int count = Math.Min(damage.PageSize, node.Bytes.Length - offset);
                        if (offset + count > recovered.Length) { Array.Resize(ref recovered, offset + count); }
                        node.Bytes.AsSpan(offset, count).CopyTo(recovered.AsSpan(offset));
                    }
                }
            }

            node.Bytes = recovered;
            node.Durable = (byte[])recovered.Clone();
            node.Pending.Clear();
            node.Handles.Clear();
        }

        foreach (KeyValuePair<string, MemoryDirectory> pair in _directories.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            MemoryDirectory directory = pair.Value;
            IReadOnlySet<int>? operations = null;
            if (damage.DirectoryOperations is not null)
            {
                foreach (KeyValuePair<string, IReadOnlySet<int>> selection in damage.DirectoryOperations)
                {
                    if (Normalize(selection.Key) == pair.Key) { operations = selection.Value; break; }
                }
            }

            for (int index = 0; index < directory.Pending.Count; index++)
            {
                if (operations?.Contains(index) ?? (damage.ReorderDirectoryOperations && random.Next(2) == 1))
                {
                    ApplyNamespace(directory.DurableEntries, directory.Pending[index]);
                }
            }

            directory.Entries = new Dictionary<string, MemoryNode>(directory.DurableEntries, StringComparer.Ordinal);
            directory.Pending.Clear();
        }

        foreach (string path in _directories.Keys.Where(path => !_durableDirectories.Contains(path)).ToArray())
        {
            _directories.Remove(path);
        }

        _locks.Clear();
        _fault = null;
        _epoch++;
        PruneNodes();
    }

    private sealed record NamespaceChange(string? Removed, string? Added, MemoryNode? Node);

    private sealed class MemoryDirectory
    {
        internal List<NamespaceChange> Pending { get; } = [];
        internal Dictionary<string, MemoryNode> Entries { get; set; } = new(StringComparer.Ordinal);
        internal Dictionary<string, MemoryNode> DurableEntries { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class MemoryNode
    {
        internal byte[] Bytes = [];
        internal byte[] Durable = [];
        internal required string Path { get; set; }
        internal List<PendingWrite> Pending { get; } = [];
        internal HashSet<MemoryFile> Handles { get; } = [];
    }

    private sealed record PendingWrite(int Offset, byte[] Bytes, int? Length = null);

    private sealed class Fault(FileSystemOperation operation, int remaining, FaultTiming timing, bool crash, CrashOptions damage, Func<string, bool>? pathPredicate, bool discardUnsyncedOnFlushFailure, Func<CrashOptions>? crashDamageFactory)
    {
        internal Func<CrashOptions>? CrashDamageFactory { get; } = crashDamageFactory;
        internal Func<string, bool>? PathPredicate { get; } = pathPredicate;
        internal bool DiscardUnsyncedOnFlushFailure { get; } = discardUnsyncedOnFlushFailure;
        internal FileSystemOperation Operation { get; } = operation;
        internal int Remaining { get; set; } = remaining;
        internal FaultTiming Timing { get; } = timing;
        internal bool Crash { get; } = crash;
        internal CrashOptions Damage { get; } = damage;
    }

    private sealed class MemoryFile(InMemoryFileSystem owner, MemoryNode node, bool writable, int epoch) : IRandomAccessFile
    {
        private bool _disposed;
        internal bool Writable { get; } = writable;

        public long Length
        {
            get
            {
                lock (owner._gate)
                {
                    Validate();
                    return node.Bytes.Length;
                }
            }
        }

        public int Read(Span<byte> destination, long offset)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            lock (owner._gate)
            {
                Validate();
                using BoundaryScope boundary = owner.Before(FileSystemOperation.Read, node.Path);
                int count = (int)Math.Min(destination.Length, Math.Max(0, node.Bytes.Length - offset));
                if (count > 0)
                {
                    node.Bytes.AsSpan((int)offset, count).CopyTo(destination);
                }

                owner.After(FileSystemOperation.Read, node.Path, boundary);
                return count;
            }
        }

        public void Write(ReadOnlySpan<byte> source, long offset)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            int end = checked((int)checked(offset + source.Length));
            lock (owner._gate)
            {
                ValidateMutation();
                using BoundaryScope boundary = owner.Before(FileSystemOperation.Write, node.Path);
                if (!source.IsEmpty)
                {
                    if (end > node.Bytes.Length)
                    {
                        Array.Resize(ref node.Bytes, end);
                    }

                    source.CopyTo(node.Bytes.AsSpan((int)offset));
                    node.Pending.Add(new PendingWrite((int)offset, source.ToArray()));
                }

                owner.After(FileSystemOperation.Write, node.Path, boundary);
            }
        }

        public void SetLength(long length)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            int count = checked((int)length);
            lock (owner._gate)
            {
                ValidateMutation();
                using BoundaryScope boundary = owner.Before(FileSystemOperation.Truncate, node.Path);
                Array.Resize(ref node.Bytes, count);
                node.Pending.Add(new PendingWrite(0, [], count));
                owner.After(FileSystemOperation.Truncate, node.Path, boundary);
            }
        }

        public void FlushToDisk()
        {
            lock (owner._gate)
            {
                ValidateMutation();
                using BoundaryScope boundary = owner.Before(FileSystemOperation.Flush, node.Path, node);
                node.Durable = (byte[])node.Bytes.Clone();
                node.Pending.Clear();
                owner.After(FileSystemOperation.Flush, node.Path, boundary, node);
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                _disposed = true;
                node.Handles.Remove(this);
                owner.PruneNodes();
            }
        }

        private void Validate() => ObjectDisposedException.ThrowIf(_disposed || epoch != owner._epoch, this);

        private void ValidateMutation()
        {
            Validate();
            if (!Writable)
            {
                throw new UnauthorizedAccessException("The file handle is read-only.");
            }
        }
    }

    private sealed class MemoryLock(InMemoryFileSystem owner, string directory, int epoch) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!_disposed && epoch == owner._epoch)
                {
                    owner._locks.Remove(directory);
                }

                _disposed = true;
            }
        }
    }
}
