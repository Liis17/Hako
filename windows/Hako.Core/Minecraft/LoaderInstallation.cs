using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hako.Core.Instances;

namespace Hako.Core.Minecraft;

public sealed partial class MinecraftInstaller
{
    private const string LoaderProfilePath = "minecraft/.hako-loader.json";

    public Task<InstallationResult> InstallLoaderAsync(PreparedInstallation prepared, string instanceRoot,
        InstanceModLoader family, string version, IProgress<InstallationProgress>? progress = null,
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        var game = prepared.Manifest.Id;
        await LoaderCatalog.RequireAsync(client, family, game, version, cancellationToken).ConfigureAwait(false);
        var root = Path.GetFullPath(instanceRoot);
        Directory.CreateDirectory(root);
        var stage = InstanceStorage.ContainedPath($".hako-loader-{Guid.NewGuid():N}", root);
        Directory.CreateDirectory(stage);
        try
        {
            byte[] data;
            ForgeProcessors? processors = null;
            IReadOnlyList<LibraryInstallation> downloads;
            FabricProfile profile;
            if (family == InstanceModLoader.Quilt)
            {
                data = await client.GetBytesAsync($"{LoaderCatalog.Quilt}{game}/{version}/profile/json", cancellationToken)
                    .ConfigureAwait(false);
                profile = ParseLoaderProfile(data, family, game, version);
                downloads = await _fabricClient.ResolveLibrariesAsync(profile, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var url = LoaderCatalog.InstallerUrl(family, game, version);
                var sha1 = Encoding.ASCII.GetString(await client.GetBytesAsync(url + ".sha1", cancellationToken)
                    .ConfigureAwait(false)).Trim().Split(' ')[0];
                var installer = new MojangDownload { Url = url, Sha1 = sha1 };
                MojangClient.ValidateDownload(installer);
                using var gate = new SemaphoreSlim(1);
                await DownloadAsync(new DownloadJob(installer, "installer.jar"), stage, gate,
                    new ProgressState(null, 0, 1), cancellationToken).ConfigureAwait(false);
                using var archive = ZipFile.OpenRead(Path.Combine(stage, "installer.jar"));
                data = await ReadEntryAsync(archive, "version.json", cancellationToken).ConfigureAwait(false);
                profile = ParseLoaderProfile(data, family, game, version);
                var spec = await ReadEntryAsync(archive, "install_profile.json", cancellationToken).ConfigureAwait(false);
                processors = await ForgeProcessors.CreateAsync(archive, stage, root, prepared, spec, cancellationToken)
                    .ConfigureAwait(false);
                downloads = processors.Libraries.Concat(profile.Libraries.Select(ForgeProcessors.Library))
                    .Where(item => item.Download.Url.Length != 0).ToArray();
            }

            var result = await InstallCoreAsync(prepared, root, downloads, null, progress, cancellationToken,
                reportComplete: false).ConfigureAwait(false);
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (processors is not null)
            {
                await processors.RunAsync(hashes, cancellationToken).ConfigureAwait(false);
                foreach (var library in processors.Libraries.Where(item => item.Path.EndsWith(".jar", StringComparison.Ordinal)))
                    hashes[library.Path] = library.Download.Sha1;
            }
            foreach (var library in profile.Libraries)
            {
                var path = LibraryPath(library.Name);
                var artifact = library.Downloads?.Artifact ?? downloads.First(item => item.Path == path).Download;
                if (artifact.Url.Length == 0 && !await IsValidFileAsync(
                    InstanceStorage.ContainedPath("minecraft/libraries/" + path, root), artifact, cancellationToken).ConfigureAwait(false))
                    throw new MojangException(MojangError.Integrity, "The generated loader library is invalid.");
                hashes[path] = artifact.Sha1;
            }

            await WriteAtomicallyAsync(LoaderProfilePath, data, root, cancellationToken).ConfigureAwait(false);
            progress?.Report(new InstallationProgress(InstallationProgressStage.Complete));
            return result with
            {
                LoaderProfileSHA1 = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant(),
                LoaderFileHashes = hashes
            };
        }
        finally
        {
            InstanceFileTree.DeleteOwnedDirectory(stage);
        }
    }, cancellationToken);

