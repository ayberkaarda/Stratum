using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Stratum.Engine.IO;

/// <summary>The only native interop boundary. Failed durability requests are never retried.</summary>
internal static partial class PlatformDurability
{
    private const uint MoveReplaceExisting = 0x1;
    private const uint MoveWriteThrough = 0x8;
    private const uint GenericReadWrite = 0xC0000000;
    private const uint ShareReadDelete = 0x5;
    private const uint CreateNew = 1;
    private const uint NormalWriteThrough = 0x80000080;
    private const uint DeleteAccess = 0x10000;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint RenameReplaceExisting = 0x1;
    private const uint RenamePosixSemantics = 0x2;
    private const int LinuxDirectory = 0x10000;
    private const int MacDirectory = 0x100000;
    private const int MacFullSync = 51;

    internal static SafeFileHandle CreateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        }

        SafeFileHandle handle = CreateFileNative(WindowsPath(path), GenericReadWrite, ShareReadDelete, 0,
            CreateNew, NormalWriteThrough, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Failure("Exclusive file creation failed.", error);
        }

        return handle;
    }

    internal static void FlushFile(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            RandomAccess.FlushToDisk(handle);
        }
        else
        {
            WithDescriptor(handle, fullSync: OperatingSystem.IsMacOS());
        }
    }

    internal static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // Creation and rename request write-through; Windows has no BCL directory flush.
            return;
        }

        int flags = OperatingSystem.IsLinux() ? (RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 or Architecture.X86 => LinuxDirectory,
            Architecture.Arm64 or Architecture.Arm => 0x4000,
            _ => throw new PlatformNotSupportedException("Unsupported directory flag architecture."),
        }) | 0x80000
            : OperatingSystem.IsMacOS() ? MacDirectory | 0x1000000
            : throw new PlatformNotSupportedException("Directory durability is unsupported on this platform.");
        int descriptor;
        do
        {
            descriptor = OpenDirectory(directory, flags);
        }
        while (descriptor == -1 && Marshal.GetLastPInvokeError() == 4);
        if (descriptor == -1)
        {
            int error = Marshal.GetLastPInvokeError();
            throw Failure("Opening the directory for synchronization failed.", error);
        }

        using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        WithDescriptor(handle, fullSync: false);
    }

    internal static void RenameFile(string source, string destination, bool replace)
    {
        if (OperatingSystem.IsWindows())
        {
            if (replace && TryReplaceFile(source, destination))
            {
                return;
            }

            uint flags = MoveWriteThrough | (replace ? MoveReplaceExisting : 0);
            if (!MoveFileEx(WindowsPath(source), WindowsPath(destination), flags))
            {
                int error = Marshal.GetLastPInvokeError();
                throw Failure("Durable file rename failed.", error);
            }
        }
        else
        {
            // Installation is serialized by the exclusive database owner.
            if (!replace && File.Exists(destination))
            {
                throw new IOException("The destination already exists.");
            }

            File.Move(source, destination, overwrite: true);
        }
    }

    internal static bool ShouldFallbackFromPosixRename(int error) => error is 50 or 87;

    private static bool TryReplaceFile(string source, string destination)
    {
        using SafeFileHandle handle = CreateFileNative(WindowsPath(source), GenericReadWrite | DeleteAccess,
            ShareReadDelete, 0, OpenExisting, NormalWriteThrough, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            throw Failure("Opening the file for replacement failed.", error);
        }

        string target = WindowsPath(destination);
        int nameOffset = Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileName)).ToInt32();
        int nameLength = checked(target.Length * sizeof(char));
        int bufferLength = Math.Max(Marshal.SizeOf<FileRenameInfo>(), checked(nameOffset + nameLength + sizeof(char)));
        byte[]? rented = null;
        Span<byte> buffer = bufferLength <= 1024
            ? stackalloc byte[bufferLength]
            : (rented = ArrayPool<byte>.Shared.Rent(bufferLength)).AsSpan(0, bufferLength);
        try
        {
            buffer.Clear();
            var information = new FileRenameInfo
            {
                Options = new FileRenameOptions { Flags = RenameReplaceExisting | RenamePosixSemantics },
                RootDirectory = 0,
                FileNameLength = checked((uint)nameLength),
                FileName = 0,
            };
            MemoryMarshal.Write(buffer, in information);
            MemoryMarshal.AsBytes(target.AsSpan()).CopyTo(buffer[nameOffset..]);
            if (!SetFileInformationByHandle(handle, FileRenameInfoEx,
                ref MemoryMarshal.GetReference(buffer), checked((uint)buffer.Length)))
            {
                int error = Marshal.GetLastPInvokeError();
                if (ShouldFallbackFromPosixRename(error))
                {
                    // Dispose the source handle before the caller uses the write-through fallback.
                    return false;
                }

                throw Failure("Durable file replacement failed.", error);
            }

            if (!FlushFileBuffers(handle))
            {
                int error = Marshal.GetLastPInvokeError();
                throw Failure("Flushing the replaced file failed.", error);
            }

            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FileRenameOptions
    {
        [FieldOffset(0)]
        internal byte ReplaceIfExists;
        [FieldOffset(0)]
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfo
    {
        internal FileRenameOptions Options;
        internal nint RootDirectory;
        internal uint FileNameLength;
        // The first UTF-16 code unit marks the variable-length name, before trailing structure padding.
        internal ushort FileName;
    }

    private static void WithDescriptor(SafeFileHandle handle, bool fullSync)
    {
        bool acquired = false;
        try
        {
            handle.DangerousAddRef(ref acquired);
            int descriptor = checked((int)handle.DangerousGetHandle());
            int result;
            do
            {
                result = fullSync ? FullSync(descriptor, MacFullSync) : SyncFile(descriptor);
            }
            while (result != 0 && Marshal.GetLastPInvokeError() == 4);

            if (result != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                throw Failure("Required storage synchronization failed.", error);
            }
        }
        finally
        {
            if (acquired)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static string WindowsPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return full;
        }

        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static IOException Failure(string message, int error) => new(message, new Win32Exception(error));

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenDirectory(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int SyncFile(int descriptor);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FullSync(int descriptor, int command);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileNative(string path, uint access, uint share,
        nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string source, string destination, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref byte information, uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "FlushFileBuffers", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(SafeFileHandle handle);
}
