using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Hako.Core.Instances;

namespace Hako.Core.Minecraft;

internal sealed record ServerFile(string Url, string? Hash);
internal sealed record ServerMod(string Path, bool Confirmed);

internal sealed class ServerExport(GameInstance instance, string root, HttpClient http)
{
    internal async Task<IReadOnlyList<ServerMod>> ModsAsync(InstanceContent content, ModrinthClient modrinth, CancellationToken token)
    {
        if (instance.ModLoader == InstanceModLoader.Vanilla) return [];
        var items = await content.ListAsync(instance.Id, InstanceContentTarget.Mods, false, token);
        var sides = items.ToDictionary(i => i.Path, i => i.Sides.Server ? "required" : i.Origin?.ServerSide);
        var unknown = sides.Where(p => p.Value is not ("required" or "optional" or "unsupported")).Select(p => p.Key).ToArray();
        if (unknown.Length > 0)
        {
            try
            {
                var matches = await modrinth.VersionsOfAsync(unknown, token);
                foreach (var ids in matches.Values.Select(m => m.ProjectId).Distinct().Chunk(100))
                {
                    var projects = await modrinth.GetProjectsAsync(ids, token);
                    var byId = projects.ToDictionary(p => p.Id);
                    foreach (var (path, match) in matches)
                        if (byId.TryGetValue(match.ProjectId, out var project)) sides[path] = project.ServerSide;
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is MojangException or HttpRequestException or IOException or TaskCanceledException)
            {
                // Unresolved local files are opt-in, including when Modrinth is unavailable.
            }
        }
        return sides.Where(p => p.Value != "unsupported")
            .Select(p => new ServerMod(p.Key, p.Value is "required" or "optional"))
            .OrderByDescending(m => m.Confirmed).ThenBy(m => m.Path).ToArray();
    }

    internal async Task<ServerFile?> AlternativeAsync(ServerEngine engine, CancellationToken token)
    {
        ServerSettings.ValidateVersion(instance);
        var game = instance.VersionID;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            if (engine == ServerEngine.Paper)
            {
                using var builds = await Metadata($"https://fill.papermc.io/v3/projects/paper/versions/{game}/builds", timeout.Token);
                foreach (var build in builds.RootElement.EnumerateArray())
                    if (build.GetProperty("channel").GetString() == "STABLE"
                        && build.GetProperty("downloads").TryGetProperty("server:default", out var file))
                        return new(Text(file, "url"), Text(file.GetProperty("checksums"), "sha256"));
                return null;
            }
            var url = $"https://api.purpurmc.org/v2/purpur/{game}/";
            using var latest = await Metadata(url + "latest", timeout.Token);
            var data = latest.RootElement;
            return Text(data, "result") == "SUCCESS" && int.TryParse(Text(data, "build"), out var number)
                ? new($"{url}{number}/download", Text(data, "md5")) : null;
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or OperationCanceledException
            or JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    internal async Task<string> CreateAsync(string parent, ServerSettings settings, ServerFile? alternative,
        IReadOnlyList<ServerMod> mods, byte[]? icon, bool copyConfig, IProgress<(string Step, double Value)> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var properties = settings.Properties();
        var launcher = settings.Launcher(instance);
        if ((settings.Engine == ServerEngine.Mojang) != (alternative == null)
            || alternative != null && instance.ModLoader != InstanceModLoader.Vanilla) throw new ArgumentException();
        var name = "Server-" + instance.VersionID;
        var destination = Path.Combine(parent, name);
        var temp = ".hako-" + Guid.NewGuid().ToString("N");
        var stage = Path.Combine(parent, temp);
        var relative = Path.GetRelativePath(root, parent);
        if (!Path.IsPathRooted(relative)
            && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal)) throw new InvalidDataException();
        if (Directory.Exists(destination)) throw new IOException(destination);
        InstanceStorage.CreateDirectoryExclusiveAt(parent, temp);
        try
        {
            var data = settings.Target == ServerTarget.Docker ? Directory.CreateDirectory(Path.Combine(stage, "data")).FullName : stage;
            progress.Report(("ServerCore", 0));
            await CoreAsync(data, alternative, progress, token);
            if (settings.Login == ServerLogin.Cubicle)
                await Download(new("https://authlib-injector.yushi.moe/artifact/56/authlib-injector-1.2.8.jar",
                    "9c7f4343e6c82034958ffb48c14a2cb0c85928be7283103ce17da00c6d5a7b10"),
                    Path.Combine(data, "authlib-injector.jar"), token);
            if (settings.Target != ServerTarget.Docker)
            {
                progress.Report(("ServerJava", 30));
                await RuntimeAsync(stage, settings, progress, token);
            }
            progress.Report(("ServerMods", 70));
            if (instance.ModLoader != InstanceModLoader.Vanilla)
            {
                var directory = Directory.CreateDirectory(Path.Combine(data, "mods"));
                var count = 0;
                foreach (var mod in mods)
                {
                    var source = InstanceStorage.ContainedPath("minecraft/mods/" + Path.GetFileName(mod.Path), root);
                    await using var input = File.OpenRead(source);
                    await using var output = File.Open(Path.Combine(directory.FullName, Path.GetFileName(source)), FileMode.CreateNew);
                    await input.CopyToAsync(output, token);
                    progress.Report(("ServerMods", 70 + 20.0 * ++count / mods.Count));
                }
                if (copyConfig)
                    foreach (var folder in new[] { "config", "defaultconfigs" })
                    {
                        var from = InstanceStorage.ContainedPath("minecraft/" + folder, root);
                        if (Directory.Exists(from))
                            await InstanceFileTree.CopyAsync(from, Directory.CreateDirectory(Path.Combine(data, folder)).FullName, null, token);
                    }
            }
            progress.Report(("ServerFiles", 95));
            await File.WriteAllTextAsync(Path.Combine(data, "server.properties"), properties, token);
            if (settings.AcceptEula) await File.WriteAllTextAsync(Path.Combine(data, "eula.txt"), "eula=true\n", token);
            if (icon != null) await File.WriteAllBytesAsync(Path.Combine(data, "server-icon.png"), icon, token);
            await File.WriteAllTextAsync(Path.Combine(stage, launcher.Name), launcher.Text, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, destination);
            return destination;
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            InstanceFileTree.DeleteOwnedDirectory(stage);
            throw new TimeoutException("Server download timed out.", exception);
        }
        catch
        {
            InstanceFileTree.DeleteOwnedDirectory(stage);
            throw;
        }
    }

    private async Task CoreAsync(string data, ServerFile? alternative, IProgress<(string, double)> progress, CancellationToken token)
    {
        var game = instance.VersionID;
        var loader = instance.EffectiveLoaderVersion;
        if (instance.ModLoader is InstanceModLoader.Forge or InstanceModLoader.NeoForge)
        {
            var url = LoaderCatalog.InstallerUrl(instance.ModLoader, game, loader!);
            var hash = (await http.GetStringAsync(url + ".sha1", token)).Trim().Split(' ')[0];
            await Download(new(url, hash), Path.Combine(data, "installer.jar"), token, value => progress.Report(("ServerCore", 29 * value)));
            return;
        }
        if (alternative == null)
        {
            var manifest = MojangClient.ReadInstalledManifest(root, instance);
            if (manifest?.Downloads.GetValueOrDefault("server") is not { } server)
                throw new MojangException(MojangError.Unsupported, "Server unavailable");
            MojangClient.ValidateDownload(server);
            alternative = new(server.Url, server.Sha1);
        }
        await Download(alternative, Path.Combine(data, "server.jar"), token, value => progress.Report(("ServerCore", 29 * value)));
        if (instance.ModLoader == InstanceModLoader.Fabric)
        {
            using var versions = await Metadata("https://meta.fabricmc.net/v2/versions/installer", token);
            var installer = versions.RootElement.EnumerateArray().First(v => v.GetProperty("stable").GetBoolean());
            var url = $"https://meta.fabricmc.net/v2/versions/loader/{game}/{loader}/{Text(installer, "version")}/server/jar";
            var path = Path.Combine(data, "fabric-server-launch.jar");
            await Download(new(url, null), path, token);
            using var jar = ZipFile.OpenRead(path);
            if (jar.GetEntry("META-INF/MANIFEST.MF") == null) throw new InvalidDataException();
        }
        if (instance.ModLoader == InstanceModLoader.Quilt)
        {
            using var versions = await Metadata("https://meta.quiltmc.org/v3/versions/installer", token);
            var installer = versions.RootElement[0];
            await Download(new(Text(installer, "url"), Text(installer.GetProperty("hashes"), "sha256")),
                Path.Combine(data, "installer.jar"), token);
        }
    }

    private async Task RuntimeAsync(string stage, ServerSettings settings, IProgress<(string, double)> progress, CancellationToken token)
    {
        var (os, arch) = settings.Target switch
        {
            ServerTarget.Mac => ("mac", "aarch64"),
            ServerTarget.MacIntel => ("mac", "x64"),
            ServerTarget.LinuxArm => ("linux", "aarch64"),
            ServerTarget.Linux => ("linux", "x64"),
            _ => ("windows", "x64")
        };
        var url = $"https://api.adoptium.net/v3/assets/latest/{settings.Java(instance)}/hotspot?os={os}&architecture={arch}&image_type=jre";
        using var metadata = await Metadata(url, token);
        var package = metadata.RootElement[0].GetProperty("binary").GetProperty("package");
        var windows = settings.Target == ServerTarget.Windows;
        var archive = Path.Combine(stage, windows ? "java.zip" : "java.tar.gz");
        await Download(new(Text(package, "link"), Text(package, "checksum")), archive, token,
            value => progress.Report(("ServerJava", 30 + 35 * value)));
        if (!windows) return;
        var runtime = Directory.CreateDirectory(Path.Combine(stage, "runtime"));
        using (var zip = ZipFile.OpenRead(archive))
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name.Length == 0) continue;
                var path = InstanceStorage.ContainedPath(entry.FullName, runtime.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path);
            }
        var home = runtime.GetDirectories().Single();
        if (!File.Exists(Path.Combine(home.FullName, "bin", "java.exe"))) throw new InvalidDataException();
        home.MoveTo(Path.Combine(stage, "java"));
        runtime.Delete();
        File.Delete(archive);
    }

    private static string Text(JsonElement obj, string key) => obj.GetProperty(key).GetString() ?? throw new InvalidDataException();

    private async Task<JsonDocument> Metadata(string url, CancellationToken token) =>
        JsonDocument.Parse(await http.GetByteArrayAsync(url, token));

    private async Task Download(ServerFile file, string path, CancellationToken token, Action<double>? report = null)
    {
        if (new Uri(file.Url).Scheme != Uri.UriSchemeHttps) throw new InvalidDataException();
        using var response = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[81920];
        var lastPercent = 0;
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var count = await input.ReadAsync(buffer, timeout.Token);
            if (count == 0) break;
            await stream.WriteAsync(buffer.AsMemory(0, count), token);
            if (report == null || response.Content.Headers.ContentLength is not > 0) continue;
            var percent = (int)(100 * stream.Position / response.Content.Headers.ContentLength.Value);
            if (percent <= lastPercent) continue;
            report(percent / 100d);
            lastPercent = percent;
        }
        if (file.Hash == null) return;
        stream.Position = 0;
        var hash = file.Hash.Length switch
        {
            32 => await MD5.HashDataAsync(stream, token),
            40 => await SHA1.HashDataAsync(stream, token),
            64 => await SHA256.HashDataAsync(stream, token),
            _ => throw new InvalidDataException()
        };
        if (!Convert.ToHexString(hash).Equals(file.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
    }
}
