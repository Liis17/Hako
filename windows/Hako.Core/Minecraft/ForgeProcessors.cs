using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Hako.Core.Instances;

namespace Hako.Core.Minecraft;

/// <summary>Only constructed from the checksum-verified official installer, never from an imported profile.</summary>
internal sealed class ForgeProcessors(string root, string stage, JsonElement spec)
{
    private bool _hasMappings;
    private readonly List<LibraryInstallation> _runtimeLibraries = [];
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _verifiedClasspath = new(StringComparer.OrdinalIgnoreCase);
    internal List<LibraryInstallation> Libraries { get; } = [];

    internal static LibraryInstallation Library(FabricProfileLibrary item)
    {
        var path = MinecraftInstaller.LibraryPath(item.Name);
        if (item.Downloads?.Artifact is not { } artifact || artifact.Path != path)
            throw new MojangException(MojangError.Invalid, "Invalid installer library.");
        return new LibraryInstallation(artifact, path);
    }

    private string Resolve(string value)
    {
        if (value.StartsWith('[') && value.EndsWith(']'))
            return InstanceStorage.ContainedPath("minecraft/libraries/" + MinecraftInstaller.LibraryPath(value[1..^1]), root);
        if (value.StartsWith('\'') && value.EndsWith('\'')) return value[1..^1];
        foreach (var (key, replacement) in _values)
            value = value.Replace("{" + key + "}", replacement, StringComparison.Ordinal);
        return value;
    }

    internal static async Task<ForgeProcessors> CreateAsync(ZipArchive archive, string stage, string root,
        PreparedInstallation prepared, byte[] data, CancellationToken token)
    {
        using var document = JsonDocument.Parse(data);
        var spec = document.RootElement.Clone();
        var game = prepared.Manifest.Id;
        if (spec.GetProperty("spec").GetInt32() != 1 || spec.GetProperty("minecraft").GetString() != game
            || spec.GetProperty("json").GetString()?.TrimStart('/') != "version.json")
            throw new MojangException(MojangError.Invalid, "Unexpected installer profile.");

        var plan = new ForgeProcessors(root, stage, spec);
        var values = plan._values;
        values["SIDE"] = "client";
        values["ROOT"] = InstanceStorage.ContainedPath("minecraft", root);
        values["MINECRAFT_JAR"] = InstanceStorage.ContainedPath($"minecraft/versions/{game}/{game}.jar", root);
        values["INSTALLER"] = Path.Combine(stage, "installer.jar");
        values["LIBRARY_DIR"] = InstanceStorage.ContainedPath("minecraft/libraries", root);
        foreach (var entry in spec.GetProperty("data").EnumerateObject())
        {
            if (!entry.Value.TryGetProperty("client", out var client) || client.GetString() is not { } value) continue;
            if (value.StartsWith('/'))
            {
                var input = archive.GetEntry(value[1..]) ?? throw new InvalidDataException();
                var file = Path.Combine(stage, Guid.NewGuid().ToString("N"));
                await using var stream = input.Open();
                await using var output = File.Create(file);
                await stream.CopyToAsync(output, token).ConfigureAwait(false);
                values[entry.Name] = file;
            }
            else values[entry.Name] = plan.Resolve(value);
        }

        foreach (var element in spec.GetProperty("libraries").EnumerateArray())
        {
            var library = Library(element.Deserialize(HakoJsonContext.Default.FabricProfileLibrary)!);
            var path = InstanceStorage.ContainedPath("minecraft/libraries/" + library.Path, root);
            if (archive.GetEntry("maven/" + library.Path) is { } embedded)
            {
                var temp = Path.Combine(stage, Guid.NewGuid().ToString("N"));
                await using (var source = embedded.Open())
                await using (var output = File.Create(temp))
                    await source.CopyToAsync(output, token).ConfigureAwait(false);
                if (!await MinecraftInstaller.IsValidFileAsync(temp, library.Download, token).ConfigureAwait(false))
                    throw new MojangException(MojangError.Integrity, "Invalid embedded library.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Move(temp, path, overwrite: true);
            }
            else
            {
                MojangClient.ValidateDownload(library.Download);
                plan.Libraries.Add(library);
            }
            if (library.Path.EndsWith("-universal.jar", StringComparison.Ordinal))
                plan._runtimeLibraries.Add(library);
            plan._verifiedClasspath.Add(path);
        }

        // Use Mojang's pinned mappings when the processor requires an unmodified download.
        if (plan.ClientSteps().Any(step => Args(step).Contains("DOWNLOAD_MOJMAPS") && !Args(step).Contains("--sanitize"))
            && prepared.Manifest.Downloads.TryGetValue("client_mappings", out var mappings))
        {
            var relative = Path.GetRelativePath(values["LIBRARY_DIR"], values["MOJMAPS"]);
            plan.Libraries.Add(new LibraryInstallation(mappings, relative));
            plan._hasMappings = true;
        }
        return plan;
    }

    private IEnumerable<JsonElement> ClientSteps() => spec.GetProperty("processors").EnumerateArray()
        .Where(step => !step.TryGetProperty("sides", out var sides)
            || sides.EnumerateArray().Any(side => side.GetString() == "client"));

    private static IEnumerable<string> Args(JsonElement step) =>
        step.GetProperty("args").EnumerateArray().Select(value => value.GetString()!);

    internal async Task RunAsync(Dictionary<string, string> hashes, CancellationToken token)
    {
        foreach (var step in ClientSteps())
        {
            token.ThrowIfCancellationRequested();
            var args = Args(step).ToArray();
            if (args.Contains("DOWNLOAD_MOJMAPS") && _hasMappings) continue;
            var paths = step.GetProperty("classpath").EnumerateArray().Select(item => item.GetString()!)
                .Prepend(step.GetProperty("jar").GetString()!).Select(name => Resolve("[" + name + "]")).ToArray();
            if (paths.Any(path => !_verifiedClasspath.Contains(path)))
                throw new MojangException(MojangError.Invalid, "Unverified processor classpath.");
            var outputs = new List<string>();
            for (var i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] is not ("--output" or "--slim" or "--extra")) continue;
                var file = Resolve(args[i + 1]);
                var relative = Path.GetRelativePath(_values["LIBRARY_DIR"], file);
                _ = InstanceStorage.ContainedPath(relative, _values["LIBRARY_DIR"]);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.Delete(file);
                outputs.Add(file);
            }
            await RunJavaAsync(paths, args.Select(Resolve), token).ConfigureAwait(false);
            if (outputs.Any(file => !File.Exists(file) || new FileInfo(file).Length == 0))
                throw new MojangException(MojangError.Integrity, "Missing processor output.");
            if (step.TryGetProperty("outputs", out var checks))
            {
                foreach (var check in checks.EnumerateObject())
                {
                    var expected = new MojangDownload { Sha1 = Resolve(check.Value.GetString()!) };
                    if (!await MinecraftInstaller.IsValidFileAsync(Resolve(check.Name), expected, token).ConfigureAwait(false))
                        throw new MojangException(MojangError.Integrity, "Incorrect processor output checksum.");
                }
            }
        }

