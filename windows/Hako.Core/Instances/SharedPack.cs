using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hako.Core.Minecraft;

namespace Hako.Core.Instances;

public sealed record PackFile(string Path, string Name, bool Enabled, string? Icon,
    [property: JsonPropertyName("project_id")] string? ProjectId = null,
    [property: JsonPropertyName("version_id")] string? VersionId = null,
    string? Url = null, long Size = 0, string? Sha512 = null);

public sealed record PackProfile(string? LoaderVersion, int MemoryMiB, string Symbol,
    PackFile[] LocalFiles, string[] Extras);

public sealed record PackManifest(
    [property: JsonPropertyName("format_version")] int FormatVersion, string Name,
    [property: JsonPropertyName("minecraft_version")] string MinecraftVersion, string Loader,
    PackProfile Profile, [property: JsonPropertyName("modrinth_files")] PackFile[] ModrinthFiles, string? Icon)
{
    [JsonIgnore]
    public IEnumerable<PackFile> Items => ModrinthFiles.Concat(Profile.LocalFiles);
}

public sealed record PackPreview(PackManifest Manifest, IReadOnlyDictionary<string, byte[]> Icons)
{
    public bool WarnsAboutMemory(ulong physicalBytes) =>
        Manifest.Profile.MemoryMiB * 1048576d > physicalBytes * 0.8;
}

public sealed record PackImport(PackPreview Preview, string Path, string Sha256);

