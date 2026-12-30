using System.Security.Cryptography;
using Hako.Core.Instances;

namespace Hako.Core.Minecraft;

public sealed partial class ModpackInstaller
{
    public Task<PackImport> InspectSharedAsync(string path, CancellationToken token) =>
        Task.Run(() => SharedPack.ReadAsync(path, token), token);

    public async Task<GameInstance> QueueSharedAsync(PackImport pack, string name, InstanceStore store,
        InstallationCoordinator installations, CancellationToken token)
    {
        var manifest = pack.Preview.Manifest;
        var profile = manifest.Profile;
        var loader = ModLoaders.Parse(manifest.Loader) ?? throw new InvalidDataException();
        var catalog = await _minecraft.CatalogAsync(token).ConfigureAwait(false);
        var game = catalog.Versions.FirstOrDefault(v => v.Id == manifest.MinecraftVersion)
            ?? throw new ModpackException(ModpackError.InvalidManifest);
        var prepared = await _minecraft.PrepareAsync(game, token).ConfigureAwait(false);
        if (loader.UsesLoaderProfile())
            await LoaderCatalog.RequireAsync(_minecraft, loader, game.Id, profile.LoaderVersion, token).ConfigureAwait(false);
        if (loader == InstanceModLoader.Fabric &&
            !(await _fabric.GetLoaderVersionsAsync(game.Id, token).ConfigureAwait(false)).Any(v => v.Version == profile.LoaderVersion))
            throw new ModpackException(ModpackError.InvalidManifest);

        var temp = ".hako-share-" + Guid.NewGuid().ToString("N");
        using var reservation = store.ReserveTemporaryName(temp);
        Directory.CreateDirectory(store.GameRoot);
        var staged = InstanceStorage.ContainedPath(temp, store.GameRoot, allowBaseReparsePoint: true);
        try
        {
            using (var input = File.OpenRead(pack.Path))
            using (var copy = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (input.Length > SharedPack.MaxSize) throw new InvalidDataException();
                await input.CopyToAsync(copy, token).ConfigureAwait(false);
                copy.Position = 0;
                if (Convert.ToHexString(await SHA256.HashDataAsync(copy, token).ConfigureAwait(false)) != pack.Sha256)
                    throw new InvalidDataException();
            }

            var draft = new InstanceDraft
            {
                Name = name,
                IconData = pack.Preview.Icons.GetValueOrDefault("icon.png"),
                IconSymbol = profile.Symbol,
                ModLoader = loader,
                LoaderVersion = loader.UsesLoaderProfile() ? profile.LoaderVersion : null,
                FabricConfiguration = loader == InstanceModLoader.Fabric ? new FabricConfiguration(profile.LoaderVersion!) : null,
                Parameters = new InstanceParameters { MaximumMemoryMiB = profile.MemoryMiB },
                StagedPack = staged,
                PackSha256 = pack.Sha256
            };
            token.ThrowIfCancellationRequested();
            return await installations.CreateAndEnqueueAsync(draft, prepared, prepared.Manifest.LegacyTexturepacks)
                .ConfigureAwait(false);
        }
        finally { File.Delete(staged); }
    }

    internal async Task InstallSharedAsync(string root, GameInstance instance, IProgress<InstallationProgress> progress,
        CancellationToken token)
    {
        progress.Report(new InstallationProgress(InstallationProgressStage.PreparingModpack));
        var staging = InstanceStorage.ContainedPath(".hako-share-" + Guid.NewGuid().ToString("N"), root);
        Directory.CreateDirectory(staging);
        try
        {
            var pack = await SharedPack.ReadAsync(InstanceStorage.ContainedPath(SharedPack.Pending, root), token,
                staging, instance.PendingPackSha256, instance.LegacyTexturepacks).ConfigureAwait(false);
            var manifest = pack.Preview.Manifest;
            if (manifest.MinecraftVersion != instance.VersionID || manifest.Loader != instance.ModLoader.Id() ||
                manifest.Profile.LoaderVersion != instance.EffectiveLoaderVersion)
                throw new ModpackException(ModpackError.InvalidManifest);
            var remote = manifest.ModrinthFiles;
            var versions = await PackExporter.VersionsAsync(_modrinth, remote.Select(f => f.VersionId), token).ConfigureAwait(false);
            var mods = new ModRegistry();
            var packs = new ModRegistry();
            var total = remote.Sum(f => f.Size);
            long done = 0;
            foreach (var item in remote)
            {
                token.ThrowIfCancellationRequested();
                var mod = item.Path.StartsWith("mods/", StringComparison.Ordinal);
                if (!versions.TryGetValue(item.VersionId!, out var version) || version.ProjectId != item.ProjectId ||
                    version.Files.FirstOrDefault(f => f.Url.AbsoluteUri == item.Url && f.Size == item.Size &&
                        f.Sha512.Equals(item.Sha512, StringComparison.OrdinalIgnoreCase) &&
                        f.IsInstallable(mod ? ".jar" : ".zip")) is not { } file)
                    throw new ModpackException(ModpackError.DamagedFile);
                progress.Report(new InstallationProgress(InstallationProgressStage.DownloadingModpack, done, total));
                var path = SharedPack.Destination(item, instance.LegacyTexturepacks);
                await _modrinth.DownloadFileAsync(file, InstanceStorage.ContainedPath(path, staging), token).ConfigureAwait(false);
                done += file.Size;
                (mod ? mods : packs).Files.Add(Path.GetFileName(item.Path).ToLowerInvariant(), new ModOrigin
                {
                    Source = ModSource.Modrinth, ProjectID = version.ProjectId, VersionID = version.Id,
                    Sha512 = file.Sha512, VersionNumber = version.VersionNumber, FileType = file.FileType,
                    PageURL = new Uri($"https://modrinth.com/{(mod ? "mod" : "resourcepack")}/{version.ProjectId}")
                });
            }

            progress.Report(new InstallationProgress(InstallationProgressStage.InstallingModpackContents, done, total));
            var game = InstanceStorage.ContainedPath("minecraft", root);
            foreach (var entry in InstanceFileTree.Snapshot(staging, null, token).Where(e => !e.IsDirectory))
            {
                token.ThrowIfCancellationRequested();
                var path = InstanceStorage.ContainedPath(entry.RelativePath, game);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Move(entry.FullPath, path, overwrite: true);
            }
            if (mods.Files.Count > 0) InstanceContent.WriteRegistry(root, mods);
            if (packs.Files.Count > 0) InstanceContent.WriteRegistry(root, ".hako-resourcepacks.json", packs);
        }
        finally { DeleteOwnedStaging(staging); }
    }
}