        foreach (var runtime in _runtimeLibraries) hashes[runtime.Path] = runtime.Download.Sha1;
        foreach (var key in new[] { "PATCHED", "MC_EXTRA", "MC_SRG" })
        {
            if (key != "PATCHED" && !_values.ContainsKey(key)) continue;
            var path = _values[key];
            using var jar = ZipFile.OpenRead(path);
            if (jar.Entries.Count == 0) throw new InvalidDataException();
            await using var stream = File.OpenRead(path);
            var hash = await SHA1.HashDataAsync(stream, token).ConfigureAwait(false);
            hashes[Path.GetRelativePath(_values["LIBRARY_DIR"], path).Replace('\\', '/')] = Convert.ToHexString(hash);
        }
    }

    private async Task RunJavaAsync(string[] classpath, IEnumerable<string> args, CancellationToken token)
    {
        using var jar = ZipFile.OpenRead(classpath[0]);
        using var manifest = new StreamReader(jar.GetEntry("META-INF/MANIFEST.MF")!.Open());
        var text = (await manifest.ReadToEndAsync(token).ConfigureAwait(false)).Replace("\r\n ", "");
        var main = text.Split('\n').First(line => line.StartsWith("Main-Class: ", StringComparison.OrdinalIgnoreCase))[12..].Trim();
        var start = new ProcessStartInfo(InstanceStorage.ContainedPath("java/bin/java.exe", root))
        {
            WorkingDirectory = stage,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-cp", string.Join(';', classpath), main }
        };
        start.Environment.Clear();
        foreach (var (name, value) in JavaLaunchValidation.EnvironmentForValidation())
            start.Environment[name] = value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start Java.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new MojangException(MojangError.Invalid, $"Processor timed out: {main}.");
        }
        if (process.ExitCode != 0)
            throw new MojangException(MojangError.Invalid, $"Processor failed: {main} ({process.ExitCode}).");
    }
}
