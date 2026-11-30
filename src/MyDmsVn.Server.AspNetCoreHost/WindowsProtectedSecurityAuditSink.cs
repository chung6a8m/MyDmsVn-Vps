using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using MyDmsVn.Server.Application.Identity;

namespace MyDmsVn.Server.HttpHost;

// An existing private local Windows destination. The Host never provisions or
// repairs storage. Every lookup after the volume root is relative to a retained
// directory handle; metadata and ACL checks describe those actual open objects.
[SupportedOSPlatform("windows")]
internal sealed class WindowsProtectedSecurityAuditSink : ISecurityAuditSink
{
    private const uint ReadControl = 0x20000;
    private const uint ReadAttributes = 0x80;
    private const uint ListDirectory = 1;
    private const uint Synchronize = 0x100000;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareRead = 1;
    private const uint ShareReadWrite = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SynchronousIo = 0x20;
    private const uint NonDirectoryFile = 0x40;
    private const int LockViolation = 33;
    private const string FailureMessage = "Protected security audit storage is unavailable.";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private readonly string _volumeRoot;
    private readonly string[] _components;
    private readonly int _rootDepth;
    private readonly SecurityIdentifier _owner;

    internal WindowsProtectedSecurityAuditSink(WebHostOptions options)
    {
        var root = options.Web6CandidateRoot ??
            throw new ArgumentException("A configured audit root is required.", nameof(options));
        var path = options.SecurityAuditPath ??
            throw new ArgumentException("A configured audit file is required.", nameof(options));
        _volumeRoot = Path.GetPathRoot(root) ?? throw new ArgumentException("A local audit volume is required.", nameof(options));
        if (root.Length <= _volumeRoot.Length ||
            !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("An audit file inside its configured root is required.", nameof(options));
        _components = path.Substring(_volumeRoot.Length).Split(Path.DirectorySeparatorChar);
        _rootDepth = root.Substring(_volumeRoot.Length).Split(Path.DirectorySeparatorChar).Length;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            _owner = identity.User ?? throw new IOException();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException
            or InvalidOperationException or NotSupportedException or IOException)
        {
            throw new IOException(FailureMessage);
        }

        // Startup must prove the existing file can be locked and durably flushed
        // before HostStartupChecks admits a listener.
        Append(null, CancellationToken.None);
    }

    public Task WriteAsync(SecurityAuditEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        Append(ProtectedSecurityAuditJson.Encode(entry), cancellationToken);
        return Task.CompletedTask;
    }

