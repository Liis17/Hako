using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hako.Core.Instances;

/// <summary>A folder chosen for one backup outside the standard backup folders. Existing files are never replaced.</summary>
internal static class BackupDestination
{
    internal static string Validate(string directory, InstanceStore store)
    {
        if (!Path.IsPathFullyQualified(directory) || Path.GetFullPath(directory) is var full
            && (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)))
        {
            throw new DirectoryNotFoundException("The destination must be an absolute folder path.");
        }

        var path = Path.TrimEndingDirectorySeparator(full);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException("The destination folder does not exist.");
        }

        // Real paths are compared, so a link, a short name or a substituted drive cannot lead into a build.
        var destination = FinalPath(path);
        foreach (var instance in store.List())
        {
            var build = store.GetInstanceDirectory(instance.Id);
            if (!Directory.Exists(build)) continue;
            build = FinalPath(build);
            if ((destination + Path.DirectorySeparatorChar).StartsWith(build + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The destination cannot be inside a build folder.");
            }
        }

        return path;
    }

    private static string FinalPath(string directory)
    {
        const int shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        using var handle = CreateFile(directory, 0, shareAll, 0, openExisting, backupSemantics, 0);
        var buffer = new char[32768];
        var length = handle.IsInvalid ? 0 : GetFinalPathNameByHandle(handle, buffer, buffer.Length, 0);
        if (length <= 0 || length >= buffer.Length)
        {
            throw new IOException("The destination folder cannot be checked.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return Path.TrimEndingDirectorySeparator(new string(buffer, 0, length));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, int access, int share, nint security, int disposition, int flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, int length, int flags);

    internal static string FreePath(string path)
    {
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var extension = Path.GetExtension(path);
        var candidate = path;
        for (var suffix = 2; InstanceBackup.EntryExists(candidate); suffix++) candidate = $"{stem} ({suffix}){extension}";
        return candidate;
    }

    /// <summary>Moves the finished archive to the path or, when it was taken meanwhile, to the next free one.</summary>
    internal static string Publish(string partialPath, string path)
    {
        while (true)
        {
            var target = FreePath(path);
            try
            {
                File.Move(partialPath, target);
                return target;
            }
            catch (IOException) when (InstanceBackup.EntryExists(target) && File.Exists(partialPath))
            {
            }
        }
    }
}
