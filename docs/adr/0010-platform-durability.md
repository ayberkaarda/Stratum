# 0010. Platform Durability on Unix and Windows

Status: Accepted
Date: 2026-11-30

## Context

The crash-consistency contract depends on durable file contents and namespace updates. File I/O must pass through `IFileSystem`; the BCL does not expose all required directory and rename durability primitives on both target platforms.

## Decision

Centralize native calls in PlatformDurability and all operations in IFileSystem. The database directory is flat. Tables, WALs and manifests use their final names directly; .dbtmp is reserved for CURRENT and has its own shared-counter number, distinct from the manifest. Register output numbers as pending before creation. Reserve both manifest and CURRENT staging numbers before encoding a snapshot, so its NextFileNumber covers both. Only local filesystems honoring durable writes, atomic replacement and locks are supported.

| Operation | Unix | Windows |
|---|---|---|
| Create table, WAL or manifest | Create exclusive final name, write contents, fsync file, open parent with O_RDONLY plus O_DIRECTORY and fsync parent before referencing or acknowledging | CreateFileW with GENERIC_READ plus GENERIC_WRITE, CREATE_NEW, FILE_ATTRIBUTE_NORMAL plus FILE_FLAG_WRITE_THROUGH, FILE_SHARE_READ plus FILE_SHARE_DELETE; write and FlushToDisk before referencing or acknowledging |
| Append and durable flush | Write full record, fsync file (not fdatasync), then publish durable offset | Write full record, RandomAccess.FlushToDisk or FileStream.Flush(true), then publish durable offset |
| Rename a non-CURRENT name if required | Same-directory rename, fsync parent | MoveFileExW with MOVEFILE_WRITE_THROUGH; add REPLACE_EXISTING only for an intentional replacement |
| Replace CURRENT | Allocate separate numbered .dbtmp, write manifest name plus LF, fsync temp, rename over CURRENT, fsync parent | Create numbered .dbtmp with write-through creation, write and flush; rename with SetFileInformationByHandle(FileRenameInfoEx) using FILE_RENAME_FLAG_REPLACE_IF_EXISTS plus FILE_RENAME_FLAG_POSIX_SEMANTICS on the temp handle, then FlushFileBuffers on that handle, then close. POSIX semantics let the replacement succeed while readers hold CURRENT open with FILE_SHARE_DELETE; MoveFileExW refuses with access denied in that case. Only when the volume rejects POSIX semantics (ERROR_INVALID_PARAMETER or ERROR_NOT_SUPPORTED) fall back to MoveFileExW with REPLACE_EXISTING plus WRITE_THROUGH, which requires no open handle on CURRENT |
| Truncate last-WAL suffix | ftruncate through IFileSystem, fsync file before recovery flush or advancing LogNumber | SetLength through IFileSystem, FlushToDisk before recovery flush or advancing LogNumber |
| Delete obsolete files | Unlink only after liveness check; fsync parent after deletion batch | Delete after releasing owned handles and pins; redundant files may survive a crash and are collected on reopen |

The create sequence on Windows uses CREATE_NEW=1 and FILE_FLAG_WRITE_THROUGH=0x80000000. Close the creation handle only after a successful required flush. Data handles allow FileShare.Read | FileShare.Delete; inspection opens use FileShare.ReadWrite | FileShare.Delete. CURRENT replacement uses the POSIX-semantics rename described in the table above; MOVEFILE_REPLACE_EXISTING=0x1 and MOVEFILE_WRITE_THROUGH=0x8 are used only by the MoveFileExW fallback on volumes that reject POSIX semantics. No directory flush is assumed on Windows. No manifest reference is appended until new file contents and names satisfy this sequence. Flush ordering is table write, table fsync, name persistence, manifest edit, manifest fsync, then WAL retirement. Rotation fsyncs the old WAL before writing the next.

Any required fsync, FlushToDisk, name-persistence or replacement failure fail-stops database writes and metadata installation. Preserve the first error, fail dependent waiters and require reopen. Never retry a failed fsync and report success: the operating system may have discarded dirty pages. Best-effort obsolete-file deletion failures are reported and retried separately; they never roll back committed state. Use fsync rather than fdatasync for uniform data/metadata coverage. On macOS ordinary fsync may leave device write caches dirty; a durability implementation needs fcntl(fd, F_FULLFSYNC) for the stronger flush. macOS remains compile-only with no tested durability claim.

LOCK is zero bytes and never deleted. Hold a FileShare.None handle for the entire database lifetime; stale file existence is irrelevant. Also reserve the canonical directory in a process-local registry before acquiring the OS lock. Unix BCL locking is advisory whole-file locking; reject DOTNET_SYSTEM_IO_DISABLEFILELOCKING when enabled, and do not claim support for network filesystems with unreliable locks. Read-only database sessions take the same exclusive lock using an existing file without writing; standalone inspection takes no database lock. Close all resources before releasing the lock.

Use the following LibraryImport declarations with checked return values and immediate Marshal.GetLastPInvokeError on failure. Unix flags come from per-platform constants (O_DIRECTORY differs across systems); SafeFileHandle owns every successful descriptor. Keep other OS operations in the BCL.

```csharp
[LibraryImport("libc", EntryPoint = "open", SetLastError = true,
    StringMarshalling = StringMarshalling.Utf8)]
internal static partial int OpenDirectory(string path, int flags);
[LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
internal static partial int SyncFile(int fd);
[LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
internal static partial int FullSync(int fd, int command);
[LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true,
    StringMarshalling = StringMarshalling.Utf16)]
internal static partial SafeFileHandle CreateFile(string path, uint access,
    uint share, nint security, uint disposition, uint flags, nint template);
[LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true,
    StringMarshalling = StringMarshalling.Utf16)]
[return: MarshalAs(UnmanagedType.Bool)]
internal static partial bool MoveFileEx(string source, string destination, uint flags);
```

OpenDirectory returns -1 on failure; SyncFile and FullSync return -1 on failure and 0 on success. CreateFile returns an invalid handle on failure; MoveFileEx returns false. Calls on descriptor integers hold the SafeFileHandle lease until completion. CreateFile uses null security/template pointers and validated flags; constants and structures live in the same isolated interop boundary.

## Alternatives considered

- Rely on ordinary close or buffered flush: rejected because it does not establish the specified crash durability guarantees.
- Use P/Invoke throughout storage code: rejected because the specification restricts native calls to a single durability class.
- Use a plain Windows rename without write-through: rejected because it does not request the required durable replacement behavior.

- ReplaceFileW: rejected because backup/replacement behavior does not give the selected write-through rename contract.
- BCL File.Move(overwrite: true): rejected for CURRENT because it does not expose MOVEFILE_WRITE_THROUGH.
- FILE_FLAG_WRITE_THROUGH without explicit flush: rejected because durable boundaries still require a successful flush; the flag is used together with flushing for new files.

## Consequences

Positive: durability ordering is explicit and native interop remains isolated and AOT-compatible. Negative: Unix and Windows require different implementations and platform-specific failure handling; durability guarantees still depend on the filesystem and device honoring flush requests.
