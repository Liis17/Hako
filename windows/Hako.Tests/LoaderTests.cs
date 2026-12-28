using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Hako.Core;
using Hako.Core.Instances;
using Hako.Core.Minecraft;

namespace Hako.Tests;

[TestClass]
public sealed class LoaderTests
{
    [TestMethod]
    public async Task CatalogUsesExactGameAndNumericOrdering()
    {
        using var http = new HttpClient(new CallbackHttpHandler((request, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent(request.RequestUri!.Host switch
            {
                "maven.minecraftforge.net" => "<versions><version>1.20.1-47.2.0</version><version>1.20.1-47.10.0</version><version>1.20.2-48.0.1</version></versions>",
                "maven.neoforged.net" => "<versions><version>20.2.93</version><version>20.20.9</version><version>26.1.2.10-beta</version></versions>",
                "meta.quiltmc.org" => """[{"loader":{"version":"0.27.1"}},{"loader":{"version":"0.27.2-beta.1"}}]""",
                _ => throw new AssertFailedException()
            })
        })));
        using var client = new MojangClient(http);
        var forge = await LoaderCatalog.VersionsAsync(client, InstanceModLoader.Forge, "1.20.1");
        CollectionAssert.AreEqual(new[] { "47.10.0", "47.2.0" }, forge.Select(item => item.Version).ToArray());
        Assert.AreEqual("20.2.93", (await LoaderCatalog.VersionsAsync(client, InstanceModLoader.NeoForge, "1.20.2")).Single().Version);
        Assert.IsFalse((await LoaderCatalog.VersionsAsync(client, InstanceModLoader.NeoForge, "26.1.2")).Single().Stable);
        Assert.AreEqual("0.27.1", (await LoaderCatalog.VersionsAsync(client, InstanceModLoader.Quilt, "1.20.1")).Single(item => item.Stable).Version);
        Assert.IsFalse(LoaderCatalog.IsValid(InstanceModLoader.Forge, "1.20", "46.1.0"));
        Assert.IsFalse(LoaderCatalog.IsValid(InstanceModLoader.NeoForge, "1.20.1", "20.1.1"));
        Assert.IsFalse(LoaderCatalog.IsValid(InstanceModLoader.Quilt, "../game", "0.27.1"));
        Assert.IsFalse(LoaderCatalog.IsValid(InstanceModLoader.Forge, "1.20.1", "1.20.1-47.2.0"));
    }

    [TestMethod]
    public async Task ClientProcessorsSkipServerStepsAndRejectUnverifiedCodeBeforeStartingJava()
    {
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Root);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntry("maven/test/tool/1/tool-1.jar").Open().Dispose();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var prepared = new PreparedInstallation(new MojangVersionEntry { Id = "1.20.1" }, GameArchitecture.X64,
            new MojangVersionMetadata { Id = "1.20.1" }, [], new(), new(), [], []);
        Task<ForgeProcessors> Plan(string libraries) => ForgeProcessors.CreateAsync(archive, temporary.Root,
            temporary.Root, prepared, System.Text.Encoding.UTF8.GetBytes($$"""
                {"spec":1,"minecraft":"1.20.1","json":"/version.json","data":{},"libraries":{{libraries}},
                 "processors":[{"sides":["server"]},{"sides":["client"],"args":[],"classpath":[],"jar":"test:tool:1"}]}
                """), CancellationToken.None);
        var plan = await Plan("[]");
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => plan.RunAsync(new(), new CancellationToken(true)));
        var error = await Assert.ThrowsExactlyAsync<MojangException>(() => plan.RunAsync(new(), CancellationToken.None));
        Assert.AreEqual(MojangError.Invalid, error.Error);
        var tampered = await Assert.ThrowsExactlyAsync<MojangException>(() => Plan("""
            [{"name":"test:tool:1","downloads":{"artifact":{"path":"test/tool/1/tool-1.jar",
              "sha1":"0000000000000000000000000000000000000000","size":1,"url":""}}}]
            """));
        Assert.AreEqual(MojangError.Integrity, tampered.Error);
    }

    [TestMethod]
    public async Task InstalledProfileRequiresMatchingRegistryGameAndFiles()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var instance = new GameInstance
            {
                ModLoader = InstanceModLoader.NeoForge,
                LoaderVersion = "20.2.93",
                VersionID = "1.20.2"
            };
            var json = JsonSerializer.Serialize(instance, HakoJsonContext.Default.GameInstance);
            StringAssert.Contains(json, "\"modLoader\": \"neoforge\"");
            Assert.IsFalse(json.Contains("fabricConfiguration"));
            var bytes = """
                {"id":"neoforge-20.2.93","mainClass":"Main","inheritsFrom":"1.20.2",
                 "arguments":{"game":["--launchTarget","forgeclient"]},"libraries":[{"name":"net.test:loader:1@jar"}]}
                """u8.ToArray();
            var relative = "net/test/loader/1/loader-1.jar";
            var jar = Path.Combine(root, "minecraft/libraries", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(jar)!);
            await File.WriteAllBytesAsync(jar, [1]);
            await File.WriteAllBytesAsync(Path.Combine(root, "minecraft/.hako-loader.json"), bytes);
            instance = instance with
            {
                LoaderProfileSHA1 = Convert.ToHexString(SHA1.HashData(bytes)),
                LoaderFileHashes = new() { [relative] = Convert.ToHexString(SHA1.HashData(new byte[] { 1 })) }
            };
            var profile = await MinecraftInstaller.LoadLoaderProfileAsync(root, instance);
            Assert.AreEqual("forgeclient", profile.GameArguments!.Last().Values.Single());
            var launch = MinecraftLaunchPlan.Build(new MojangVersionMetadata { Id = instance.VersionID }, root, "java",
                MinecraftLaunchIdentity.Offline("Player"), LaunchArgumentSource.Mojang, new InstanceParameters(),
                GameArchitecture.X64, libraries: [], profile: profile);
            Assert.IsTrue(launch.Arguments.Contains(Path.GetFullPath(jar)));
            Assert.IsFalse(launch.Arguments.Any(arg => arg.Contains("1.20.2.jar")));
            await Assert.ThrowsExactlyAsync<MinecraftLaunchException>(() =>
                MinecraftInstaller.LoadLoaderProfileAsync(root, instance with { LoaderVersion = "20.2.92" }));
            await Assert.ThrowsExactlyAsync<MinecraftLaunchException>(() =>
                MinecraftInstaller.LoadLoaderProfileAsync(root, instance with { LoaderProfileSHA1 = null }));
            await File.WriteAllBytesAsync(jar, [2]);
            await Assert.ThrowsExactlyAsync<MinecraftLaunchException>(() => MinecraftInstaller.LoadLoaderProfileAsync(root, instance));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