internal static class SharedPack
{
    internal const string Pending = ".hako-pending.hakopack";
    internal const long MaxSize = 1L << 30;
    internal const int MaxIcon = 4 << 20;
    internal const int IconBudget = 32 << 20;
    private static readonly ZipArchiveValidationLimits Limits = new(10000, MaxSize, 2L << 30, 4L << 30, 8 << 20);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "mods", "resourcepacks", "texturepacks", "saves", "datapacks", "logs", "crash-reports", "screenshots",
        "usercache.json", "launcher_accounts.json", "launcher_profiles.json", ".icons", "session.dat"
    };

    internal static bool IsExtra(string path)
    {
        try { ModpackPaths.Validate(path, allowBrackets: true); }
        catch (ModpackException) { return false; }
        return !Reserved.Contains(path.Split('/')[0]);
    }

    internal static async Task<PackImport> ReadAsync(string path, CancellationToken token, string? staging = null,
        string? expectedHash = null, bool legacy = false)
    {
        using var stream = File.OpenRead(path);
        var entries = ZipArchiveSupport.ScanCentralDirectory(path, Limits).Entries;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (expectedHash != null && !hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var index = new Dictionary<string, ZipArchiveEntryRecord>(StringComparer.OrdinalIgnoreCase);
        var collisionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (zip.Entries.Count != entries.Count) throw new InvalidDataException();
        foreach (var e in entries)
        {
            var key = e.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? e.Name[..^9] : e.Name;
            if (!collisionKeys.Add(key) || e.IsSymbolicLink || e.IsDirectory || zip.Entries[e.Index].FullName != e.Name ||
                !index.TryAdd(e.Name, e)) throw new InvalidDataException();
        }

        var buffer = new byte[81920];
        async Task CopyAsync(ZipArchiveEntryRecord entry, Stream output)
        {
            using var input = zip.Entries[entry.Index].Open();
            long total = 0;
            var crc = uint.MaxValue;
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                total += count;
                if (total > entry.Length) throw new InvalidDataException();
                crc = ZipArchiveSupport.UpdateCrc32(crc, buffer.AsSpan(0, count));
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (total != entry.Length || ZipArchiveSupport.FinishCrc32(crc) != entry.Crc32)
                throw new InvalidDataException();
        }

        async Task<byte[]> ReadBytes(string name, int limit)
        {
            if (!index.Remove(name, out var entry) || entry.Name != name || entry.Length > limit)
                throw new InvalidDataException();
            using var bytes = new MemoryStream();
            await CopyAsync(entry, bytes).ConfigureAwait(false);
            return bytes.ToArray();
        }

        var manifest = JsonSerializer.Deserialize(await ReadBytes("manifest.json", 1 << 20),
            HakoJsonContext.Default.PackManifest) ?? throw new InvalidDataException();
        var profile = manifest.Profile;
        if (manifest.FormatVersion != 1 || string.IsNullOrWhiteSpace(manifest.Name) ||
            string.IsNullOrWhiteSpace(manifest.MinecraftVersion) || ModLoaders.Parse(manifest.Loader) is not { } loader ||
            profile is not { MemoryMiB: > 0, LocalFiles: not null, Extras: not null, Symbol: not null } ||
            manifest.ModrinthFiles is null || manifest.Icon is not (null or "icon.png") ||
            (loader == InstanceModLoader.Vanilla ? profile.LoaderVersion != null : string.IsNullOrWhiteSpace(profile.LoaderVersion)) ||
            profile.Extras.Any(p => !IsExtra(p) || p.Contains('/'))) throw new InvalidDataException();

        var icons = new Dictionary<string, byte[]>();
        if (manifest.Icon != null)
        {
            var icon = await ReadBytes(manifest.Icon, MaxIcon);
            if (!icon.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new InvalidDataException();
            icons.Add(manifest.Icon, icon);
        }
        var extras = profile.Extras.ToHashSet(StringComparer.Ordinal);
        var paths = new ModpackPathRegistry(allowBrackets: true);
        var local = new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remoteSize = 0;
        var budget = IconBudget;
        foreach (var item in manifest.Items)
        {
            token.ThrowIfCancellationRequested();
            if (item == null || string.IsNullOrWhiteSpace(item.Name)) throw new InvalidDataException();
            ModpackPaths.Validate(item.Path, allowBrackets: true);
            var mod = item.Path.StartsWith("mods/", StringComparison.Ordinal);
            if (item.Path.Count(c => c == '/') != 1 || !names.Add(item.Path) ||
                (mod ? loader == InstanceModLoader.Vanilla || !item.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                     : !item.Path.StartsWith("resourcepacks/", StringComparison.Ordinal)))
                throw new InvalidDataException();
            if (item.Icon != null)
            {
                if (!item.Icon.StartsWith("overrides/.icons/", StringComparison.Ordinal)) throw new InvalidDataException();
                ModpackPaths.Validate(item.Icon);
                var bytes = await ReadBytes(item.Icon, Math.Min(MaxIcon, budget));
                budget -= bytes.Length;
                icons.Add(item.Icon, bytes);
            }
        }
        foreach (var item in manifest.ModrinthFiles)
        {
            if (item.ProjectId is not { Length: > 0 and <= 128 } || !item.ProjectId.All(char.IsAsciiLetterOrDigit) ||
                item.VersionId is not { Length: > 0 and <= 128 } || !item.VersionId.All(char.IsAsciiLetterOrDigit) ||
                string.IsNullOrWhiteSpace(item.Url) || item.Sha512 is not { Length: 128 } || !item.Sha512.All(Uri.IsHexDigit) ||
                item.Size is <= 0 or > 2147483648 || (remoteSize += item.Size) > 20L << 30 ||
                item.Path.StartsWith("resourcepacks/") && !item.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            paths.AddFile(item.Path);
        }
        foreach (var item in profile.LocalFiles)
        {
            if (item.ProjectId != null || item.Url != null) throw new InvalidDataException();
            local.Add(item.Path, item);
        }
        var present = new HashSet<string>();
        foreach (var entry in index.Values)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Name.StartsWith("overrides/", StringComparison.Ordinal)) throw new InvalidDataException();
            var relative = entry.Name[10..];
            paths.AddFile(relative);
            var parts = relative.Split('/', 3);
            var destination = relative;
            if (parts.Length >= 2 && local.TryGetValue(parts[0] + "/" + parts[1], out var file))
            {
                if (!relative.StartsWith(file.Path, StringComparison.Ordinal) ||
                    parts.Length == 3 && parts[0] != "resourcepacks" ||
                    parts.Length == 2 && parts[0] == "resourcepacks" && !file.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                present.Add(file.Path);
                destination = Destination(file, legacy) + relative[file.Path.Length..];
            }
            else if (!IsExtra(relative) || !extras.Contains(parts[0]))
                throw new InvalidDataException();

            if (staging == null) continue;
            var target = InstanceStorage.ContainedPath(destination, staging);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            await CopyAsync(entry, output).ConfigureAwait(false);
        }
        if (present.Count != local.Count) throw new InvalidDataException();
        return new PackImport(new PackPreview(manifest, icons), path, hash);
    }

    internal static string Destination(PackFile file, bool legacy)
    {
        if (file.Path.StartsWith("mods/", StringComparison.Ordinal))
            return file.Enabled ? file.Path : file.Path + ".disabled";
        return (file.Enabled ? "" : ".hako-disabled-") + (legacy ? "texturepacks/" : "resourcepacks/") +
            Path.GetFileName(file.Path);
    }
}
