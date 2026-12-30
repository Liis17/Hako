using System.IO.Compression;
using System.Text.Json;
using Hako.Core.Minecraft;

namespace Hako.Core.Instances;

internal sealed class ShareFolderOccupiedException : IOException;
internal sealed class MissingPackVersionException(string name) : IOException
{
    public string FileName { get; } = name;
}

public sealed record PackExport(Guid Id, PackPreview Preview, string[] Choices)
{
    internal Dictionary<string, InstanceContentItem> Sources { get; init; } = [];
}

public sealed class PackExporter(InstanceStore store, InstanceContent content, ModrinthClient modrinth)
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public Task<PackExport> PreviewAsync(Guid id, GameLaunchDefaults defaults, CancellationToken token) =>
        content.WithContentLeaseAsync(id, async (root, instance, ct) =>
        {
            var sources = await SourcesAsync(root, instance, ct);
            var versions = await VersionsAsync(modrinth, sources.Values.Select(x => x.Origin?.VersionID), ct);
            var projects = new Dictionary<string, ModrinthProject>();
            foreach (var batch in versions.Values.Select(x => x.ProjectId).Distinct().Chunk(50))
                foreach (var project in await modrinth.GetProjectsAsync(batch, ct)) projects[project.Id] = project;

            var icons = new Dictionary<string, byte[]>();
            var remote = new List<PackFile>();
            var local = new List<PackFile>();
            var budget = SharedPack.IconBudget;
            foreach (var (path, item) in sources)
            {
                ct.ThrowIfCancellationRequested();
                byte[]? image = null;
                PackFile file = new(path, item.LogicalName, item.Enabled, null);
                if (item.Origin is { Source: ModSource.Modrinth } origin)
                {
                    if (!versions.TryGetValue(origin.VersionID, out var version) || version.ProjectId != origin.ProjectID ||
                        version.Files.FirstOrDefault(f => f.Sha512.Equals(origin.Sha512, StringComparison.OrdinalIgnoreCase) &&
                            f.IsInstallable(Path.GetExtension(item.LogicalName))) is not { } match ||
                        match.Size != new FileInfo(item.Path).Length)
                        throw new MissingPackVersionException(item.LogicalName);
                    projects.TryGetValue(origin.ProjectID, out var project);
                    file = file with { Name = project?.Title ?? item.LogicalName, ProjectId = origin.ProjectID,
                        VersionId = version.Id, Url = match.Url.AbsoluteUri, Size = match.Size, Sha512 = match.Sha512 };
                    if (budget > 0 && project?.IconUrl is { } url)
                    {
                        try { image = await modrinth.DownloadImageAsync(url, ct); }
                        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or MojangException or TaskCanceledException) { }
                    }
                }
                if (budget > 0 && image == null)
                    image = await WorldBackup.TryReadPackIconAsync(item, ct);
                if (image is { Length: > 0 and <= SharedPack.MaxIcon } && image.Length <= budget)
                {
                    budget -= image.Length;
                    file = file with { Icon = $"overrides/.icons/{icons.Count}" };
                    icons.Add(file.Icon, image);
                }
                (file.ProjectId == null ? local : remote).Add(file);
            }

            if (InstanceBackup.ReadBuildIcon(root, instance) is { } icon) icons.Add("icon.png", icon);
            var game = InstanceStorage.ContainedPath("minecraft", root);
            var choices = Directory.EnumerateFileSystemEntries(game)
                .Where(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0)
                .Select(p => Path.GetFileName(p)).Where(SharedPack.IsExtra).Order().ToArray();
            var extras = choices.Where(p => p is "config" or "options.txt").ToArray();
            var memory = GameLaunchCoordinator.EffectiveParameters(instance, defaults).MaximumMemoryMiB;
            var profile = new PackProfile(instance.EffectiveLoaderVersion, memory, instance.IconSymbol, local.ToArray(), extras);
            var manifest = new PackManifest(1, instance.Name, instance.VersionID, instance.ModLoader.Id(), profile,
                remote.ToArray(), icons.ContainsKey("icon.png") ? "icon.png" : null);
            return new PackExport(id, new PackPreview(manifest, icons), choices) { Sources = sources };
        }, token);

    internal static async Task<Dictionary<string, ModrinthVersion>> VersionsAsync(ModrinthClient client,
        IEnumerable<string?> ids, CancellationToken token)
    {
        var versions = new Dictionary<string, ModrinthVersion>();
        foreach (var batch in ids.OfType<string>().Distinct().Chunk(50))
            foreach (var version in await client.GetVersionsAsync(batch, token).ConfigureAwait(false))
                versions[version.Id] = version;
        return versions;
    }

    private async Task<Dictionary<string, InstanceContentItem>> SourcesAsync(string root, GameInstance instance, CancellationToken ct)
    {
        if (instance.State != InstanceInstallationState.Ready) throw new InvalidOperationException();
        var sources = new Dictionary<string, InstanceContentItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in new[] { ModrinthContentKind.Mod, ModrinthContentKind.ResourcePack })
        {
            if (kind == ModrinthContentKind.Mod && instance.ModLoader == InstanceModLoader.Vanilla) continue;
            var prefix = kind == ModrinthContentKind.Mod ? "mods/" : "resourcepacks/";
            foreach (var item in await content.ListUnderLeaseAsync(root, instance, kind, true, ct))
                sources.Add(prefix + item.LogicalName, item);
        }
        // Imported .mrpack files can have a pinned CDN hash but no entry in the local content registry.
        if (instance.ModpackVersionID != null && ModpackPlan.Read(root) is { } plan)
        {
            var pinned = plan.Manifest.Files.Where(f => f.Downloads.Any(url => url.IdnHost == "cdn.modrinth.com"))
                .ToDictionary(f => f.Path, f => f.Hashes["sha512"], StringComparer.OrdinalIgnoreCase);
            var candidates = sources.Where(x => !x.Value.IsDirectory && x.Value.Origin == null && pinned.ContainsKey(x.Key)).ToList();
            if (candidates.Count > 0)
            {
                var matches = await modrinth.VersionsOfAsync(candidates.Select(x => x.Value.Path).ToArray(), ct);
                foreach (var (path, item) in candidates)
                    if (matches.TryGetValue(item.Path, out var match) && match.Sha512.Equals(pinned[path], StringComparison.OrdinalIgnoreCase))
                        sources[path] = item with { Origin = new ModOrigin { Source = ModSource.Modrinth,
                            ProjectID = match.ProjectId, VersionID = match.VersionId, Sha512 = match.Sha512 } };
            }
        }
        return sources;
    }

    public Task<string> CreateAsync(PackExport export, string[] extras, IProgress<double> progress, CancellationToken token) =>
        content.WithContentLeaseAsync(export.Id, async (root, instance, ct) =>
        {
            var sources = await SourcesAsync(root, instance, ct);
            var manifest = export.Preview.Manifest;
            if (manifest.MinecraftVersion != instance.VersionID || manifest.Loader != instance.ModLoader.Id() ||
                manifest.Profile.LoaderVersion != instance.EffectiveLoaderVersion ||
                sources.Count != export.Sources.Count || sources.Any(x => export.Sources.GetValueOrDefault(x.Key) != x.Value) ||
                extras.Except(export.Choices).Any()) throw new InvalidDataException();
            var files = new List<(string Path, string Source)>();
            void Add(string path, string source)
            {
                if (Directory.Exists(source))
                {
                    foreach (var entry in InstanceFileTree.Snapshot(source, null, ct).Where(e => !e.IsDirectory))
                        files.Add((path + "/" + entry.RelativePath, entry.FullPath));
                }
                else files.Add((path, source));
            }
            foreach (var file in manifest.Profile.LocalFiles) Add(file.Path, sources[file.Path].Path);
            foreach (var extra in extras) Add(extra, InstanceStorage.ContainedPath("minecraft/" + extra, root));
            manifest = manifest with { Profile = manifest.Profile with { Extras = extras } };
            if (store.List().Any(x => x.FolderName.Equals(InstanceStorage.ShareFolder, StringComparison.OrdinalIgnoreCase)))
                throw new ShareFolderOccupiedException();
            var folder = InstanceStorage.ContainedPath(InstanceStorage.ShareFolder, store.GameRoot, allowBaseReparsePoint: true);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{instance.FolderName}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}.hakopack");
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".partial");
            try
            {
                var total = files.Sum(f => new FileInfo(f.Source).Length);
                if (total > 4L << 30 || files.Count + export.Preview.Icons.Count >= 10000) throw new InvalidDataException();
                using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                {
                    using (var entry = zip.CreateEntry("manifest.json").Open())
                        JsonSerializer.Serialize(entry, manifest, HakoJsonContext.Default.PackManifest);
                    foreach (var (key, data) in export.Preview.Icons)
                    {
                        using var entry = zip.CreateEntry(key).Open();
                        await entry.WriteAsync(data, ct);
                    }
                    var buffer = new byte[81920];
                    long done = 0;
                    foreach (var (relative, source) in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        ModpackPaths.Validate(relative, allowBrackets: true);
                        using var input = File.OpenRead(InstanceStorage.ContainedPath(Path.GetRelativePath(root, source), root));
                        using var entry = zip.CreateEntry("overrides/" + relative, CompressionLevel.Fastest).Open();
                        int read;
                        while ((read = await input.ReadAsync(buffer, ct)) != 0)
                        {
                            await entry.WriteAsync(buffer.AsMemory(0, read), ct);
                            done += read;
                            progress.Report(0.9 * done / Math.Max(1, total));
                        }
                    }
                }
                await SharedPack.ReadAsync(temp, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, path);
                progress.Report(1);
                return path;
            }
            finally { File.Delete(temp); }
        }, token);
}
