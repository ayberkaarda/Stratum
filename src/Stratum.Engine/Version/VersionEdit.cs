using System.Buffers;
using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Version;

/// <summary>A DeletedFile field: remove file <see cref="Number"/> from <see cref="Level"/>.</summary>
/// <param name="Level">The level, 0 to 6.</param>
/// <param name="Number">The file number.</param>
internal readonly record struct DeletedFileEntry(int Level, ulong Number);

/// <summary>A NewFile field: add <see cref="File"/> to <see cref="Level"/>.</summary>
/// <param name="Level">The level, 0 to 6.</param>
/// <param name="File">The file.</param>
internal readonly record struct NewFileEntry(int Level, FileMetadata File);

/// <summary>A CompactPointer field: the largest internal key of the last compaction input at
/// <see cref="Level"/>.</summary>
/// <param name="Level">The level, 0 to 6.</param>
/// <param name="InternalKey">An owned, never-mutated internal key.</param>
internal readonly record struct CompactPointerEntry(int Level, ReadOnlyMemory<byte> InternalKey);

/// <summary>
/// One manifest record: a delta or a full snapshot of the version state, with the FORMAT.md 7.2 tagged encoding.
/// </summary>
/// <remarks>
/// <para>
/// The edit is a single-threaded builder. Repeated fields are kept sorted by level and then file number, so
/// <see cref="EncodeTo"/> emits the deterministic writer order of FORMAT.md 7.3 regardless of insertion order.
/// Scalar setters validate their ranges and throw argument exceptions; <see cref="Decode"/> reports the same
/// violations, and every other FORMAT.md 7.3 reader rule that does not need a version or a comparer, as
/// <see cref="StratumCorruptionException"/>.
/// </para>
/// <para>
/// A snapshot edit (<see cref="IsSnapshot"/>) must carry ComparerName, LogNumber, NextFileNumber, LastSequence and
/// PrefixExtractorName and no DeletedFile (FORMAT.md 7.4); encoding an incomplete snapshot throws
/// <see cref="InvalidOperationException"/> and decoding one is corruption.
/// </para>
/// </remarks>
internal sealed class VersionEdit
{
    /// <summary>The longest comparer or prefix extractor name in UTF-8 bytes.</summary>
    public const int MaxNameBytes = 255;

    /// <summary>The largest value of NextFileNumber: one above the largest file number.</summary>
    public const ulong MaxNextFileNumber = FileMetadata.MaxFileNumber + 1;

    private const uint TagComparerName = 1;
    private const uint TagLogNumber = 2;
    private const uint TagNextFileNumber = 3;
    private const uint TagLastSequence = 4;
    private const uint TagCompactPointer = 5;
    private const uint TagDeletedFile = 6;
    private const uint TagNewFile = 7;
    private const uint TagPrefixExtractorName = 8;
    private const uint TagSnapshotMarker = 9;
    private const int MaxInternalKeyLength = InternalKey.MaxUserKeyLength + InternalKey.TrailerSize;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly List<CompactPointerEntry> _compactPointers = [];
    private readonly List<DeletedFileEntry> _deletedFiles = [];
    private readonly List<NewFileEntry> _newFiles = [];
    private string? _comparerName;
    private string? _prefixExtractorName;
    private ulong? _logNumber;
    private ulong? _nextFileNumber;
    private ulong? _lastSequence;

    /// <summary>Gets or sets the comparer name (tag 1): 1 to 255 UTF-8 bytes, or <see langword="null"/> when
    /// absent.</summary>
    /// <exception cref="ArgumentException">The name is empty, longer than 255 UTF-8 bytes or not valid
    /// UTF-16.</exception>
    public string? ComparerName
    {
        get => _comparerName;
        set => _comparerName = value is null ? null : ValidateName(value, allowEmpty: false, nameof(value));
    }

    /// <summary>Gets or sets the log number (tag 2): the oldest WAL number that may hold data not yet in tables,
    /// 1 to 2^63 - 1, or <see langword="null"/> when absent.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is out of range.</exception>
    public ulong? LogNumber
    {
        get => _logNumber;
        set
        {
            if (value is { } number && number is 0 or > FileMetadata.MaxFileNumber)
            {
                throw new ArgumentOutOfRangeException(nameof(value), number, "A log number must be 1 to 2^63 - 1.");
            }

            _logNumber = value;
        }
    }

