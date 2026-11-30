# Stratum On-Disk Format

This document is the normative byte-level specification of every file that the Stratum storage engine writes. It is precise enough for an independent implementation to read, and write, files that the reference engine accepts. The key words MUST, MUST NOT, SHOULD and MAY are used in their usual normative sense.

Format version described here: **1**.

## Contents

1. [Conventions](#1-conventions)
2. [Internal keys](#2-internal-keys)
3. [Directory layout and file naming](#3-directory-layout-and-file-naming)
4. [LOCK and CURRENT](#4-lock-and-current)
5. [Log framing (WAL and manifest)](#5-log-framing-wal-and-manifest)
6. [WAL logical record and WriteBatch encoding](#6-wal-logical-record-and-writebatch-encoding)
7. [Manifest and version edits](#7-manifest-and-version-edits)
8. [SSTable format](#8-sstable-format)
9. [Worked examples (golden vectors)](#9-worked-examples-golden-vectors)
10. [Limits](#10-limits)
11. [Compatibility and versioning](#11-compatibility-and-versioning)

---

## 1. Conventions

### 1.1 Byte order and fixed-width integers

All fixed-width integers are **little-endian** and unsigned unless stated otherwise.

| Name | Width | Encoding |
|---|---|---|
| `u8` | 1 byte | raw byte |
| `u16` / `fixed16` | 2 bytes | little-endian |
| `u32` / `fixed32` | 4 bytes | little-endian |
| `u64` / `fixed64` | 8 bytes | little-endian |

There is no alignment anywhere in the format: every field starts at the byte immediately following the previous one.

### 1.2 Variable-width integers (LEB128)

Variable-width integers use unsigned LEB128: the value is split into 7-bit groups, least significant group first; each group is stored in one byte whose bit 7 (`0x80`) is set when more bytes follow.

| Name | Value range | Maximum encoded length |
|---|---|---|
| `varint32` | 0 to 2^32 - 1 | 5 bytes |
| `varint64` | 0 to 2^64 - 1 | 10 bytes |

Rules:

- Writers MUST emit the minimal encoding (no trailing `0x80`-continued zero groups).
- Readers MUST reject, as corruption: an encoding that runs past the end of the enclosing buffer; a `varint32` longer than 5 bytes or whose fifth byte is greater than `0x0F`; a `varint64` longer than 10 bytes or whose tenth byte is greater than `0x01`.
- Readers accept non-minimal encodings that satisfy the length and range rules above. Golden vectors always use the minimal form.

Examples: `0` -> `00`; `127` -> `7f`; `128` -> `80 01`; `300` -> `ac 02`; `4266` -> `aa 21`; `2^32 - 1` -> `ff ff ff ff 0f`.

### 1.3 Length-prefixed slices

A **slice** is `varint32 length` followed by exactly `length` bytes. Where a slice carries text (names), the bytes are UTF-8 without a byte order mark and without a terminator.

### 1.4 checksum32

`checksum32(bytes)` is defined as the **low 32 bits of XxHash3-64 with seed 0** over `bytes`:

```
checksum32(b) = (uint32)(XXH3_64bits_withSeed(b, seed = 0) & 0xFFFFFFFF)
```

In .NET this is `(uint)System.IO.Hashing.XxHash3.HashToUInt64(b, 0)`. It is stored as a `fixed32` (little-endian). The value is stored unmasked. Where a checksum covers several regions, it is computed over their concatenation in the stated order, not combined from partial results.

Reference values (verified with `System.IO.Hashing.XxHash3`):

| Input | XxHash3-64 (seed 0) | checksum32 | Stored bytes |
|---|---|---|---|
| empty | `0x2D06800538D394C2` | `0x38D394C2` | `c2 94 d3 38` |
| ASCII `abc` | `0x78AF5F94892F3950` | `0x892F3950` | `50 39 2f 89` |

### 1.5 Notation

`a || b` is concatenation. Offsets are zero-based byte offsets. `KiB` = 1024 bytes, `MiB` = 1024 KiB. Hex dumps list bytes in file order.

---

## 2. Internal keys

An **internal key** is the user key followed by an 8-byte trailer:

```
internal_key = user_key || fixed64(trailer)
trailer      = (sequence << 8) | value_type
```

| Field | Width | Meaning |
|---|---|---|
| `user_key` | 1 to 4096 bytes | opaque user key |
| `sequence` | 56 bits (bits 8..63 of trailer) | 1 to 2^56 - 1 (`0x00FFFFFFFFFFFFFF`) |
| `value_type` | 8 bits (bits 0..7 of trailer) | `Delete = 0`, `Put = 1` |

Every other `value_type` value is corruption. Sequence number 0 is never assigned to an entry; the first committed entry of a database receives sequence 1.

**Ordering.** Internal keys compare by user key ascending using the database comparer, then by trailer **descending** (newer sequence first; for equal sequence, higher type first). Because the trailer is unsigned, descending trailer order equals descending `(sequence, type)` order.

**Seek keys.** A lookup for user key `k` at snapshot sequence `s` uses the internal key `k || fixed64((s << 8) | 1)`; with `Put` being the highest type, this is the smallest internal key for `k` visible at `s`.

**Max-sequence keys.** `MaxSequence = 2^56 - 1`. The trailer `(MaxSequence << 8) | 1` = `0xFFFFFFFFFFFFFF01` is used for synthesized index separators (section 8.6).

Example: user key `apple`, sequence 1, `Put`: trailer `0x0000000000000101`, internal key bytes `61 70 70 6c 65 01 01 00 00 00 00 00 00`.

---

## 3. Directory layout and file naming

A database is a single directory with no subdirectories. All engine files live directly in it.

| File | Pattern | Content |
|---|---|---|
| WAL segment | `NNNNNN.log` | log framing (section 5) of WAL records (section 6) |
| Table | `NNNNNN.sst` | SSTable (section 8) |
| Manifest | `MANIFEST-NNNNNN` | log framing (section 5) of version edits (section 7) |
| Current pointer | `CURRENT` | name of the active manifest (section 4.2) |
| Lock | `LOCK` | process lock (section 4.1) |
| Temporary | `NNNNNN.dbtmp` | staging file used only to replace `CURRENT` |

**File numbers.** `NNNNNN` is a file number in decimal ASCII digits, zero-padded to a minimum of 6 digits, with no sign and no upper digit bound (number 7 -> `000007`, number 1234567 -> `1234567`). All WAL segments, tables, manifests and temporary files draw numbers from **one shared counter** (`next_file_number`, persisted in the manifest), so no two files of the database share a number, whatever their kind. File numbers are in the range 1 to 2^63 - 1; 0 is never allocated.

**Parsing.** A name is recognized only if it matches one of the patterns exactly (case-sensitive, ASCII digits only, at least 6 digits, value within range). The engine ignores, and never deletes, any file whose name it does not recognize.

**Informative example.** A newly created database typically contains `LOCK`, `CURRENT`, `MANIFEST-000001` and `000003.log`, after using `000002.dbtmp` to stage CURRENT, with `next_file_number = 4`. The exact numbers depend on the allocation order and are not part of the format.

---

## 4. LOCK and CURRENT

### 4.1 LOCK

- Content: **zero bytes**. Readers MUST NOT interpret its content.
- Writable open creates it if missing; read-only open requires an existing lock file and never writes it. It is opened with an exclusive, non-shared handle for the whole lifetime of the open database (`FileShare.None`; on Unix the runtime maps this to an advisory whole-file lock). A second open of the same directory, in the same or another process, fails with a dedicated lock exception.
- `LOCK` is never deleted by the engine, so the file's existence carries no meaning; only the held handle does.

### 4.2 CURRENT

Content, exactly:

```
"MANIFEST-" || NNNNNN || 0x0A
```

- ASCII, no byte order mark, a single line feed (`0x0A`) terminator, no carriage return, nothing after the line feed.
- `NNNNNN` follows the file-number rule of section 3.
- A `CURRENT` file that is empty, lacks the final line feed, contains any other byte, or names a manifest that does not exist is corruption. A missing trailing line feed indicates a torn write and is never repaired silently.

**Replacement protocol.** `CURRENT` is never modified in place:

1. Allocate a separate file number from the shared counter for `NNNNNN.dbtmp`; it MUST differ from the new manifest's number. Write the new `CURRENT` content to that temporary file.
2. Flush that file to stable storage (`fsync`; on Windows `RandomAccess.FlushToDisk` / `FileStream.Flush(true)`).
3. Rename `NNNNNN.dbtmp` over `CURRENT` atomically. On Windows the rename is `MoveFileEx` with `MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH`.
4. On Unix, `fsync` the database directory. (Windows relies on the write-through rename.)

A writable open deletes leftover `*.dbtmp` files; read-only open leaves them untouched. They are never authoritative.

---

## 5. Log framing (WAL and manifest)

WAL segments and manifests share one physical framing. A log file is a sequence of **32 KiB blocks** (32768 bytes). The last block of a file may be shorter. A log carries a sequence of **logical records**, each an opaque non-empty byte string, split into one or more **fragments**.

### 5.1 Fragment layout

```
offset  size  field
0       4     checksum   fixed32  checksum32(type || payload)
4       2     length     fixed16  payload length in bytes
6       1     type       u8       fragment type
7       len   payload
```

The header is 7 bytes. The checksum covers the type byte followed by the payload bytes (the length field is not covered; it is validated by the checksum indirectly because a wrong length selects a wrong payload).

| Type | Value | Meaning |
|---|---|---|
| Reserved | 0 | never written; padding bytes only |
| Full | 1 | the entire logical record |
| First | 2 | first fragment of a multi-fragment record |
| Middle | 3 | interior fragment |
| Last | 4 | final fragment |

Values 5 to 255 are invalid.

### 5.2 Writer rules

Let `left` be the number of bytes remaining in the current block (`32768 - position % 32768`).

1. If `left < 7`, the writer writes `left` zero bytes (block tail padding) and continues at the start of the next block. A tail of exactly 0 bytes needs no padding.
2. Otherwise the writer emits a fragment with `length = min(left - 7, remaining record bytes)`. If `left == 7`, this produces a fragment with an empty payload; it is valid and is typed `First` (if no byte of the record has been written yet) or `Middle`.
3. The type is `Full` if the fragment holds the whole record, `First` if it begins the record and more follows, `Last` if it ends a record that began in an earlier fragment, and `Middle` otherwise.
4. A fragment never crosses a block boundary; the maximum payload of one fragment is `32768 - 7 = 32761` bytes.
5. A log file has no file header and no file trailer. A log that is closed ends right after its last fragment; it is not padded to a block boundary.
6. **WAL segment roll.** Before the first fragment is written to a new WAL segment, the previous segment MUST be flushed to stable storage, regardless of the sync mode. This guarantees that only the newest segment can have a torn tail. After creating the new segment, the writer MUST synchronize its parent directory through the platform durability mechanism before acknowledging any `SyncMode.Always` batch stored in it.

### 5.3 Reader rules

The reader processes blocks in order. Within a block, at position `p` with `left` bytes remaining in the block:

1. If `left < 7`, skip to the next block (padding values are not checked).
2. Read the header. A **defect** is any of: the file ends inside the header; type is 0 or greater than 4; `7 + length > left`; the file ends inside the payload; the checksum does not match.
3. Assemble valid fragments by type. Full emits one record; First starts a partial record; Middle appends to a pending partial record; Last appends and emits it. Full or First while a partial record is pending is a framing defect. Middle or Last without a pending record is a framing defect. An empty Full record is a defect because logical records are non-empty.
4. End of file with a pending partial record is a defect. The **start offset** of a defect is the First fragment of the affected logical record, or the defective fragment itself if no record was pending. Never emit a partial logical record.
5. Apply section 5.4 before attempting resynchronization. Where continuation is permitted, discard the pending record, resume at the next physical block after a header defect, and ignore Middle/Last fragments until the next valid Full/First. A valid Full/First that exposes an interrupted partial record can begin the next record. Never join fragments across a damaged region.

### 5.4 Recovery policy for damaged logs

**Last WAL segment: point-in-time recovery.** In the highest-numbered WAL segment, replay stops at the first checksum or framing defect, regardless of `ParanoidChecks`. Discard the affected logical record and every byte after its start offset, even when later bytes contain valid fragments or complete records. Truncate the segment at that start offset and flush the truncation before flushing recovered data or advancing LogNumber. Report the file, offset and exact discarded byte count as an unsynced suffix discarded through an event of kind `BackgroundError` with `Operation = "recovery"` and `DiscardedBytes` set to that count, and in VerifyReport. There is no scan for a later valid record and no replay after the defect in this segment.

This rule covers torn appends, zero-filled extents and reordered page writeback in an unsynced suffix. On storage honoring successful durability operations, `SyncMode.Always` acknowledges only after fsync, so acknowledged data precedes crash damage. Complete records after the defect may belong to unsynced writes and are discarded to preserve the batch-prefix contract. Silent media corruption is outside that crash guarantee.

**Other WAL segments.** Every earlier segment was fsynced before roll. Damage there is media corruption: with `ParanoidChecks = true` (default), open fails with a corruption exception naming the file and offset; with false, report the dropped byte range, skip the damaged logical record and continue through the resynchronization rule of section 5.3. This opt-in salvage does not preserve the normal batch-prefix guarantee.

**Manifest.** Each edit is synced before the next edit is appended. A defect is a torn manifest tail only if no complete valid logical record exists after the damage. A separate detection scan checks every byte offset after the defective header through the remainder of the file, without trusting its length. A candidate fragment must fit within the file and one physical block, have type 1..4 and a matching checksum. A later record must be a non-empty Full or a complete First/Middle*/Last sequence satisfying section 5.3, without crossing damage. Ignore Middle/Last fragments belonging to the same unfinished final record; only a complete valid logical record after the damage makes it corruption. Ignore a torn tail without modifying the old manifest. All other manifest corruption always fails open regardless of `ParanoidChecks`. Every writable open writes a fresh manifest beginning with one snapshot edit and switches CURRENT through section 4.2; never append to a torn manifest tail.

**Read-only operations.** Read-only open, offline verification and inspection never truncate, flush, delete, replace CURRENT or rewrite a manifest. Read-only recovery applies the same replay cutoffs in memory. Verification can traverse damaged input independently of normal open, reporting the suffix byte count that writable recovery would discard; inspection may enumerate later valid bytes as evidence without replaying them.


An empty (0-byte) log file is valid and contains no records.

---

## 6. WAL logical record and WriteBatch encoding

### 6.1 Record layout

Each WAL logical record is one committed write group. Its payload is:

```
offset  size  field
0       8     first_sequence  fixed64  sequence of entry 0
8       4     count           fixed32  number of entries (>= 1)
12      ...   entries         count entries, back to back
```

Entry `i` (zero-based) receives sequence `first_sequence + i`.

### 6.2 Entry encoding

| Value type | Encoding |
|---|---|
| `Put` (1) | `u8 0x01` \|\| `slice key` \|\| `slice value` |
| `Delete` (0) | `u8 0x00` \|\| `slice key` |

`slice` is `varint32 length || bytes` (section 1.3). The tag byte uses the same values as the internal key `value_type`.

### 6.3 Validation

A record is corrupt (a defect at the record's start offset, section 5.4) when any of the following holds:

- the payload is shorter than 12 bytes, or `count` is 0;
- `first_sequence` is 0, or `first_sequence + count - 1 > 2^56 - 1`;
- an entry tag is not 0 or 1;
- a key length is 0 or greater than 4096, or a value length is greater than 4194304 (4 MiB);
- a slice runs past the end of the payload;
- the number of decoded entries differs from `count`, or bytes remain after the last entry;
- the payload exceeds the maximum WriteBatch size (section 10).

Across the WAL, records MUST have strictly increasing sequences: each record's `first_sequence` is greater than the last sequence of the previous record in replay order (segments by ascending number, records in file order). A violation is mid-log corruption.

### 6.4 WriteBatch representation

The in-memory representation of a `WriteBatch` ("rep") is **byte-identical** to a WAL record payload:

- A new batch holds the 12-byte header with `first_sequence = 0` and `count = 0`; `Put` and `Delete` append an entry and increment `count`.
- A batch with `count = 0` is complete immediately and writes nothing to the WAL.
- When the writer loop forms a group of batches, it writes one record whose header carries the group's first assigned sequence and the sum of the counts, followed by the entries of the batches concatenated in queue order. A group of exactly one batch is that batch's rep with the header filled in. A group is therefore itself a valid WriteBatch rep and replays atomically.
- Duplicate keys within a batch are allowed; the later entry has the higher sequence and wins.

---

## 7. Manifest and version edits

### 7.1 Structure

A manifest is a log (section 5) whose logical records are **version edits**. The first record of every manifest is a **snapshot edit** that describes the complete version state; each later record is a delta. Applying all edits in order yields the current version.

### 7.2 Version edit encoding

A version edit is a sequence of tagged fields. Each field starts with a `varint32` tag followed by the field body. There is no length prefix around the whole edit; the edit ends where the record ends.

| Tag | Field | Body | Occurrence |
|---|---|---|---|
| 1 | ComparerName | `slice` (UTF-8, 1 to 255 bytes) | at most once |
| 2 | LogNumber | `varint64` | at most once |
| 3 | NextFileNumber | `varint64` | at most once |
| 4 | LastSequence | `varint64` | at most once |
| 5 | CompactPointer | `varint32 level` \|\| `slice internal_key` | repeated, at most once per level |
| 6 | DeletedFile | `varint32 level` \|\| `varint64 file_number` | repeated |
| 7 | NewFile | see below | repeated |
| 8 | PrefixExtractorName | `slice` (UTF-8, 0 to 255 bytes; empty means none) | at most once |
| 9 | SnapshotMarker | empty body | at most once |

NewFile body (field order fixed):

```
varint32  level              0..6
varint64  file_number
varint64  file_size          total size of the .sst file in bytes
slice     smallest           smallest internal key in the file
slice     largest            largest internal key in the file
varint64  smallest_sequence
varint64  largest_sequence
```

Field semantics:

- **ComparerName:** name of the comparer (`IKeyComparer.Name`). The default bytewise comparer is named `stratum.bytewise`. On open, a mismatch with the configured comparer fails the open.
- **LogNumber:** every WAL segment with a number **greater than or equal to** this value may hold data not yet in tables and is replayed on recovery; lower-numbered segments are obsolete.
- **NextFileNumber:** strictly greater than every file number ever allocated by the database.
- **LastSequence:** monotonic high-water mark of assigned sequence numbers, in the range 0 to 2^56 - 1; it is 0 for an initially empty database. It MUST never decrease, including after compaction or deletion of every entry, and MUST be preserved in snapshot edits. Recovery sets the sequence high-water mark to the maximum of the manifest value and all sequences in successfully replayed WAL records; subsequent assignments start above that mark. A decreasing manifest value or one outside this range is corruption.
- **CompactPointer:** largest internal key of the most recent compaction input at `level`; the picker resumes after it.
- **DeletedFile / NewFile:** remove a file from, or add a file to, `level`.
- **PrefixExtractorName:** name of the configured `IPrefixExtractor`, empty if none. The recorded name is sticky: once non-empty it stays recorded even if a later session opens without an extractor. Opening with a non-empty extractor whose name differs from a non-empty recorded name fails the open.
- **SnapshotMarker:** marks the edit as a full snapshot.

### 7.3 Writer and reader rules

- Writers emit fields in ascending tag order. Repeated fields are ordered by level, then by file number (DeletedFile, NewFile) ascending. This makes encodings deterministic.
- Readers accept fields in any order. Within one edit, all DeletedFile fields are applied before all NewFile fields.
- A tag outside 1..9, a level outside 0..6, a single-occurrence tag appearing twice, a truncated body, a NewFile with `smallest > largest` (internal key order) or `smallest_sequence > largest_sequence`, a DeletedFile naming a file not present at that level, or a NewFile adding a file number already present in the version is corruption.
- After replay: LogNumber, NextFileNumber and LastSequence MUST be known, every referenced file number MUST be less than NextFileNumber, and files at levels 1..6 MUST be sorted by user-key range and disjoint: for every adjacent pair, `compare(user_key(left.largest), user_key(right.smallest)) < 0` using the database comparer. Compaction output cuts MUST occur only between distinct user keys and MUST never split versions of the same user key across files; size and overlap targets defer a cut until that boundary.

### 7.4 Snapshot edit

The first record of every manifest MUST carry the SnapshotMarker (tag 9), and no later record may carry it. A snapshot edit contains, in tag order: ComparerName, LogNumber, NextFileNumber, LastSequence, every CompactPointer, one NewFile per live file, PrefixExtractorName (always present, possibly empty), SnapshotMarker. It contains no DeletedFile.

A manifest rolls to a new file when its size exceeds 64 MiB, and at every writable open (read-only open never rewrites metadata): the new manifest is written starting with a snapshot edit, flushed to stable storage, and its parent directory synchronized through the platform durability mechanism before the full `CURRENT` replacement protocol (section 4.2) begins. Reserve the manifest and its distinct CURRENT staging number before encoding the snapshot so NextFileNumber is greater than both allocations. The old manifest becomes obsolete only after every step of that protocol completes.

---

## 8. SSTable format

### 8.1 File layout

```
[data block 0]        [trailer 5 B]
[data block 1]        [trailer 5 B]
...
[data block n-1]      [trailer 5 B]
[filter.key.xxh3]     [trailer 5 B]   optional
[filter.prefix.xxh3]  [trailer 5 B]   optional
[properties]          [trailer 5 B]
[metaindex block]     [trailer 5 B]
[index block]         [trailer 5 B]
[footer 52 B]
```

Blocks are written in exactly this order with no gaps. A table contains at least one entry and therefore at least one data block. Readers locate everything through the footer and handles; they MUST NOT rely on block order except where stated.

### 8.2 Block handle

A block handle locates the stored bytes of a block, **excluding** its 5-byte trailer:

```
varint64 offset   file offset of the first stored byte
varint64 size     number of stored bytes (trailer not included)
```

Maximum encoded length: 20 bytes. A handle is valid when `offset + size + 5 <= footer_offset` (where `footer_offset = file_size - 52`). Invalid handles are corruption.

### 8.3 Block trailer and compression

Every block is followed by:

```
offset  size  field
0       1     compression_type  u8      None = 0, Deflate = 1, Zstd = 2
1       4     checksum          fixed32 checksum32(stored_bytes || compression_type)
```

The checksum covers the stored (possibly compressed) bytes followed by the type byte. Other type values are corruption.

Stored bytes by type:

| Type | Stored bytes |
|---|---|
| None (0) | the block contents |
| Deflate (1) | `varint32 uncompressed_size` \|\| raw DEFLATE stream (RFC 1951, no zlib or gzip wrapper), `CompressionLevel.Fastest` |
| Zstd (2) | `varint32 uncompressed_size` \|\| one Zstandard frame (RFC 8878), level from options (default 1) |

Rules:

- Only **data blocks** may be compressed. Filter, properties, metaindex and index blocks are always type None.
- **12.5 percent rule.** Let `raw` be the uncompressed block length and `c` the length of the compressed stored bytes (including the `varint32` prefix). The block is stored compressed only if `c < raw - (raw >> 3)` (integer arithmetic). Otherwise it is stored as type None. This also applies when the codec fails or produces a larger output.
- When reading a compressed block, the decompressed length MUST equal `uncompressed_size` and `uncompressed_size` MUST NOT exceed the hard data-block limit (section 10); otherwise it is corruption.
- The codec choice is per block: a table written with Zstd may contain blocks of type None.
- Builders and readers enforce separate contents limits: data blocks are at most 8 MiB uncompressed; index, metaindex and properties blocks are each at most 1 GiB; filter blocks are each at most 1 GiB including the probe-count byte. Trailers are excluded. Builders check complete encoded sizes before appending, including restart arrays and counts where applicable. If a non-data block would exceed its limit, table construction fails without installing the table. Readers reject oversized stored type None blocks before allocation and oversized compressed data blocks before decompression.

### 8.4 Block contents (shared by data, index, metaindex and properties blocks)

Uncompressed block contents:

```
entry 0
entry 1
...
entry n-1
restart[0]       fixed32
...
restart[r-1]     fixed32
num_restarts     fixed32   r >= 1
```

Entry:

```
varint32 shared        bytes shared with the previous entry's key
varint32 non_shared    bytes of key that follow
varint32 value_length
byte[non_shared] key_delta
byte[value_length] value
```

The entry's key is `previous_key[0 .. shared) || key_delta`. At a **restart point** `shared` is 0 and the full key is stored. `restart[j]` is the offset (within the block contents) of the j-th restart entry; `restart[0] = 0`.

Restart interval by block kind:

| Block | Keys | Restart interval |
|---|---|---|
| Data | internal keys | 16 |
| Index | internal keys | 1 |
| Metaindex | ASCII names | 1 |
| Properties | ASCII names | 1 |

Validation (all corruption on failure): contents length at least 4; `num_restarts >= 1` and `4 * (num_restarts + 1) <= length`; restart offsets strictly increasing, `restart[0] = 0`, each less than the restart array offset; `shared` at a restart point is 0; `shared` never exceeds the previous key length; every entry lies within the entry region; the last entry ends exactly at the restart array; keys strictly increasing in the block's order (internal key order for data and index, bytewise for metaindex and properties). Every block in format version 1 holds at least one entry.

### 8.5 Data blocks

- Entries are internal keys (section 2) in strictly increasing internal key order across the whole file; values are the user values. A `Delete` entry has `value_length = 0`.
- **Block cutting.** The uncompressed block size target defaults to 4096 bytes and MUST be in the range 1 to 8388608 bytes. Before appending each entry, compute the prospective complete encoded size `entry_bytes + 4 * num_restarts + 4`, including the entry, any new restart and the restart count. If it would exceed the hard 8 MiB limit, finish the current non-empty block first and recompute the entry with an unshared key in a fresh block. An entry whose fresh-block size exceeds the target is placed in a block of its own; finish any preceding block before appending it. Reject an entry whose fresh-block size exceeds the hard limit. Otherwise finish a block once its size reaches the target, and finish the final block when the table ends. No append may exceed the hard limit.

### 8.6 Index block

One entry per data block, in block order. The value is the data block's handle (section 8.2), nothing else.

The key `K_i` of block `i` satisfies `last_key(block i) <= K_i < first_key(block i+1)` in internal key order, and for the last block `last_key(block n-1) <= K_{n-1}`. It is computed from user keys with the comparer:

- For `i < n-1`, with `a = user_key(last_key(block i))` and `b = user_key(first_key(block i+1))`: if `compare(a, b) == 0`, skip shortening and use `K_i = last_key(block i)`. Otherwise call `s = FindShortestSeparator(a, b)`. If `len(s) < len(a)` and `compare(a, s) < 0`, then `K_i = s || fixed64(0xFFFFFFFFFFFFFF01)` (MaxSequence, Put); otherwise `K_i = last_key(block i)`.
- For the last block, with `a = user_key(last_key(block n-1))`: `s = FindShortSuccessor(a)`; the same substitution rule applies.

The bytewise comparer (`stratum.bytewise`) defines:

- `FindShortestSeparator(a, b)`: let `d` be the length of the common prefix of `a` and `b`. If `d < min(len(a), len(b))`, `a[d] < 0xFF` and `a[d] + 1 < b[d]`, return `a[0 .. d) || (a[d] + 1)`. Otherwise return `a`.
- `FindShortSuccessor(a)`: find the first index `j` with `a[j] != 0xFF`; return `a[0 .. j) || (a[j] + 1)`. If every byte is `0xFF`, return `a`.

Custom comparers MUST provide functions with the same contract (`a <= s < b` for the separator when `compare(a, b) < 0`, `s >= a` for the successor). Returning `a` is valid for the separator only under that strict input ordering, and is always valid for the successor. Equal user keys bypass the separator function as specified above.

### 8.7 Metaindex block

Maps meta block names (keys, ASCII, sorted bytewise) to block handles (values).

| Name | Required | Content |
|---|---|---|
| `filter.key.xxh3` | when bits per key > 0 | bloom filter over user keys |
| `filter.prefix.xxh3` | when a prefix extractor is configured and `PrefixBloomBitsPerKey > 0` | bloom filter over extracted prefixes |
| `properties` | always | properties block |

The bytewise order is `filter.key.xxh3` < `filter.prefix.xxh3` < `properties`. Readers ignore unknown names. A missing `properties` entry is corruption. A missing filter means "may contain" for every probe.

### 8.8 Bloom filter block

```
offset    size     field
0         m_bytes  bit array
m_bytes   1        k   u8   number of probes
```

The block is stored with type None. `m_bytes = block_size - 1` and `m = 8 * m_bytes` is the number of bits. Bit `b` is bit `(b & 7)` (least significant first) of byte `b >> 3`.

**Construction.** Let `n` be the number of keys added (each distinct user key once for `filter.key.xxh3`; each distinct extracted prefix once for `filter.prefix.xxh3`, consecutive duplicates skipped; keys outside the extractor's domain add nothing) and `bpk` the bits per key for that filter (default 10, range 1 to 32 when enabled). The key-filter bits-per-key option set to 0 disables only `filter.key.xxh3`. The independent `PrefixBloomBitsPerKey` option defaults to 10, accepts 0 to 32, and 0 disables only `filter.prefix.xxh3`; without an extractor no prefix filter is built. Apply the following sizing independently to each enabled filter:

```
bits    = max(n * bpk, 64)
m_bytes = (bits + 7) / 8
m       = m_bytes * 8
k       = clamp((bpk * 69 + 50) / 100, 1, 30)      // bpk = 10 -> k = 7
```

**Probing.** For each key `x`:

```
h  = XxHash3_64(x, seed 0)
h1 = (uint32)(h & 0xFFFFFFFF)
h2 = (uint32)(h >> 32)
for i in 0 .. k-1:
    g   = (uint32)(h1 + i * h2)      // 32-bit wrapping arithmetic
    bit = g mod m
```

Insertion sets each `bit`; a query returns "may contain" only if all `k` bits are set.

**Reader rules.** `m_bytes < 8` or `k = 0` is corruption. `k > 30` is reserved for future encodings: the reader treats the filter as "may contain" for every query. Filter blocks are checked for every point lookup before any data block is read; the prefix filter is consulted only by prefix-mode iterators and only when the table's prefix extractor name (properties) equals the configured one.

### 8.9 Properties block

A block (section 8.4, restart interval 1, type None) whose keys are ASCII property names in bytewise order and whose values are encoded as listed. Readers ignore unknown names. Every property marked required MUST be present; missing ones are corruption.

| Name | Value encoding | Required | Meaning |
|---|---|---|---|
| `stratum.comparer` | UTF-8 bytes | yes | comparer name |
| `stratum.compressor` | UTF-8 bytes: `none`, `deflate` or `zstd` | yes | configured codec |
| `stratum.creation.time.ms` | `varint64` | yes | creation time, milliseconds since Unix epoch, UTC |
| `stratum.data.blocks` | `varint64` | yes | number of data blocks |
| `stratum.entries` | `varint64` | yes | number of entries |
| `stratum.filter.bits.per.key` | `varint32` | yes | bits per key of `filter.key.xxh3`, 0 if absent |
| `stratum.largest.key` | raw internal key bytes | yes | largest internal key |
| `stratum.largest.seq` | `varint64` | yes | largest sequence |
| `stratum.prefix.extractor` | UTF-8 bytes | only with a prefix filter | prefix extractor name |
| `stratum.raw.key.bytes` | `varint64` | yes | sum of internal key lengths (user key + 8) over all entries |
| `stratum.raw.value.bytes` | `varint64` | yes | sum of value lengths over all entries |
| `stratum.smallest.key` | raw internal key bytes | yes | smallest internal key |
| `stratum.smallest.seq` | `varint64` | yes | smallest sequence |
| `stratum.tombstones` | `varint64` | yes | number of `Delete` entries |

Open-time checks: `stratum.comparer` MUST equal the database comparer name. If the table has `stratum.prefix.extractor` and a prefix extractor is configured, the names MUST be equal; otherwise opening the table fails. A table without the property is valid and is simply never skipped in prefix mode.

### 8.10 Footer

The footer is the last **52 bytes** of the file:

```
offset  size  field
0       40    handles          metaindex handle || index handle || zero padding to 40 bytes
40      4     format_version   fixed32 = 1
44      8     magic            fixed64 = 0x5453535441525453
```

- The two handles are encoded back to back (section 8.2, at most 20 bytes each) starting at offset 0; the remaining bytes up to offset 40 MUST be zero.
- The magic value is stored as bytes `53 54 52 41 54 53 53 54`, ASCII `STRATSST`.
- Reader order: file size at least 52, else corruption; magic mismatch -> "not a Stratum table"; `format_version != 1` -> "unsupported table format version"; then decode handles, check padding, validate handles (section 8.2).

---

## 9. Worked examples (golden vectors)

All checksums below were computed with `System.IO.Hashing.XxHash3` (seed 0). These documentation vectors are normative and become golden test vectors in the test projects during the phases that implement each format.

### 9.1 Data block with two entries

Entries (internal key order):

| # | User key | Sequence | Type | Value |
|---|---|---|---|---|
| 0 | `apple` | 1 | Put | `red` |
| 1 | `apricot` | 2 | Put | `amber` |

Block contents (48 bytes, restart interval 16, so one restart):

```
00 0d 03                                  shared=0 non_shared=13 value_length=3
61 70 70 6c 65 01 01 00 00 00 00 00 00    "apple" || fixed64(0x101)
72 65 64                                  "red"
02 0d 05                                  shared=2 non_shared=13 value_length=5
72 69 63 6f 74 01 02 00 00 00 00 00 00    "ricot" || fixed64(0x201)
61 6d 62 65 72                            "amber"
00 00 00 00                               restart[0] = 0
01 00 00 00                               num_restarts = 1
```

Trailer (type None): `checksum32(contents || 00) = 0x8B2CC172`

```
00 72 c1 2c 8b
```

The golden vector is the type None form. If a codec is configured, the builder still stores this block as None unless the compressed form, including its `varint32` prefix, is shorter than `48 - 6 = 42` bytes (section 8.3).

### 9.2 Single-fragment WAL record

A batch with `first_sequence = 1`, `count = 2`: `Put("apple", "red")`, `Delete("pear")`.

Payload (29 bytes):

```
01 00 00 00 00 00 00 00                   first_sequence = 1
02 00 00 00                               count = 2
01 05 61 70 70 6c 65 03 72 65 64          Put, "apple", "red"
00 04 70 65 61 72                         Delete, "pear"
```

Fragment at offset 0 of a segment (36 bytes): `checksum32(01 || payload) = 0x2D087FEF`, `length = 29`, `type = Full`:

```
ef 7f 08 2d 1d 00 01
01 00 00 00 00 00 00 00 02 00 00 00
01 05 61 70 70 6c 65 03 72 65 64
00 04 70 65 61 72
```

### 9.3 Version edit (flush result)

LogNumber 4, NextFileNumber 6, LastSequence 2, NewFile at level 0: number 5, size 1234, smallest `apple`@1 Put, largest `apricot`@2 Put, sequences 1..2 (43 bytes):

```
02 04                                     LogNumber = 4
03 06                                     NextFileNumber = 6
04 02                                     LastSequence = 2
07 00 05 d2 09                            NewFile level 0, number 5, size 1234
0d 61 70 70 6c 65 01 01 00 00 00 00 00 00 smallest (13 bytes)
0f 61 70 72 69 63 6f 74 01 02 00 00 00 00 00 00   largest (15 bytes)
01 02                                     smallest_sequence 1, largest_sequence 2
```

A ComparerName field for `stratum.bytewise` encodes as `01 10 73 74 72 61 74 75 6d 2e 62 79 74 65 77 69 73 65`.

### 9.4 Bloom filter over two keys

`bpk = 10`, `n = 2`: `bits = max(20, 64) = 64`, `m_bytes = 8`, `k = 7`.

| Key | XxHash3-64 | h1 | h2 | Bit positions (mod 64) |
|---|---|---|---|---|
| `apple` | `0x517A430DCF1F8A00` | `0xCF1F8A00` | `0x517A430D` | 0, 13, 26, 39, 52, 1, 14 |
| `apricot` | `0xCAB92FF236779243` | `0x36779243` | `0xCAB92FF2` | 3, 53, 39, 25, 11, 61, 47 |

Filter block contents (9 bytes) and trailer (`checksum32 = 0xEF7D800D`):

```
0b 68 00 06 80 80 30 20 07
00 0d 80 7d ef
```

### 9.5 Footer

Metaindex handle (offset 4200, size 61), index handle (offset 4266, size 25):

```
e8 20 3d aa 21 19                         handles (6 bytes)
00 x 34                                   zero padding to offset 40
01 00 00 00                               format_version = 1
53 54 52 41 54 53 53 54                   magic "STRATSST"
```

The footer starts at offset `4266 + 25 + 5 = 4296`; the file is 4348 bytes long.

---

## 10. Limits

| Item | Limit | Enforced by |
|---|---|---|
| User key length | 1 to 4096 bytes | API (argument error), all decoders (corruption) |
| Value length | 0 to 4194304 bytes (4 MiB) | API, all decoders |
| Sequence number | 1 to 2^56 - 1 | writer loop (fatal when exhausted), decoders |
| WriteBatch rep / WAL record payload | 12 bytes min, 67108864 bytes (64 MiB) max | `WriteBatch` (argument error when exceeded), WAL reader |
| Entries per batch | 1 to 2^32 - 1 (bounded in practice by the size limit) | WAL reader |
| Write group target | 1 MiB default, configurable; readers do not depend on it (a larger single batch forms its own group) | writer loop |
| Log block size | 32768 bytes | log writer and reader |
| Fragment payload | 0 to 32761 bytes | log writer and reader |
| Manifest record (version edit) | 1073741824 bytes (1 GiB) max | manifest reader |
| Manifest roll threshold | 64 MiB | manifest writer |
| Name fields (comparer, extractor) | 1 to 255 bytes UTF-8 (extractor may be empty in tag 8) | API, decoders |
| Levels | 7 (0 to 6) | manifest decoder |
| File number | 1 to 2^63 - 1 | allocator, decoders |
| Data block size target | 4096 bytes uncompressed; configurable from 1 to 8388608 bytes | options validation, table builder |
| Uncompressed data block size | 8388608 bytes (8 MiB) max, including restarts and count | table builder before append, block reader |
| Index, metaindex or properties block contents | 1073741824 bytes (1 GiB) max each, including restarts and count | table builder before append, block reader |
| Filter block contents | 1073741824 bytes (1 GiB) max each, including probe-count byte | filter builder, block reader |
| Restart interval | 16 (data), 1 (index, metaindex, properties) | table builder |
| Bloom bits per key | 0 (key filter disabled) or 1 to 32; default 10 | options validation |
| PrefixBloomBitsPerKey | 0 (prefix filter disabled) or 1 to 32; default 10, independent of key filter | options validation |
| Bloom probes `k` | 1 to 30 (k > 30 reserved) | filter reader |
| Bloom bit array | at least 64 bits | filter builder and reader |
| Footer size | 52 bytes | table reader |
| Block trailer size | 5 bytes | table reader |
| Block handle encoding | at most 20 bytes | table reader |
| `varint32` / `varint64` | at most 5 / 10 bytes | all decoders |

---

## 11. Compatibility and versioning

- **Table format version.** SSTables carry `format_version` in the footer. This document defines version 1. A reader MUST refuse any other version with a typed "unsupported format version" error and MUST NOT attempt partial interpretation. Any change to block, trailer, handle, filter or footer encoding increments the version; the magic number never changes.
- **Additive extension points.** New meta blocks (new metaindex names) and new properties (new property names) MAY be added without a version change; version 1 readers ignore unknown names. A new filter encoding is introduced under a new metaindex name (for example a different hash suffix), never by changing `filter.key.xxh3`. Bloom probe counts above 30 are reserved for such evolution and are read as "may contain".
- **Closed enumerations.** Fragment types, value types, compression types and version edit tags are closed in format version 1: an unknown value is corruption, never skipped. Adding a value requires a new database format generation, signalled by a new manifest tag introduced together with a new snapshot edit; version 1 readers reject such manifests by their unknown tag rather than misreading them.
- **WAL and manifest.** Log files carry no version field. Their format is tied to the table format generation: a database written by format version 1 uses exactly the log framing and record encodings of this document.
- **Persisted identities.** The comparer name (manifest tag 1 and table property) must match on open; a mismatch is an error, never a silent reinterpretation. The prefix extractor name (manifest tag 8 and table property) follows the rules of sections 7.2 and 8.9. The compressor name is informational; every block self-describes its codec in its trailer, so a database may hold tables written with different codecs and changing the configured codec is always compatible.
- **Platform independence.** All encodings are little-endian and independent of host byte order, word size and operating system; database directories can be moved between Windows and Linux.
- **Determinism.** Given the same input entries, options and creation time, the table builder, WAL writer and manifest writer produce byte-identical output, apart from compressed block payloads, which depend on the codec implementation. Golden vectors therefore use type None blocks or compare decompressed contents.
