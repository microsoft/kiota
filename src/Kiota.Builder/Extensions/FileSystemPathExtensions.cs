using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Kiota.Builder.Extensions;

internal static partial class FileSystemPathExtensions
{
    internal static string ResolveFinalPath(string path, bool useOnDiskCasing = false)
    {
        var fullPath = Path.GetFullPath(path);
        var current = Path.GetPathRoot(fullPath) ?? throw new IOException("The filesystem path has no root.");
        var segments = new Stack<string>(Enumerable.Reverse(fullPath[current.Length..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)));
        var linkCount = 0;
        while (segments.TryPop(out var segment))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            var next = Path.Join(current, segment);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            var target = info.LinkTarget;
            if (target is null)
            {
                current = useOnDiskCasing && info.Exists ? Path.Join(current, GetOnDiskName(current, segment)) : next;
                continue;
            }
            if (++linkCount > 40)
                throw new IOException("Too many symbolic links in the filesystem path.");
            if (OperatingSystem.IsWindows())
                target = info.ResolveLinkTarget(false)?.FullName ?? throw new IOException("The filesystem path link could not be resolved.");
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target) ?? throw new IOException("The filesystem path link has no root.");
                target = target[current.Length..];
            }
            foreach (var targetSegment in Enumerable.Reverse(target.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)))
                segments.Push(targetSegment);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    internal static string GetOpenedFilePath(SafeFileHandle handle)
    {
        // FileStream.Name retains the opening pathname; resolving it again can follow a replacement link.
        // Windows/macOS need native handle queries; Linux exposes the opened file through procfs.
        if (OperatingSystem.IsWindows())
            return GetWindowsOpenedFilePath(handle);
        if (OperatingSystem.IsLinux())
        {
            // procfs refers to the open file description, not a second lookup of the untrusted pathname.
            var descriptorPath = FormattableString.Invariant($"/proc/self/fd/{handle.DangerousGetHandle().ToInt64()}");
            return new FileInfo(descriptorPath).ResolveLinkTarget(false)?.FullName ??
                throw new IOException("The opened external reference path could not be resolved.");
        }
        if (OperatingSystem.IsMacOS())
        {
            // macOS /dev/fd entries duplicate descriptors; they are not pathname symlinks like Linux procfs.
            // https://keith.github.io/xcode-man-pages/fd.4.html
            var buffer = new byte[1024];
            const int GetPath = 50;
            var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ?
                GetMacArm64FilePath(handle, GetPath, 0, 0, 0, 0, 0, 0, buffer) :
                GetMacFilePath(handle, GetPath, buffer);
            if (result == -1)
                throw new IOException("The opened external reference path could not be resolved.", new Win32Exception(Marshal.GetLastPInvokeError()));
            var length = Array.IndexOf(buffer, (byte)0);
            if (length < 0)
                throw new IOException("The opened external reference path is too long.");
            return Encoding.UTF8.GetString(buffer, 0, length);
        }
        throw new PlatformNotSupportedException("Validating opened external reference paths is not supported on this platform.");
    }

    [SupportedOSPlatform("windows")]
    private static string GetWindowsOpenedFilePath(SafeFileHandle handle)
    {
        // There is no managed equivalent for querying the final path of an already-open Windows handle.
        var buffer = new char[512];
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length)
        {
            buffer = new char[checked((int)length + 1)];
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length)
            throw new IOException("The opened external reference path could not be resolved.", new Win32Exception(Marshal.GetLastPInvokeError()));
        var path = new string(buffer, 0, (int)length);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static string GetOnDiskName(string directory, string name)
    {
        // A single entry differing only by casing means a case-insensitive file system.
        try
        {
            string? match = null;
            foreach (var entryName in Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName))
            {
                if (string.Equals(entryName, name, StringComparison.Ordinal))
                    return name;
                if (string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (match is not null)
                        return name;
                    match = entryName;
                }
            }
            return match ?? name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return name;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows")]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle handle, [Out] char[] path, uint pathLength, uint flags);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [SupportedOSPlatform("macos")]
    private static partial int GetMacFilePath(SafeFileHandle handle, int command, [Out] byte[] path);

    // Darwin ARM64 passes varargs on the stack. Occupy x2-x7 so the pointer is the first stack argument.
    // https://github.com/dotnet/runtime/issues/48752
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [SupportedOSPlatform("macos")]
    private static partial int GetMacArm64FilePath(SafeFileHandle handle, int command,
        long x2, long x3, long x4, long x5, long x6, long x7, [Out] byte[] path);
}