    private static async Task<byte[]> ReadEntryAsync(ZipArchive archive, string name, CancellationToken token)
    {
        if (archive.GetEntry(name) is not { Length: > 0 and <= 4194304 } entry)
            throw new MojangException(MojangError.Invalid, $"Invalid installer entry {name}.");
        await using var stream = entry.Open();
        var bytes = new byte[entry.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static string LibraryPath(string name)
    {
        var parts = name.Split('@', 2);
        var path = FabricMavenLibrary.Parse(parts[0]).Path;
        if (parts.Length == 2)
        {
            if (parts[1].Length == 0 || parts[1].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.'))
                throw new MojangException(MojangError.Invalid, "Invalid Maven extension.");
            path = path[..^3] + parts[1];
        }
        ValidateRelativeWindowsPath(path);
        return path;
    }

    internal static FabricProfile ParseLoaderProfile(byte[] data, InstanceModLoader family, string game, string version)
    {
        LoaderCatalog.Validate(family, game, version);
        var profile = JsonSerializer.Deserialize(data, HakoJsonContext.Default.FabricProfile);
        var id = family switch
        {
            InstanceModLoader.Forge => $"{game}-forge-{version}",
            InstanceModLoader.NeoForge => $"neoforge-{version}",
            InstanceModLoader.Quilt => $"quilt-loader-{version}-{game}",
            _ => throw new MojangException(MojangError.Invalid, "Invalid profile family.")
        };
        if (profile is null || profile.Id != id || profile.InheritsFrom != game || string.IsNullOrWhiteSpace(profile.MainClass)
            || profile.Libraries is not { Count: > 0 })
            throw new MojangException(MojangError.Invalid, "The loader profile does not match this build.");
        return profile;
    }

    public static async Task<MinecraftLaunchProfile> LoadLoaderProfileAsync(string root, GameInstance instance,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var path = InstanceStorage.ContainedPath(LoaderProfilePath, root, allowBaseReparsePoint: true);
            if (instance.LoaderFileHashes is not { Count: > 0 } hashes || new FileInfo(path).Length > 4194304)
                throw new InvalidDataException();
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (!Convert.ToHexString(SHA1.HashData(bytes)).Equals(instance.LoaderProfileSHA1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var profile = ParseLoaderProfile(bytes, instance.ModLoader, instance.VersionID, instance.LoaderVersion!);
            foreach (var (relative, hash) in hashes)
            {
                var file = InstanceStorage.ContainedPath("minecraft/libraries/" + relative, root, allowBaseReparsePoint: true);
                if (!await IsValidFileAsync(file, new MojangDownload { Sha1 = hash }, cancellationToken).ConfigureAwait(false))
                    throw new InvalidDataException();
            }
            var libraries = profile.Libraries.Select(item =>
            {
                var relative = LibraryPath(item.Name);
                if (!hashes.ContainsKey(relative)) throw new InvalidDataException();
                return new LibraryInstallation(new MojangDownload { Sha1 = hashes[relative] }, relative);
            }).ToArray();
            return new MinecraftLaunchProfile(profile.MainClass, profile.InheritsFrom, profile.Id, libraries,
                profile.Arguments?.GetValueOrDefault("jvm"), profile.Arguments?.GetValueOrDefault("game"),
                UsesPatchedClient: instance.ModLoader is InstanceModLoader.Forge or InstanceModLoader.NeoForge);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or MojangException or JsonException)
        {
            throw new MinecraftLaunchException(MinecraftLaunchError.MetadataInvalid, innerException: ex);
        }
    }
}