    /// <summary>Gets or sets the next file number (tag 3), 1 to 2^63, or <see langword="null"/> when absent.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is out of range.</exception>
    public ulong? NextFileNumber
    {
        get => _nextFileNumber;
        set
        {
            if (value is { } number && number is 0 or > MaxNextFileNumber)
            {
                throw new ArgumentOutOfRangeException(nameof(value), number, "The next file number must be 1 to 2^63.");
            }

            _nextFileNumber = value;
        }
    }

    /// <summary>Gets or sets the sequence high-water mark (tag 4), 0 to 2^56 - 1, or <see langword="null"/> when
    /// absent.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value exceeds 2^56 - 1.</exception>
    public ulong? LastSequence
    {
        get => _lastSequence;
        set
        {
            if (value is { } sequence && sequence > InternalKey.MaxSequence)
            {
                throw new ArgumentOutOfRangeException(nameof(value), sequence, "The last sequence exceeds 2^56 - 1.");
            }

            _lastSequence = value;
        }
    }

    /// <summary>Gets or sets the prefix extractor name (tag 8): 0 to 255 UTF-8 bytes, empty meaning none, or
    /// <see langword="null"/> when the field is absent.</summary>
    /// <exception cref="ArgumentException">The name is longer than 255 UTF-8 bytes or not valid UTF-16.</exception>
    public string? PrefixExtractorName
    {
        get => _prefixExtractorName;
        set => _prefixExtractorName = value is null ? null : ValidateName(value, allowEmpty: true, nameof(value));
    }

    /// <summary>Gets or sets a value indicating whether the edit carries the SnapshotMarker (tag 9).</summary>
    public bool IsSnapshot { get; set; }

    /// <summary>Gets the compact pointers in ascending level order, at most one per level.</summary>
    public IReadOnlyList<CompactPointerEntry> CompactPointers => _compactPointers;

    /// <summary>Gets the deleted files in ascending (level, number) order.</summary>
    public IReadOnlyList<DeletedFileEntry> DeletedFiles => _deletedFiles;

    /// <summary>Gets the new files in ascending (level, number) order.</summary>
    public IReadOnlyList<NewFileEntry> NewFiles => _newFiles;

    /// <summary>Gets a value indicating whether the edit has no field at all.</summary>
    public bool IsEmpty =>
        _comparerName is null && _logNumber is null && _nextFileNumber is null && _lastSequence is null
        && _prefixExtractorName is null && !IsSnapshot && _compactPointers.Count == 0 && _deletedFiles.Count == 0
        && _newFiles.Count == 0;

    /// <summary>Sets the compact pointer of <paramref name="level"/>, replacing an earlier one in this edit.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="internalKey">A valid internal key; copied.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is out of range.</exception>
    /// <exception cref="ArgumentException"><paramref name="internalKey"/> is not a valid internal key.</exception>
    public void SetCompactPointer(int level, ReadOnlySpan<byte> internalKey)
    {
        ValidateLevel(level);
        InternalKeyStatus status = InternalKey.TryParse(internalKey, out _, out _, out _);
        if (status != InternalKeyStatus.Valid)
        {
            throw new ArgumentException($"Invalid internal key: {InternalKey.Describe(status)}.", nameof(internalKey));
        }

        var entry = new CompactPointerEntry(level, internalKey.ToArray());
        int index = FindCompactPointer(level);
        if (index >= 0)
        {
            _compactPointers[index] = entry;
        }
        else
        {
            _compactPointers.Insert(~index, entry);
        }
    }

    /// <summary>Adds a DeletedFile field.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="number">The file number, 1 to 2^63 - 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">The level or number is out of range.</exception>
    /// <exception cref="ArgumentException">The same deletion was already added.</exception>
    public void AddDeletedFile(int level, ulong number)
    {
        ValidateLevel(level);
        if (number is 0 or > FileMetadata.MaxFileNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(number), number, "A file number must be 1 to 2^63 - 1.");
        }

