using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Hako.Core.Instances;

namespace Hako.Core.Minecraft;

public static class LoaderCatalog
{
    private const string Forge = "https://maven.minecraftforge.net/net/minecraftforge/forge/";
    private const string NeoForge = "https://maven.neoforged.net/releases/net/neoforged/neoforge/";
    internal const string Quilt = "https://meta.quiltmc.org/v3/versions/loader/";
    private static readonly Regex VersionId = new(@"^\d+(?:\.\d+){1,3}(?:-[a-zA-Z0-9.]+)?(?:\+[a-zA-Z0-9.]+)?\z");
    private static readonly Regex GameId = new(@"^[a-zA-Z0-9][a-zA-Z0-9_.+-]{0,79}\z");

    internal static bool IsValid(InstanceModLoader family, string minecraft, string? version)
    {
        if (family is InstanceModLoader.Vanilla or InstanceModLoader.Fabric) return version is null;
        if (!GameId.IsMatch(minecraft) || version is not { Length: > 0 and <= 80 } || !VersionId.IsMatch(version)) return false;
        if (family == InstanceModLoader.Quilt) return true;
        if (version.Contains('+')) return false;
        if (!Version.TryParse(minecraft, out var game) || game.Revision >= 0) return false;
        if (family == InstanceModLoader.Forge)
            return game >= new Version(1, 20, 1) && !version.StartsWith(minecraft + "-", StringComparison.Ordinal);
        if (family != InstanceModLoader.NeoForge || game < new Version(1, 20, 2)) return false;
        var patch = Math.Max(0, game.Build);
        var prefix = game.Major == 1 ? $"{game.Minor}.{patch}." : $"{game.Major}.{game.Minor}.{patch}.";
        return version.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(version[prefix.Length..].Split('-', '+')[0], out _);
    }

    internal static void Validate(InstanceModLoader family, string minecraft, string? version)
    {
        if (!IsValid(family, minecraft, version))
            throw new MojangException(MojangError.Unsupported, "Invalid loader or Minecraft version.");
    }

    internal static string InstallerUrl(InstanceModLoader family, string game, string version) => family switch
    {
        InstanceModLoader.Forge => $"{Forge}{game}-{version}/forge-{game}-{version}-installer.jar",
        InstanceModLoader.NeoForge => $"{NeoForge}{version}/neoforge-{version}-installer.jar",
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    public static async Task<IReadOnlyList<FabricLoaderVersion>> VersionsAsync(MojangClient client,
        InstanceModLoader family, string minecraft, CancellationToken cancellationToken = default)
    {
        if (!family.UsesLoaderProfile() || !GameId.IsMatch(minecraft)) return [];
        IEnumerable<string> versions;
        if (family == InstanceModLoader.Quilt)
        {
            var data = await client.GetBytesAsync(Quilt + minecraft, cancellationToken).ConfigureAwait(false);
            var entries = JsonSerializer.Deserialize(data, HakoJsonContext.Default.FabricLoaderEntryArray) ?? [];
            versions = entries.Select(item => item.Loader.Version);
        }
        else
        {
            var url = (family == InstanceModLoader.Forge ? Forge : NeoForge) + "maven-metadata.xml";
            var data = await client.GetBytesAsync(url, cancellationToken).ConfigureAwait(false);
            using var stream = new MemoryStream(data);
            versions = XDocument.Load(stream).Descendants("version").Select(element => element.Value);
            if (family == InstanceModLoader.Forge)
                versions = versions.Where(value => value.StartsWith(minecraft + "-", StringComparison.Ordinal))
                    .Select(value => value[(minecraft.Length + 1)..]);
        }

        return versions.Where(value => IsValid(family, minecraft, value)).Distinct()
            .OrderByDescending(FabricSemanticVersion.Parse)
            .Select(value => new FabricLoaderVersion(value, !value.Contains('-'))).ToArray();
    }

    public static async Task RequireAsync(MojangClient client, InstanceModLoader family, string minecraft, string? version,
        CancellationToken cancellationToken)
    {
        Validate(family, minecraft, version);
        var versions = await VersionsAsync(client, family, minecraft, cancellationToken).ConfigureAwait(false);
        if (!versions.Any(item => item.Version == version))
            throw new MojangException(MojangError.LoaderUnavailable, "The requested loader is unavailable for this Minecraft version.");
    }
}
