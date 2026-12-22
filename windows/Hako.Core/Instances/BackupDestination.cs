namespace Hako.Core.Instances;

/// <summary>A folder chosen for one backup outside the standard backup folders. Existing files are never replaced.</summary>
internal static class BackupDestination
{
    internal static string Validate(string directory, InstanceStore store)
    {
        // Device paths (\\?\ and \\.\) are not normalized, so they could point into a build unnoticed.
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\?\", StringComparison.Ordinal)
            || directory.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            throw new DirectoryNotFoundException("The destination must be an absolute folder path.");
        }

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException("The destination folder does not exist.");
        }

        foreach (var instance in store.List())
        {
            var build = store.GetInstanceDirectory(instance.Id);
            if ((path + Path.DirectorySeparatorChar).StartsWith(build + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The destination cannot be inside a build folder.");
            }
        }

        return path;
    }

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
