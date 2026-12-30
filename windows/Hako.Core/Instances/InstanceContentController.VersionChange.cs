using System.Runtime.Versioning;
using Hako.Core.Minecraft;

namespace Hako.Core.Instances;

public enum VersionChangeItemStatus
{
    /// <summary>The installed file already supports the new version.</summary>
    Compatible,
    /// <summary>Another Modrinth version of the same project supports the new version and replaces the file.</summary>
    Update,
    /// <summary>Nothing compatible exists; the user chooses whether the file is removed or disabled.</summary>
    Incompatible,
    /// <summary>Compatibility can't be determined (local file without metadata); the file is kept as is.</summary>
    Unknown
}

public enum VersionChangeIncompatibleAction
{
    Remove,
    Disable
}

public sealed record VersionChangeItem(
    InstanceContentTarget Target,
    string? WorldName,
    InstanceContentItem Item,
    VersionChangeItemStatus Status,
    string? NewVersionNumber = null);

public sealed record VersionChangeResult(bool Succeeded, ContentFailure? Failure, int Updated, int Removed, int Disabled);

/// <summary>
/// A checked switch of a build to another Minecraft version or Fabric Loader. Replacement files are already downloaded
/// and verified into a private staging folder, which <see cref="Dispose"/> deletes.
/// </summary>
public sealed class InstanceVersionChangePlan : IDisposable
{
    internal InstanceVersionChangePlan(GameInstance instance, PreparedInstallation minecraft, FabricConfiguration? fabric,
        string? loaderVersion, IReadOnlyList<InstanceContentTarget> targets, IReadOnlyList<VersionChangeItem> items,
        IReadOnlyDictionary<string, VersionChangeReplacement> replacements, string staging)
    {
        Instance = instance;
        Minecraft = minecraft;
        FabricConfiguration = fabric;
        LoaderVersion = loaderVersion;
        Targets = targets;
        Items = items;
        Replacements = replacements;
        Staging = staging;
    }

