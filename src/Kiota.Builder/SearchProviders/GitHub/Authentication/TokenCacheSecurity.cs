using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Kiota.Builder.SearchProviders.GitHub.Authentication;

[SuppressMessage("Interoperability", "CA2101:Specify marshaling for P/Invoke string arguments", Justification = "Unix paths explicitly use LPUTF8Str rather than platform ANSI marshaling.")]
internal static class TokenCacheSecurity
{
    private static readonly Lazy<uint> EffectiveUserId = new(GetEffectiveUserId);
    internal const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    internal const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static bool DeleteTemporaryDirectory(string temporaryDirectory, string directoryName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(temporaryDirectory);
        if (!Path.IsPathFullyQualified(temporaryDirectory))
            throw new ArgumentException("The temporary directory must be fully qualified.", nameof(temporaryDirectory));
        if (directoryName is not ("cache" or "backup"))
            throw new ArgumentOutOfRangeException(nameof(directoryName));
        ValidateTemporaryDirectoryAncestors(temporaryDirectory, cancellationToken);
        var kiotaDirectory = Path.Join(temporaryDirectory, Constants.TempDirectoryName);
        // A system temp directory can be shared. Validate each owned directory before traversing it.
        if (!EnsureDirectory(kiotaDirectory, false, false))
            return false;
        return DeleteDirectory(Path.Join(kiotaDirectory, directoryName));

        bool DeleteDirectory(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EnsureDirectory(path, false, false))
                return false;
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cannot clear temporary Kiota data because it contains a symbolic link or junction.");
                if (entry is DirectoryInfo)
                    DeleteDirectory(entry.FullName);
                else
                    File.Delete(entry.FullName);
            }
            Directory.Delete(path);
            return true;
        }
    }

    internal static void ValidateTemporaryDirectoryAncestors(string path, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(current))
                continue;
            var parent = Directory.GetParent(current);
            if (parent is not null)
                pending.Push(parent.FullName);

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (OperatingSystem.IsWindows())
                    throw UnsafeStorage(current);
                ValidateUnixLinkOwner(current);
                var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: false) ??
                    throw UnsafeStorage(current);
                if (!target.Exists)
                    throw UnsafeStorage(target.FullName);
                pending.Push(Path.TrimEndingDirectorySeparator(target.FullName));
                continue;
            }
            if ((attributes & FileAttributes.Directory) == 0)
                throw UnsafeStorage(current);
            if (OperatingSystem.IsWindows())
                ValidateWindows(current, new DirectoryInfo(current).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), false);
            else
                ValidateUnixAncestor(current, GetUnixStatusWithAcl(current, false));
        }
    }

    private static void ValidateUnixLinkOwner(string path)
    {
        var status = GetUnixStatus(path);
        var effectiveUserId = EffectiveUserId.Value;
        if ((status.Mode & 0xF000) != 0xA000 || status.UserId != effectiveUserId && status.UserId != 0)
            throw UnsafeStorage(path);
    }

    private static void ValidateUnixAncestor(string path, UnixStatus status)
    {
        var permissions = status.Mode & 0xFFF;
        var effectiveUserId = EffectiveUserId.Value;
        const int stickyBit = 0x200;
        const int privilegedBits = 0xC00;
        const int groupOrOtherWrite = 0x12;
        if (status.UserId != effectiveUserId && status.UserId != 0 ||
            (status.Mode & 0xF000) != 0x4000 ||
            (permissions & privilegedBits) != 0 ||
            (permissions & groupOrOtherWrite) != 0 && (permissions & stickyBit) == 0)
            throw UnsafeStorage(path);
    }

    internal static bool EnsureDirectory(string path, bool privateDirectory, bool createIfMissing = true)
    {
        if (!createIfMissing)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw UnsafeStorage(path);
        }
        if (OperatingSystem.IsWindows())
        {
            if (createIfMissing && !Directory.Exists(path))
            {
                var security = new DirectorySecurity();
                security.SetOwner(CurrentUser);
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(path).Create(security);
            }
            ValidateWindows(path, new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), privateDirectory);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (createIfMissing)
                Directory.CreateDirectory(path, DirectoryMode);
            ValidateUnix(path, GetUnixStatusWithAcl(path, privateDirectory), true, privateDirectory);
        }
        else
            throw new PlatformNotSupportedException("Private credential storage is not supported on this platform.");

        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw UnsafeStorage(path);
        return true;
    }

    internal static void ValidateFile(string path, bool privateFile = true)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw UnsafeStorage(path);
        if (OperatingSystem.IsWindows())
            ValidateWindows(path, new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), privateFile, false);
        else
            ValidateUnix(path, GetUnixStatusWithAcl(path, privateFile), false, privateFile);
    }

    internal static FileStream CreateFile(string path)
    {
        const FileOptions options = FileOptions.Asynchronous | FileOptions.WriteThrough;
        if (OperatingSystem.IsWindows())
        {
            var security = new FileSecurity();
            // Elevated Windows processes can otherwise create administrator-owned files.
            security.SetOwner(CurrentUser);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(System.IO.FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, options, security);
        }
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = System.IO.FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = options,
            UnixCreateMode = FileMode,
        });
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                ClearMacAcl(stream.SafeFileHandle);
                ValidateUnix(path, GetUnixStatus(path, stream.SafeFileHandle), false, true);
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned FileStream owns the native SafeFileHandle; failure paths dispose it.")]
    internal static FileStream OpenRead(string path, bool privateFile = true)
    {
        if (OperatingSystem.IsWindows())
        {
            var stream = new FileStream(path, System.IO.FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                ValidateWindows(path, stream.GetAccessControl(), privateFile, false);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        // O_NOFOLLOW rejects the final link; validated parents prevent cross-account path replacement.
        var noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 0x8000 : 0x20000;
        var flags = OperatingSystem.IsLinux() ? noFollow | 0x80000 : 0x100 | 0x1000000;
        var descriptor = Open(path, flags);
        if (descriptor < 0)
            throw new IOException("Unable to open the private credential cache.", new Win32Exception(Marshal.GetLastPInvokeError()));
        var handle = new SafeFileHandle((IntPtr)descriptor, true);
        try
        {
            ValidateUnix(path, GetUnixStatus(path, handle, privateFile), false, privateFile);
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ValidateUnix(string path, UnixStatus status, bool directory, bool privateEntry)
    {
        var expectedType = directory ? 0x4000 : 0x8000;
        var permissions = status.Mode & 0xFFF;
        if ((status.UserId != EffectiveUserId.Value && (privateEntry || status.UserId != 0)) ||
            (status.Mode & 0xF000) != expectedType ||
            (!directory && status.LinkCount != 1) ||
            (privateEntry && permissions != (int)(directory ? DirectoryMode : FileMode)) ||
            (!privateEntry && (permissions & 0xC12) != 0))
            throw UnsafeStorage(path);
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new IOException("Unable to identify the current user for private credential storage.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateWindows(string path, FileSystemSecurity security, bool privateEntry, bool directory = true)
    {
        var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
        if (owner is null || (!CurrentUser.Equals(owner) &&
            (privateEntry || !IsTrustedWindowsIdentity(owner))))
            throw UnsafeStorage(path);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                (!privateEntry && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) ||
                CurrentUser.Equals(rule.IdentityReference) ||
                rule.IdentityReference is SecurityIdentifier sid && IsTrustedWindowsIdentity(sid))
                continue;
            var prohibited = privateEntry ? FileSystemRights.FullControl :
                (FileSystemRights.Write & ~(directory ? FileSystemRights.CreateDirectories : 0)) | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            if ((rule.FileSystemRights & prohibited) != 0)
            {
                string details = $"AccessRule for identity \"{rule.IdentityReference.Value}\" with AccessControlType=\"{rule.AccessControlType}\" grants FileSystemRights=\"{rule.FileSystemRights}\", which contains prohibited rights \"{rule.FileSystemRights & prohibited}\".";
                throw UnsafeStorage(path, details);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedWindowsIdentity(SecurityIdentifier identity) =>
        identity.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        identity.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        // Windows volume roots can be owned by the Windows Modules Installer service.
        identity.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    private static IOException UnsafeStorage(string path, string? details = null)
    {
        string error = $"The credential cache in \"{path}\" has unsafe ownership, permissions, or links. Use a private per-user application-data directory and sign in again.";
        if (!string.IsNullOrEmpty(details))
        {
            error += Environment.NewLine + $"Details: {details}";
        }
        return new(error);
    }

    private readonly record struct UnixStatus(uint UserId, int Mode, uint LinkCount);

    internal static uint GetUnixFileLinkCount(string path) => GetUnixStatus(path).LinkCount;

    private static UnixStatus GetUnixStatusWithAcl(string path, bool privateEntry)
    {
        var status = GetUnixStatus(path);
        if (OperatingSystem.IsMacOS())
            ValidateMacAcl(path, MacGetAcl(path, 0x100), privateEntry);
        return status;
    }

    private static UnixStatus GetUnixStatus(string path)
    {
        if (OperatingSystem.IsLinux())
            return GetLinuxStatus(-100, path, 0x100);
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ?
                MacLStat64(path, out var status) : MacLStat(path, out status);
            if (result != 0)
                throw new IOException("Unable to validate credential cache ownership.", new Win32Exception(Marshal.GetLastPInvokeError()));
            return new(status.UserId, status.Mode, status.LinkCount);
        }
        throw new PlatformNotSupportedException();
    }

    private static UnixStatus GetUnixStatus(string path, SafeFileHandle handle, bool privateEntry = true)
    {
        if (OperatingSystem.IsLinux())
            return GetLinuxStatus(handle.DangerousGetHandle().ToInt32(), string.Empty, 0x1000);
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ?
            MacFStat64(handle, out var status) : MacFStat(handle, out status);
        if (result != 0)
            throw new IOException("Unable to validate the opened credential cache.", new Win32Exception(Marshal.GetLastPInvokeError()));
        ValidateMacAcl(path, MacGetFdAcl(handle, 0x100), privateEntry);
        return new(status.UserId, status.Mode, status.LinkCount);
    }

    private static void ValidateMacAcl(string path, IntPtr acl, bool privateEntry)
    {
        if (acl == IntPtr.Zero)
        {
            // Darwin reports ENOENT when the validated object has no extended ACL.
            if (Marshal.GetLastPInvokeError() == 2)
                return;
            throw new IOException("Unable to validate credential cache access controls.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        try
        {
            var entryId = 0;
            int result;
            while ((result = MacGetAclEntry(acl, entryId, out var entry)) == 0)
            {
                entryId = -1;
                if (MacGetAclTag(entry, out var tag) != 0 || tag is not (1 or 2))
                    throw UnsafeStorage(path);
                if (tag == 1)
                {
                    // HTTP caches permit read-only grants; credentials reject every additional grant.
                    const ulong readOnlyPermissions = (1UL << 1) | (1UL << 7) | (1UL << 9) | (1UL << 11) | (1UL << 20);
                    if (privateEntry || MacGetAclPermissions(entry, out var permissions) != 0 ||
                        (permissions & ~readOnlyPermissions) != 0)
                        throw UnsafeStorage(path);
                }
            }
            if (result != -1 || Marshal.GetLastPInvokeError() != 22)
                throw new IOException("Unable to enumerate credential cache access controls.");
        }
        finally
        {
            _ = MacFreeAcl(acl);
        }
    }

    private static void ClearMacAcl(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Extended access-control cleanup is supported only on macOS.");
        var emptyAcl = MacInitAcl(1);
        if (emptyAcl == IntPtr.Zero)
            throw new IOException("Unable to establish private credential-cache access controls.", new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            if (MacSetFdAcl(handle, emptyAcl) != 0)
                throw new IOException("Unable to establish private credential-cache access controls.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            _ = MacFreeAcl(emptyAcl);
        }
    }

    private static UnixStatus GetLinuxStatus(int descriptor, string path, int flags)
    {
        try
        {
            if (LinuxStatX(descriptor, path, flags, 0x1F, out var status) != 0 || (status.Mask & 0x1F) != 0x1F)
                throw new IOException("Unable to validate credential cache ownership.", new Win32Exception(Marshal.GetLastPInvokeError()));
            return new(status.UserId, status.Mode, status.LinkCount);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("Private credential storage requires Linux statx support.", ex);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatus
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint LinkCount;
        [FieldOffset(20)] internal uint UserId;
        [FieldOffset(28)] internal ushort Mode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStatus
    {
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(6)] internal ushort LinkCount;
        [FieldOffset(16)] internal uint UserId;
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinuxStatX(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStatus status);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacLStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStatus status);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacLStat64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStatus status);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacFStat(SafeFileHandle handle, out MacStatus status);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacFStat64(SafeFileHandle handle, out MacStatus status);

    [DllImport("libc", EntryPoint = "acl_get_file", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern IntPtr MacGetAcl([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int type);

    [DllImport("libc", EntryPoint = "acl_get_fd_np", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern IntPtr MacGetFdAcl(SafeFileHandle handle, int type);

    [DllImport("libc", EntryPoint = "acl_init", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern IntPtr MacInitAcl(int count);

    [DllImport("libc", EntryPoint = "acl_set_fd", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacSetFdAcl(SafeFileHandle handle, IntPtr acl);

    [DllImport("libc", EntryPoint = "acl_get_entry", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacGetAclEntry(IntPtr acl, int entryId, out IntPtr entry);

    [DllImport("libc", EntryPoint = "acl_get_tag_type", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacGetAclTag(IntPtr entry, out int tag);

    [DllImport("libc", EntryPoint = "acl_get_permset_mask_np", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacGetAclPermissions(IntPtr entry, out ulong permissions);

    [DllImport("libc", EntryPoint = "acl_free")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MacFreeAcl(IntPtr acl);
}