    private void Append(byte[]? line, CancellationToken token)
    {
        var parents = new List<SafeFileHandle>();
        try
        {
            token.ThrowIfCancellationRequested();
            if (new DriveInfo(_volumeRoot).DriveType != DriveType.Fixed)
                throw new IOException();
            var volume = CreateFile(_volumeRoot, ReadControl | ReadAttributes | ListDirectory | Synchronize,
                ShareRead, IntPtr.Zero, 3, 0x02000000 | OpenReparsePoint, IntPtr.Zero);
            if (volume.IsInvalid)
            {
                volume.Dispose();
                throw new IOException();
            }
            parents.Add(volume);
            CheckDirectory(volume, privateDirectory: false, candidateRoot: false);
            if (!GetVolumeInformationByHandle(volume, IntPtr.Zero, 0, out _, out _, out var volumeFlags, IntPtr.Zero, 0) ||
                (volumeFlags & 0x8) == 0) // FILE_PERSISTENT_ACLS
                throw new IOException();

            for (var index = 0; index < _components.Length - 1; index++)
            {
                var child = OpenRelative(parents[^1], _components[index], directory: true, writable: false);
                parents.Add(child);
                CheckDirectory(child, privateDirectory: index + 1 >= _rootDepth,
                    candidateRoot: index + 1 == _rootDepth);
            }

            using var file = OpenRelative(parents[^1], _components[^1], directory: false, writable: true);
            var original = CheckFile(file);
            CheckLinkedFile(parents[^1], original);
            var overlapped = default(NativeOverlapped);
            var locked = false;
            try
            {
                AcquireLock(file, ref overlapped, token);
                locked = true;
                token.ThrowIfCancellationRequested();
                // A writer may have waited behind another process. Revalidate
                // the complete retained chain and private destination now.
                CheckParents(parents);
                RequireSameFile(original, CheckFile(file));
                CheckLinkedFile(parents[^1], original);
                if (line != null)
                    RandomAccess.Write(file, line, RandomAccess.GetLength(file));
                RandomAccess.FlushToDisk(file);
                CheckParents(parents);
                RequireSameFile(original, CheckFile(file));
                CheckLinkedFile(parents[^1], original);
            }
            finally
            {
                if (locked && !UnlockFileEx(file, 0, uint.MaxValue, uint.MaxValue, ref overlapped))
                    throw new IOException();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or InvalidOperationException or NotSupportedException or TypeLoadException or OverflowException)
        {
            // Preserve cancellation. Storage failures never disclose paths,
            // Windows identities, native status values or original exceptions.
            throw new IOException(FailureMessage);
        }
        finally
        {
            for (var index = parents.Count - 1; index >= 0; index--)
                parents[index].Dispose();
        }
    }

    private void CheckParents(IReadOnlyList<SafeFileHandle> parents)
    {
        for (var index = 0; index < parents.Count; index++)
            CheckDirectory(parents[index], privateDirectory: index >= _rootDepth,
                candidateRoot: index == _rootDepth);
    }

    private void CheckDirectory(SafeFileHandle handle, bool privateDirectory, bool candidateRoot)
    {
        var metadata = Metadata(handle);
        if ((metadata.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            (metadata.Attributes & FileAttributes.Directory) == 0)
            throw new IOException();
        if (privateDirectory) RequirePrivateAccess(handle, candidateRoot);
    }

    private FileIdentity CheckFile(SafeFileHandle handle)
    {
        var metadata = Metadata(handle);
        if ((metadata.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0 ||
            metadata.Links != 1)
            throw new IOException();
        RequirePrivateAccess(handle, candidateRoot: false);
        if (!GetFileInformationByHandleEx(handle, 18, out var identity, (uint)Marshal.SizeOf<FileIdentity>()) ||
            identity.Low == 0 && identity.High == 0)
            throw new IOException();
        return identity;
    }

    private void CheckLinkedFile(SafeFileHandle parent, FileIdentity expected)
    {
        using var linked = OpenRelative(parent, _components[^1], directory: false, writable: false);
        RequireSameFile(expected, CheckFile(linked));
    }

    private static void RequireSameFile(FileIdentity expected, FileIdentity actual)
    {
        if (expected.Volume != actual.Volume || expected.Low != actual.Low || expected.High != actual.High)
            throw new IOException();
    }

    private static FileInformation Metadata(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var value))
            throw new IOException();
        return value;
    }

    private void RequirePrivateAccess(SafeFileHandle handle, bool candidateRoot)
    {
        var descriptor = IntPtr.Zero;
        try
        {
            if (GetSecurityInfo(handle, 1, 0x5, out _, out _, out _, out _, out descriptor) != 0 ||
                descriptor == IntPtr.Zero)
                throw new IOException();
            var length = GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 1024 * 1024) throw new IOException();
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0);
            if (security.Owner == null || !_owner.Equals(security.Owner) || security.DiscretionaryAcl == null ||
                (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
                candidateRoot && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
                throw new IOException();
            foreach (GenericAce rule in security.DiscretionaryAcl)
            {
                if (rule is not CommonAce ace || ace.IsCallback ||
                    ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                    throw new IOException();
                if (!_owner.Equals(ace.SecurityIdentifier) && !SystemAccount.Equals(ace.SecurityIdentifier) &&
                    !Administrators.Equals(ace.SecurityIdentifier))
                    throw new IOException();
            }
        }
        finally
        {
            if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor);
        }
    }

    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, bool directory, bool writable)
    {
        const uint caseInsensitive = 0x40, dontReparse = 0x1000;
        var buffer = IntPtr.Zero;
        var objectName = IntPtr.Zero;
        var retained = false;
        try
        {
            parent.DangerousAddRef(ref retained);
            buffer = Marshal.StringToHGlobalUni(name);
            objectName = Marshal.AllocHGlobal(Marshal.SizeOf<NativeUnicodeString>());
            Marshal.StructureToPtr(new NativeUnicodeString
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                Buffer = buffer
            }, objectName, fDeleteOld: false);
            var attributes = new NativeObjectAttributes
            {
                Length = Marshal.SizeOf<NativeObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = objectName,
                Attributes = caseInsensitive | dontReparse
            };
            // No FILE_DIRECTORY_FILE/FILE_OPEN_REPARSE_POINT combination:
            // validate directory type on the returned no-follow handle.
            var access = ReadControl | ReadAttributes | Synchronize |
                (directory ? ListDirectory : writable ? GenericWrite : 0);
            var status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero,
                0x80, directory ? ShareRead : ShareReadWrite, 1,
                OpenReparsePoint | SynchronousIo | (directory ? 0 : NonDirectoryFile), IntPtr.Zero, 0);
            if (status >= 0 && handle != null && !handle.IsInvalid) return handle;
            handle?.Dispose();
            throw new IOException();
        }
        finally
        {
            Marshal.FreeHGlobal(objectName);
            Marshal.FreeHGlobal(buffer);
            if (retained) parent.DangerousRelease();
        }
    }

    private static void AcquireLock(SafeFileHandle file, ref NativeOverlapped overlapped, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (LockFileEx(file, 3, 0, uint.MaxValue, uint.MaxValue, ref overlapped)) return;
            if (Marshal.GetLastWin32Error() != LockViolation || watch.Elapsed >= LockTimeout)
                throw new IOException();
            if (token.CanBeCanceled) token.WaitHandle.WaitOne(10);
            else Thread.Sleep(10);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeUnicodeString
    {
        internal ushort Length, MaximumLength;
        internal IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeObjectAttributes
    {
        internal int Length;
        internal IntPtr RootDirectory, ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIoStatus
    {
        internal IntPtr Status;
        internal UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlapped
    {
        internal UIntPtr Internal, InternalHigh;
        internal uint Offset, OffsetHigh;
        internal IntPtr Event;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        internal uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        internal ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref NativeObjectAttributes attributes,
        out NativeIoStatus status, IntPtr allocationSize, uint fileAttributes, uint share,
        uint disposition, uint options, IntPtr extendedAttributes, uint extendedAttributesLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileIdentity information, uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandle(SafeFileHandle handle, IntPtr name, uint nameLength,
        out uint serial, out uint maximumComponentLength, out uint flags, IntPtr fileSystem, uint fileSystemLength);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint securityInformation,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved,
        uint lowLength, uint highLength, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnlockFileEx(SafeFileHandle file, uint reserved,
        uint lowLength, uint highLength, ref NativeOverlapped overlapped);
}