        int index = FindDeleted(level, number);
        if (index >= 0)
        {
            throw new ArgumentException("The edit already deletes this file at this level.", nameof(number));
        }

        _deletedFiles.Insert(~index, new DeletedFileEntry(level, number));
    }

    /// <summary>Adds a NewFile field.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="file">The file.</param>
    /// <exception cref="ArgumentNullException"><paramref name="file"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The level is out of range.</exception>
    /// <exception cref="ArgumentException">The edit already adds a file with the same number.</exception>
    public void AddNewFile(int level, FileMetadata file)
    {
        ArgumentNullException.ThrowIfNull(file);
        ValidateLevel(level);
        foreach (NewFileEntry existing in _newFiles)
        {
            if (existing.File.Number == file.Number)
            {
                throw new ArgumentException("The edit already adds a file with this number.", nameof(file));
            }
        }

        int index = FindNew(level, file.Number);
        _newFiles.Insert(~index, new NewFileEntry(level, file));
    }

    /// <summary>Encodes the edit in FORMAT.md 7.3 writer order.</summary>
    /// <param name="writer">Receives the encoding; nothing is written for an empty edit.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A snapshot edit lacks a required field or deletes a
    /// file.</exception>
    public void EncodeTo(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (IsSnapshot && SnapshotDefect() is { } defect)
        {
            throw new InvalidOperationException($"Incomplete snapshot edit: {defect}.");
        }

        if (_comparerName is not null)
        {
            Varint.Write(writer, TagComparerName);
            WriteName(writer, _comparerName);
        }

        WriteNumber(writer, TagLogNumber, _logNumber);
        WriteNumber(writer, TagNextFileNumber, _nextFileNumber);
        WriteNumber(writer, TagLastSequence, _lastSequence);
        foreach (CompactPointerEntry pointer in _compactPointers)
        {
            Varint.Write(writer, TagCompactPointer);
            Varint.Write(writer, (uint)pointer.Level);
            Varint.WriteSlice(writer, pointer.InternalKey.Span);
        }

        foreach (DeletedFileEntry deleted in _deletedFiles)
        {
            Varint.Write(writer, TagDeletedFile);
            Varint.Write(writer, (uint)deleted.Level);
            Varint.Write(writer, deleted.Number);
        }

        foreach (NewFileEntry added in _newFiles)
        {
            FileMetadata file = added.File;
            Varint.Write(writer, TagNewFile);
            Varint.Write(writer, (uint)added.Level);
            Varint.Write(writer, file.Number);
            Varint.Write(writer, (ulong)file.Size);
            Varint.WriteSlice(writer, file.Smallest);
            Varint.WriteSlice(writer, file.Largest);
            Varint.Write(writer, file.SmallestSequence);
            Varint.Write(writer, file.LargestSequence);
        }

        if (_prefixExtractorName is not null)
        {
            Varint.Write(writer, TagPrefixExtractorName);
            WriteName(writer, _prefixExtractorName);
        }

        if (IsSnapshot)
        {
            Varint.Write(writer, TagSnapshotMarker);
        }
    }

    /// <summary>Encodes the edit into a new array.</summary>
    /// <returns>The encoding; empty for an empty edit.</returns>
    /// <exception cref="InvalidOperationException">A snapshot edit is incomplete.</exception>
    public byte[] Encode()
    {
        var writer = new ArrayBufferWriter<byte>(64);
        EncodeTo(writer);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>Decodes one manifest record, accepting fields in any order (FORMAT.md 7.3 reader rules).</summary>
    /// <param name="record">The logical record.</param>
    /// <param name="fileName">The relative manifest file name used in errors.</param>
    /// <param name="recordOffset">The file offset of the record, reported as the corruption offset; messages name
    /// the offset inside the record.</param>
    /// <returns>A new edit that owns copies of all decoded bytes.</returns>
    /// <exception cref="StratumCorruptionException">An unknown tag, a level outside 0..6, a repeated single
    /// field, a repeated compact pointer level, a repeated deletion, a repeated new-file number, a truncated or
    /// out-of-range body, an invalid internal key or name, or an incomplete snapshot edit.</exception>
    public static VersionEdit Decode(ReadOnlySpan<byte> record, string fileName, long recordOffset)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentOutOfRangeException.ThrowIfNegative(recordOffset);
        var edit = new VersionEdit();
        var reader = new FieldReader(record, fileName, recordOffset);
        var newFileNumbers = new HashSet<ulong>();
        while (!reader.AtEnd)
        {
            int fieldOffset = reader.Offset;
            uint tag = reader.ReadUInt32("tag");
            switch (tag)
            {
                case TagComparerName:
                    reader.RequireAbsent(edit._comparerName is null, "ComparerName", fieldOffset);
                    edit._comparerName = reader.ReadName("ComparerName", allowEmpty: false);
                    break;
                case TagLogNumber:
                    reader.RequireAbsent(edit._logNumber is null, "LogNumber", fieldOffset);
                    edit._logNumber = reader.ReadUInt64InRange("LogNumber", 1, FileMetadata.MaxFileNumber);
                    break;
                case TagNextFileNumber:
                    reader.RequireAbsent(edit._nextFileNumber is null, "NextFileNumber", fieldOffset);
                    edit._nextFileNumber = reader.ReadUInt64InRange("NextFileNumber", 1, MaxNextFileNumber);
                    break;
                case TagLastSequence:
                    reader.RequireAbsent(edit._lastSequence is null, "LastSequence", fieldOffset);
                    edit._lastSequence = reader.ReadUInt64InRange("LastSequence", 0, InternalKey.MaxSequence);
                    break;
                case TagCompactPointer:
                    {
                        int level = reader.ReadLevel();
                        byte[] key = reader.ReadInternalKey("CompactPointer key");
                        int index = edit.FindCompactPointer(level);
                        if (index >= 0)
                        {
                            throw reader.Corruption($"repeated CompactPointer for level {level}", fieldOffset);
                        }

                        edit._compactPointers.Insert(~index, new CompactPointerEntry(level, key));
                        break;
                    }

                case TagDeletedFile:
                    {
                        int level = reader.ReadLevel();
                        ulong number = reader.ReadUInt64InRange("DeletedFile number", 1, FileMetadata.MaxFileNumber);
                        int index = edit.FindDeleted(level, number);
                        if (index >= 0)
                        {
                            throw reader.Corruption("repeated DeletedFile", fieldOffset);
                        }

                        edit._deletedFiles.Insert(~index, new DeletedFileEntry(level, number));
                        break;
                    }

                case TagNewFile:
                    DecodeNewFile(ref reader, edit, fieldOffset);
                    if (!newFileNumbers.Add(edit._newFiles[^1].File.Number))
                    {
                        throw reader.Corruption("repeated NewFile number", fieldOffset);
                    }

                    break;
                case TagPrefixExtractorName:
                    reader.RequireAbsent(edit._prefixExtractorName is null, "PrefixExtractorName", fieldOffset);
                    edit._prefixExtractorName = reader.ReadName("PrefixExtractorName", allowEmpty: true);
                    break;
                case TagSnapshotMarker:
                    reader.RequireAbsent(!edit.IsSnapshot, "SnapshotMarker", fieldOffset);
                    edit.IsSnapshot = true;
                    break;
                default:
                    throw reader.Corruption($"unknown tag {tag}", fieldOffset);
            }
        }

        if (edit.IsSnapshot && edit.SnapshotDefect() is { } defect)
        {
            throw new StratumCorruptionException(
                $"Invalid version edit in {fileName}: incomplete snapshot edit ({defect}).", fileName, recordOffset);
        }

        edit.SortDecodedNewFiles();
        return edit;
    }

    /// <summary>Checks that every NewFile has <c>smallest &lt;= largest</c> in internal key order.</summary>
    /// <param name="comparer">The database internal key comparer.</param>
    /// <param name="fileName">The relative manifest file name used in errors.</param>
    /// <param name="recordOffset">The file offset of the record.</param>
    /// <exception cref="StratumCorruptionException">A file has <c>smallest &gt; largest</c>.</exception>
    public void ValidateKeyOrder(InternalKeyComparer comparer, string fileName, long recordOffset)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        foreach (NewFileEntry added in _newFiles)
        {
            if (comparer.Compare(added.File.Smallest, added.File.Largest) > 0)
            {
                throw new StratumCorruptionException(
                    $"Invalid version edit in {fileName}: file {added.File.Number} has smallest > largest.",
                    fileName,
                    recordOffset);
            }
        }
    }

    private static void DecodeNewFile(ref FieldReader reader, VersionEdit edit, int fieldOffset)
    {
        int level = reader.ReadLevel();
        ulong number = reader.ReadUInt64InRange("NewFile number", 1, FileMetadata.MaxFileNumber);
        ulong size = reader.ReadUInt64InRange("NewFile size", 0, long.MaxValue);
        byte[] smallest = reader.ReadInternalKey("NewFile smallest");
        byte[] largest = reader.ReadInternalKey("NewFile largest");
        ulong smallestSequence = reader.ReadUInt64InRange("NewFile smallest_sequence", 1, InternalKey.MaxSequence);
        ulong largestSequence = reader.ReadUInt64InRange("NewFile largest_sequence", 1, InternalKey.MaxSequence);
        if (smallestSequence > largestSequence)
        {
            throw reader.Corruption("NewFile smallest_sequence > largest_sequence", fieldOffset);
        }

        var file = new FileMetadata(number, (long)size, smallest, largest, smallestSequence, largestSequence);
        edit._newFiles.Add(new NewFileEntry(level, file));
    }

    // Stable byte-wise radix ordering keeps decoding linear even for reverse-ordered snapshots.
    private void SortDecodedNewFiles()
    {
        if (_newFiles.Count < 2)
        {
            return;
        }

        var buffer = new NewFileEntry[_newFiles.Count];
        Span<int> counts = stackalloc int[256];
        for (int pass = 0; pass < 9; pass++)
        {
            counts.Clear();
            foreach (NewFileEntry entry in _newFiles)
            {
                int bucket = pass == 8 ? entry.Level : (byte)(entry.File.Number >> (pass * 8));
                counts[bucket]++;
            }

            int offset = 0;
            for (int bucket = 0; bucket < counts.Length; bucket++)
            {
                int count = counts[bucket];
                counts[bucket] = offset;
                offset += count;
            }

            foreach (NewFileEntry entry in _newFiles)
            {
                int bucket = pass == 8 ? entry.Level : (byte)(entry.File.Number >> (pass * 8));
                buffer[counts[bucket]++] = entry;
            }

            for (int index = 0; index < buffer.Length; index++)
            {
                _newFiles[index] = buffer[index];
            }
        }
    }

    private static void ValidateLevel(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, LsmVersion.MaxLevel);
    }

    private static string ValidateName(string value, bool allowEmpty, string parameterName)
    {
        int length;
        try
        {
            length = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("The name is not valid UTF-16.", parameterName, exception);
        }

        if ((!allowEmpty && length == 0) || length > MaxNameBytes)
        {
            throw new ArgumentException(
                $"The name must have {(allowEmpty ? 0 : 1)} to {MaxNameBytes} UTF-8 bytes; got {length}.", parameterName);
        }

        return value;
    }

    private static void WriteName(IBufferWriter<byte> writer, string name)
    {
        Span<byte> bytes = stackalloc byte[MaxNameBytes];
        int length = StrictUtf8.GetBytes(name, bytes);
        Varint.WriteSlice(writer, bytes[..length]);
    }

    private static void WriteNumber(IBufferWriter<byte> writer, uint tag, ulong? value)
    {
        if (value is { } number)
        {
            Varint.Write(writer, tag);
            Varint.Write(writer, number);
        }
    }

    private string? SnapshotDefect()
    {
        if (_comparerName is null)
        {
            return "missing ComparerName";
        }

        if (_logNumber is null)
        {
            return "missing LogNumber";
        }

        if (_nextFileNumber is null)
        {
            return "missing NextFileNumber";
        }

        if (_lastSequence is null)
        {
            return "missing LastSequence";
        }

        if (_prefixExtractorName is null)
        {
            return "missing PrefixExtractorName";
        }

        return _deletedFiles.Count != 0 ? "contains DeletedFile" : null;
    }

    private int FindCompactPointer(int level)
    {
        int low = 0;
        int high = _compactPointers.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            int order = _compactPointers[middle].Level.CompareTo(level);
            if (order == 0)
            {
                return middle;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return ~low;
    }

    private int FindDeleted(int level, ulong number)
    {
        int low = 0;
        int high = _deletedFiles.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            DeletedFileEntry entry = _deletedFiles[middle];
            int order = entry.Level != level ? entry.Level.CompareTo(level) : entry.Number.CompareTo(number);
            if (order == 0)
            {
                return middle;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return ~low;
    }

    private int FindNew(int level, ulong number)
    {
        int low = 0;
        int high = _newFiles.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            NewFileEntry entry = _newFiles[middle];
            int order = entry.Level != level ? entry.Level.CompareTo(level) : entry.File.Number.CompareTo(number);
            if (order == 0)
            {
                return middle;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return ~low;
    }

    private ref struct FieldReader(ReadOnlySpan<byte> record, string fileName, long recordOffset)
    {
        private readonly ReadOnlySpan<byte> _record = record;
        private readonly string _fileName = fileName;
        private readonly long _recordOffset = recordOffset;
        private int _offset;

        public readonly bool AtEnd => _offset >= _record.Length;

        public readonly int Offset => _offset;

        public uint ReadUInt32(string field)
        {
            VarintStatus status = Varint.TryRead(_record[_offset..], out uint value, out int consumed);
            if (status != VarintStatus.Success)
            {
                throw Corruption($"{field} {Varint.Describe(status)}", _offset);
            }

            _offset += consumed;
            return value;
        }

        public ulong ReadUInt64InRange(string field, ulong minimum, ulong maximum)
        {
            int start = _offset;
            VarintStatus status = Varint.TryRead(_record[_offset..], out ulong value, out int consumed);
            if (status != VarintStatus.Success)
            {
                throw Corruption($"{field} {Varint.Describe(status)}", start);
            }

            if (value < minimum || value > maximum)
            {
                throw Corruption($"{field} out of range", start);
            }

            _offset += consumed;
            return value;
        }

        public int ReadLevel()
        {
            int start = _offset;
            uint level = ReadUInt32("level");
            if (level > LsmVersion.MaxLevel)
            {
                throw Corruption($"level {level} outside 0..{LsmVersion.MaxLevel}", start);
            }

            return (int)level;
        }

        public byte[] ReadInternalKey(string field)
        {
            int start = _offset;
            ReadOnlySpan<byte> payload = ReadSlice(field, MaxInternalKeyLength);
            InternalKeyStatus status = InternalKey.TryParse(payload, out _, out _, out _);
            if (status != InternalKeyStatus.Valid)
            {
                throw Corruption($"{field}: {InternalKey.Describe(status)}", start);
            }

            return payload.ToArray();
        }

        public string ReadName(string field, bool allowEmpty)
        {
            int start = _offset;
            ReadOnlySpan<byte> payload = ReadSlice(field, MaxNameBytes);
            if (!allowEmpty && payload.IsEmpty)
            {
                throw Corruption($"{field} is empty", start);
            }

            try
            {
                return StrictUtf8.GetString(payload);
            }
            catch (DecoderFallbackException)
            {
                throw Corruption($"{field} is not valid UTF-8", start);
            }
        }

        public readonly void RequireAbsent(bool absent, string field, int fieldOffset)
        {
            if (!absent)
            {
                throw Corruption($"repeated {field}", fieldOffset);
            }
        }

        public readonly StratumCorruptionException Corruption(string reason, int inRecordOffset) =>
            new($"Invalid version edit in {_fileName} at record byte {inRecordOffset}: {reason}.", _fileName, _recordOffset);

        private ReadOnlySpan<byte> ReadSlice(string field, int maxLength)
        {
            int start = _offset;
            VarintStatus status = Varint.TryReadSlice(_record[_offset..], maxLength, out ReadOnlySpan<byte> payload, out int consumed);
            if (status != VarintStatus.Success)
            {
                throw Corruption($"{field} {Varint.Describe(status)}", start);
            }

            _offset += consumed;
            return payload;
        }
    }
}