    public Guid InstanceId => Instance.Id;
    public PreparedInstallation Minecraft { get; }
    public InstanceModLoader ModLoader => Instance.ModLoader;
    public string? LoaderVersion { get; }
    public FabricConfiguration? FabricConfiguration { get; }
    public IReadOnlyList<VersionChangeItem> Items { get; }
    public bool HasIncompatible => Items.Any(item => item.Status == VersionChangeItemStatus.Incompatible);
    internal GameInstance Instance { get; }
    internal IReadOnlyList<InstanceContentTarget> Targets { get; }
    /// <summary>Staged replacement for an <see cref="VersionChangeItemStatus.Update"/> item, keyed by the item's path.</summary>
    internal IReadOnlyDictionary<string, VersionChangeReplacement> Replacements { get; }
    internal string Staging { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Staging)) Directory.Delete(Staging, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed record VersionChangeReplacement(string Path, string Filename, string CurrentSha512, ModOrigin Origin);

public sealed partial class InstanceContentController
{
    /// <summary>
    /// Checks every mod, resource pack and world datapack of the build against <paramref name="minecraft"/> and, for
    /// Fabric builds, <paramref name="loaderVersion"/>. Nothing in the build changes; the caller disposes the plan.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public async Task<InstanceVersionChangePlan> PlanVersionChangeAsync(Guid instanceId, PreparedInstallation minecraft,
        string? loaderVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(minecraft);
        var instance = FindInstance(instanceId);
        if (instance.PendingPackSha256 != null) throw ControllerException.With(ContentFailureCode.BuildInstalling);
        if (_store.ManagementBlockedError(instance) is { } blocked)
            throw ControllerException.With(blocked == InstanceStorageError.BuildInstalling
                ? ContentFailureCode.BuildInstalling : ContentFailureCode.BuildBusy);
        if (instance.Architecture is { } pinned && !string.Equals(pinned, minecraft.Architecture.ToString(), StringComparison.Ordinal))
            throw new ArgumentException("The version must be prepared for the build's architecture.", nameof(minecraft));
        // The pack folder differs between legacy and modern versions; moving packs between them isn't supported.
        if (minecraft.Manifest.LegacyTexturepacks != instance.LegacyTexturepacks)
            throw ControllerException.With(ContentFailureCode.VersionChangeLegacyPacks, ("version", minecraft.Version.Id));

        var minecraftVersion = minecraft.Version.Id;
        var java = minecraft.Manifest.Java.MajorVersion;
        var fabric = instance.ModLoader == InstanceModLoader.Fabric
            ? await PrepareFabricAsync(instance, minecraftVersion, java,
                loaderVersion ?? throw new ArgumentNullException(nameof(loaderVersion)), cancellationToken).ConfigureAwait(false)
            : null;
        if (instance.ModLoader.UsesLoaderProfile())
            await LoaderCatalog.RequireAsync(_mojang ?? throw new InvalidOperationException(), instance.ModLoader,
                minecraftVersion, loaderVersion, cancellationToken).ConfigureAwait(false);
        if (minecraftVersion == instance.VersionID && loaderVersion == instance.EffectiveLoaderVersion)
            throw ControllerException.With(ContentFailureCode.VersionUnchanged);

        var root = _store.GetInstanceDirectory(instanceId);
        var targets = new List<(InstanceContentTarget Target, string? WorldName)>();
        if (instance.ModLoader != InstanceModLoader.Vanilla) targets.Add((InstanceContentTarget.Mods, null));
        targets.Add((InstanceContentTarget.Packs, null));
        foreach (var world in await new InstanceWorlds(_store).ListAsync(instanceId, cancellationToken).ConfigureAwait(false))
            targets.Add((InstanceContentTarget.WorldDatapacks(world.Id), world.Name));

        var staging = Path.Combine(Path.GetTempPath(), "Hako-VersionChange-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var items = new List<VersionChangeItem>();
            var replacements = new Dictionary<string, VersionChangeReplacement>(StringComparer.OrdinalIgnoreCase);
            foreach (var (target, worldName) in targets)
            {
                ValidateTargetSnapshot(instance, root, target);
                var (listed, _) = await ListWithRegistryFallbackAsync(instance, target, cancellationToken).ConfigureAwait(false);
                items.AddRange(await PlanTargetAsync(target, worldName, listed, minecraftVersion, instance.ModLoader, fabric, java, staging,
                    replacements, cancellationToken).ConfigureAwait(false));
            }

            return new InstanceVersionChangePlan(instance, minecraft, fabric, loaderVersion, targets.Select(entry => entry.Target).ToArray(),
                items, replacements, staging);
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }
    }

    /// <summary>
    /// Applies a checked plan under the build's content lease: replaces updated files, removes (to the Recycle Bin) or
    /// disables incompatible ones and records the new version, which queues the build for reinstallation.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public async Task<VersionChangeResult> ApplyVersionChangeAsync(InstanceVersionChangePlan plan,
        VersionChangeIncompatibleAction incompatibleAction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        int updated = 0, removed = 0, disabled = 0;
        var result = await RunMutationAsync(plan.InstanceId, InstanceContentTarget.Packs, InstanceContentOperation.VersionChange,
            async (operation, root, instance, token) =>
            {
                operation.ClearsUpdates = true;
                foreach (var target in plan.Targets) operation.Touch(target);
                if (instance.VersionID != plan.Instance.VersionID || instance.FabricConfiguration != plan.Instance.FabricConfiguration
                    || instance.LoaderVersion != plan.Instance.LoaderVersion || instance.ModLoader != plan.ModLoader
                    || instance.FolderName != plan.Instance.FolderName)
                    throw ControllerException.With(ContentFailureCode.StaleContent);

                // Every file the plan acts on must still be the one that was checked.
                var actions = new List<(VersionChangeItem Planned, InstanceContentItem Current)>();
                foreach (var target in plan.Targets)
                {
                    ValidateTargetSnapshot(instance, root, target);
                    var current = await _content.ListUnderLeaseAsync(root, instance, target, true, token).ConfigureAwait(false);
                    foreach (var planned in plan.Items.Where(item => item.Target == target
                                 && item.Status is VersionChangeItemStatus.Update or VersionChangeItemStatus.Incompatible))
                    {
                        var match = current.FirstOrDefault(item => PathEquals(item.Path, planned.Item.Path));
                        if (match is null || match.ModifiedAt != planned.Item.ModifiedAt)
                            throw ControllerException.With(ContentFailureCode.StaleContent, ("filename", planned.Item.Name));
                        actions.Add((planned, match));
                    }
                }

                foreach (var (planned, current) in actions)
                {
                    token.ThrowIfCancellationRequested();
                    if (planned.Status == VersionChangeItemStatus.Update)
                    {
                        var replacement = plan.Replacements[planned.Item.Path];
                        ValidateStagedFile(plan.Staging, replacement.Path);
                        await _content.ReplaceUnderLeaseAsync(root, instance, current, planned.Target, replacement.Path,
                            replacement.Filename, replacement.CurrentSha512, replacement.Origin, token).ConfigureAwait(false);
                        updated++;
                    }
                    else
                    {
                        if (incompatibleAction == VersionChangeIncompatibleAction.Remove)
                        {
                            var status = await _content.TrashUnderLeaseAsync(root, instance, current, planned.Target, token)
                                .ConfigureAwait(false);
                            if (status == RecycleBinItemStatus.Cancelled) throw new OperationCanceledException(token);
                            if (status == RecycleBinItemStatus.Recycled) { removed++; continue; }
                            if (status != RecycleBinItemStatus.NotRecyclable)
                                return new ContentActionResult(false, Failure(ContentFailureCode.ContentOperationFailed));
                        }

                        // A volume without a Recycle Bin keeps the file, disabled, rather than deleting it permanently.
                        if (current.Enabled)
                        {
                            _content.SetEnabledUnderLease(root, instance, current, planned.Target, false);
                            disabled++;
                        }
                    }
                }

                // The build is queued before its old files go, so a failed cleanup still leaves it reinstalling the new version.
                var javaChanged = plan.Minecraft.Manifest.Java.MajorVersion != instance.JavaMajorVersion;
                _store.ChangeVersionUnderContentLease(instance.Id, plan.Minecraft, plan.FabricConfiguration,
                    plan.ModLoader.UsesLoaderProfile() ? plan.LoaderVersion : null);
                // Mojang ships each Java major as a separate runtime; installing over another one would mix their files.
                if (javaChanged) DeleteDirectoryIfExists(InstanceStorage.ContainedPath("java", root));
                var modpackPlan = InstanceStorage.ContainedPath(ModpackPlan.Filename, root);
                if (File.Exists(modpackPlan)) File.Delete(modpackPlan);
                return new ContentActionResult(true);
            }, cancellationToken).ConfigureAwait(false);
        return new VersionChangeResult(result.Succeeded, result.Failure, updated, removed, disabled);
    }

    /// <summary>Maps an exception from <see cref="PlanVersionChangeAsync"/> to a UI-neutral failure.</summary>
    public static ContentFailure FailureOf(Exception exception) => MapFailure(exception);

    private async Task<FabricConfiguration> PrepareFabricAsync(GameInstance instance, string minecraft, int java,
        string loaderVersion, CancellationToken cancellationToken)
    {
        // Builds from a modpack carry Fabric API as an ordinary mod file, so only the Loader is pinned for them.
        var ownApi = instance.FabricConfiguration?.Api is not null;
        IReadOnlyList<FabricLoaderVersion> loaders;
        FabricApiDescriptor? api = null;
        if (ownApi)
        {
            var preparation = await _fabric.PrepareAsync(minecraft, java, cancellationToken).ConfigureAwait(false);
            loaders = preparation.Loaders;
            api = preparation.Api;
        }
        else
        {
            loaders = await _fabric.GetLoaderVersionsAsync(minecraft, cancellationToken).ConfigureAwait(false);
        }

        if (!loaders.Any(loader => loader.Version == loaderVersion))
            throw ControllerException.With(ContentFailureCode.FabricLoaderUnavailable, ("loader", loaderVersion), ("version", minecraft));
        _ = await _fabric.GetProfileAsync(minecraft, loaderVersion, cancellationToken).ConfigureAwait(false);
        return new FabricConfiguration(loaderVersion, api);
    }

    private async Task<IReadOnlyList<VersionChangeItem>> PlanTargetAsync(InstanceContentTarget target, string? worldName,
        IReadOnlyList<InstanceContentItem> items, string minecraft, InstanceModLoader family, FabricConfiguration? fabric, int java, string staging,
        Dictionary<string, VersionChangeReplacement> replacements, CancellationToken cancellationToken)
    {
        var kind = target.Kind;
        var planned = new List<VersionChangeItem>();
        VersionChangeItem Planned(InstanceContentItem item, VersionChangeItemStatus status, string? version = null) =>
            new(target, worldName, item, status, version);

        var ordinary = new List<InstanceContentItem>();
        foreach (var item in items)
        {
            if (item.IsDirectory)
                planned.Add(Planned(item, VersionChangeItemStatus.Unknown));
            else if (item.Origin?.Api is { } currentApi && fabric?.Api is { } nextApi)
                planned.Add(await PlanApiAsync(item, currentApi, nextApi, staging, replacements, cancellationToken)
                    .ConfigureAwait(false) is { } version ? Planned(item, VersionChangeItemStatus.Update, version)
                    : Planned(item, VersionChangeItemStatus.Compatible));
            else
                ordinary.Add(item);
        }

        if (ordinary.Count == 0) return planned;
        var matches = await _modrinth.VersionsOfAsync(ordinary.Select(item => item.Path).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        var matched = ordinary.Where(item => matches.ContainsKey(item.Path)).ToArray();
        var versionsById = (await TryGetVersionsAsync(matched.Select(item => matches[item.Path].VersionId), cancellationToken)
            .ConfigureAwait(false)).ToDictionary(version => version.Id, StringComparer.Ordinal);
        var projectsById = (await TryGetProjectsAsync(matched.Select(item => matches[item.Path].ProjectId), cancellationToken)
            .ConfigureAwait(false)).ToDictionary(project => project.Id, StringComparer.Ordinal);

        // A resource pack attached to a datapack project is published under the datapack loader.
        string? FileType(InstanceContentItem item)
        {
            var match = matches[item.Path];
            return item.Origin?.FileType ?? versionsById.GetValueOrDefault(match.VersionId)?.Files
                .FirstOrDefault(file => file.Sha512.Equals(match.Sha512, StringComparison.OrdinalIgnoreCase))?.FileType;
        }
        ModrinthContentKind LookupKind(InstanceContentItem item) => kind == ModrinthContentKind.ResourcePack
            && FileType(item) is "required-resource-pack" or "optional-resource-pack" ? ModrinthContentKind.Datapack : kind;

        var pending = new List<InstanceContentItem>();
        var metadata = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ordinary)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kind == ModrinthContentKind.Mod && fabric is not null)
                metadata[item.Path] = await ModCompatibilityAsync(item.Path, minecraft, fabric.LoaderVersion, java, cancellationToken)
                    .ConfigureAwait(false);
            if (!matches.TryGetValue(item.Path, out var match))
            {
                planned.Add(Planned(item, metadata.GetValueOrDefault(item.Path) switch
                {
                    true => VersionChangeItemStatus.Compatible,
                    false => VersionChangeItemStatus.Incompatible,
                    null => VersionChangeItemStatus.Unknown
                }));
                continue;
            }

            var current = versionsById.GetValueOrDefault(match.VersionId);
            if (current is not null && current.GameVersions.Contains(minecraft, StringComparer.Ordinal)
                && current.Loaders.Contains(ModrinthClient.Loader(LookupKind(item), family), StringComparer.Ordinal)
                && metadata.GetValueOrDefault(item.Path) != false)
                planned.Add(Planned(item, VersionChangeItemStatus.Compatible));
            else
                pending.Add(item);
        }

        var latest = new Dictionary<string, ModrinthVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in pending.GroupBy(LookupKind))
        {
            var hashes = group.Select(item => matches[item.Path].Sha512).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var pair in await _modrinth.LatestVersionsAsync(hashes, group.Key, minecraft, cancellationToken, family).ConfigureAwait(false))
                latest[pair.Key] = pair.Value;
        }

        foreach (var item in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = matches[item.Path];
            var fileKind = LookupKind(item) == ModrinthContentKind.Datapack && kind == ModrinthContentKind.ResourcePack
                ? ModrinthContentKind.ResourcePack : kind;
            var next = latest.GetValueOrDefault(match.Sha512) is { } version && version.ProjectId == match.ProjectId ? version : null;
            var file = next?.UpdateFile(fileKind, FileType(item), item.LogicalName);
            if (next is not null && file is not null && !file.Sha512.Equals(match.Sha512, StringComparison.OrdinalIgnoreCase))
            {
                var path = Path.Combine(staging, Guid.NewGuid().ToString("N"), file.Filename);
                await _modrinth.DownloadFileAsync(file, path, cancellationToken).ConfigureAwait(false);
                if (DatapackValid(path, kind, cancellationToken) && (kind != ModrinthContentKind.Mod || fabric is null
                    || await ModCompatibilityAsync(path, minecraft, fabric.LoaderVersion, java, cancellationToken).ConfigureAwait(false) != false))
                {
                    var project = projectsById.GetValueOrDefault(match.ProjectId) ?? ProjectFallback(match.ProjectId, LookupKind(item));
                    replacements[item.Path] = new VersionChangeReplacement(path, file.Filename, match.Sha512, new ModOrigin
                    {
                        Source = ModSource.Modrinth,
                        ProjectID = match.ProjectId,
                        VersionID = next.Id,
                        PageURL = project.PageUrl,
                        Sha512 = file.Sha512,
                        VersionNumber = next.VersionNumber,
                        IconURL = project.IconUrl,
                        FileType = file.FileType,
                        ClientSide = project.ClientSide,
                        ServerSide = project.ServerSide
                    });
                    planned.Add(Planned(item, VersionChangeItemStatus.Update, next.VersionNumber));
                    continue;
                }
            }

            // Modrinth lists no version for the new game version; a mod's own broad requirement still counts.
            planned.Add(Planned(item, metadata.GetValueOrDefault(item.Path) == true
                ? VersionChangeItemStatus.Compatible : VersionChangeItemStatus.Incompatible));
        }

        return planned;
    }

    private async Task<string?> PlanApiAsync(InstanceContentItem item, FabricApiDescriptor current, FabricApiDescriptor next,
        string staging, Dictionary<string, VersionChangeReplacement> replacements, CancellationToken cancellationToken)
    {
        if (next.VersionID == current.VersionID || next.Sha512.Equals(current.Sha512, StringComparison.OrdinalIgnoreCase)) return null;
        var cached = await _fabric.DownloadApiAsync(next, cancellationToken).ConfigureAwait(false);
        var path = Path.Combine(staging, Guid.NewGuid().ToString("N"), next.Filename);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(cached, path);
        replacements[item.Path] = new VersionChangeReplacement(path, next.Filename, item.Origin!.Sha512, ModOrigin.FromApi(next));
        return next.Version;
    }

    /// <summary>
    /// Reads the mod's own <c>fabric.mod.json</c> requirements. Returns <see langword="null"/> when the file declares no
    /// Minecraft requirement or one of them can't be evaluated, for example for a snapshot version.
    /// </summary>
    /// <summary>A replacement datapack without a valid pack.mcmeta makes its file incompatible instead of failing the whole check.</summary>
    private static bool DatapackValid(string path, ModrinthContentKind kind, CancellationToken cancellationToken)
    {
        if (kind != ModrinthContentKind.Datapack) return true;
        try
        {
            InstanceContent.ValidateDatapackPackage(path, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is InstanceContent.InvalidDatapackPackageException or InvalidDataException)
        {
            return false;
        }
    }

    private static async Task<bool?> ModCompatibilityAsync(string path, string minecraft, string loader, int java,
        CancellationToken cancellationToken)
    {
        FabricModMetadata metadata;
        try { metadata = await FabricClient.ReadModMetadataAsync(path, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }

        var depends = metadata.Depends;
        bool? Check(string key, string value)
        {
            if (depends?.GetValueOrDefault(key) is not { } predicate) return null;
            try { return predicate.Matches(value); }
            catch (MojangException) { return null; }
        }

        if (Check("fabricloader", loader) == false || Check("java", java.ToString(System.Globalization.CultureInfo.InvariantCulture)) == false)
            return false;
        return Check("minecraft", minecraft);
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
