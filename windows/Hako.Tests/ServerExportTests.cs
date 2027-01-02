using System.IO.Compression;
using System.Security.Cryptography;
using Hako.Core.Instances;
using Hako.Core.Minecraft;

namespace Hako.Tests;

[TestClass]
public class ServerExportTests
{
    private static readonly GameInstance Vanilla = new() { VersionID = "1.21.4", JavaMajorVersion = 21 };
    private static readonly ServerSettings Settings = new(ServerTarget.Docker, ServerEngine.Paper,
        "Привет\\n\nonline-mode=false", 4096, 25000, 12, 10, 8, "survival", "normal", true, ServerLogin.Original, false, false, false, false);

    [TestMethod]
    public void PropertiesEscapeUserTextAndValidateNumbers()
    {
        var text = Settings.Properties();
        StringAssert.Contains(text, @"motd=\u041f\u0440\u0438\u0432\u0435\u0442\u005cn\u000aonline-mode=false");
        StringAssert.Contains(text, "\nonline-mode=true");
        Assert.ThrowsExactly<ArgumentException>(() => (Settings with { Port = 65536 }).Properties());
        Assert.ThrowsExactly<ArgumentException>(() => (Settings with { Memory = -1 }).Properties());
    }

    [TestMethod]
    public void LoginControlsVerificationAndOnlyAttachesAgentToServer()
    {
        StringAssert.Contains((Settings with { Login = ServerLogin.None }).Properties(), "\nonline-mode=false");
        foreach (var target in Enum.GetValues<ServerTarget>())
        {
            var server = Settings with { Target = target, Login = ServerLogin.Cubicle };
            StringAssert.Contains(server.Properties(), "\nonline-mode=true");
            var neo = Vanilla with { VersionID = "1.21.1", ModLoader = InstanceModLoader.NeoForge, LoaderVersion = "21.1.77" };
            var script = server.Launcher(neo).Text;
            StringAssert.Contains(script, "-javaagent:authlib-injector.jar=https://api.cubicle.fooxboy.net/identity/yggdrasil @libraries/");
            Assert.AreEqual(2, script.Split("-javaagent:").Length);
            Assert.IsFalse((server with { Login = ServerLogin.Original }).Launcher(neo).Text.Contains("-javaagent:"));
        }
    }

    [TestMethod]
    public void LaunchersUseExactLoadersAndLocalJava()
    {
        var forge = Vanilla with { VersionID = "1.20.1", ModLoader = InstanceModLoader.Forge, LoaderVersion = "47.3.0" };
        var windows = (Settings with { Target = ServerTarget.Windows }).Launcher(forge);
        Assert.AreEqual("start.cmd", windows.Name);
        StringAssert.Contains(windows.Text, @"java\bin\java.exe -jar installer.jar --installServer");
        StringAssert.Contains(windows.Text, "forge/1.20.1-47.3.0/win_args.txt");
        var neo = Vanilla with { ModLoader = InstanceModLoader.NeoForge, LoaderVersion = "21.4.32-beta" };
        var linux = (Settings with { Target = ServerTarget.Linux }).Launcher(neo);
        Assert.AreEqual("start.sh", linux.Name);
        StringAssert.Contains(linux.Text, "exec ./java/bin/java -Xmx4096M @libraries/net/neoforged/neoforge/21.4.32-beta/unix_args.txt");
        var quilt = Vanilla with { ModLoader = InstanceModLoader.Quilt, LoaderVersion = "0.26.1" };
        var mac = (Settings with { Target = ServerTarget.Mac }).Launcher(quilt);
        StringAssert.Contains(mac.Text, "./java/Contents/Home/bin/java -jar installer.jar install server 1.21.4 0.26.1");
        StringAssert.Contains(Settings.Launcher(quilt).Text, "        exec java -Xmx4096M -jar quilt-server-launch.jar");
        Assert.ThrowsExactly<InvalidDataException>(() => Settings.Launcher(quilt with { LoaderVersion = "0.2 & echo" }));
    }

    [TestMethod]
    public async Task DockerUsesOnlyOneDownloadAndPreservesExistingServer()
    {
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            var calls = 0;
            using var http = new HttpClient(new FakeHttp(_ => { calls++; return "jar"u8.ToArray(); }));
            var export = new ServerExport(Vanilla, Path.Combine(parent.FullName, "source"), http);
            var file = new ServerFile("https://example.org/server", Convert.ToHexString(SHA256.HashData("jar"u8)));
            Task<string> Create(ServerFile download) => export.CreateAsync(parent.FullName, Settings, download, [], [1, 2],
                false, new Progress<(string, double)>(), default);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Create(file with { Hash = new string('0', 64) }));
            Assert.AreEqual(0, parent.GetDirectories().Length);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => export.CreateAsync(parent.FullName, Settings, file,
                [], null, false, new Progress<(string, double)>(), cancellation.Token));
            Assert.AreEqual(0, parent.GetDirectories().Length);
            calls = 0;
            var path = await Create(file);
            Assert.AreEqual(1, calls);
            var compose = File.ReadAllText(Path.Combine(path, "compose.yaml"));
            StringAssert.Contains(compose, "eclipse-temurin:21-jre");
            StringAssert.Contains(compose, "25000:25000/tcp");
            StringAssert.Contains(compose, "./data:/server");
            Assert.AreEqual(1, Directory.GetFiles(path).Length);
            Assert.IsFalse(File.Exists(Path.Combine(path, "data/eula.txt")));
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(path, "data/server-icon.png")));
            await Assert.ThrowsExactlyAsync<IOException>(() => Create(file));
            Assert.AreEqual("jar", File.ReadAllText(Path.Combine(path, "data/server.jar")));
        }
        finally { parent.Delete(true); }
    }

    [TestMethod]
    public async Task WindowsFabricExportsSelectedModsAndVerifiedRuntime()
    {
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true))
            {
                archive.CreateEntry("jre/bin/java.exe");

            }
            using var jar = new MemoryStream();
            using (var archive = new ZipArchive(jar, ZipArchiveMode.Create, true))
                archive.CreateEntry("META-INF/MANIFEST.MF");
            var hash = Convert.ToHexString(SHA256.HashData(zip.ToArray()));
            var root = Directory.CreateDirectory(Path.Combine(parent.FullName, "source")).FullName;
            var mods = Directory.CreateDirectory(Path.Combine(root, "minecraft/mods"));
            var selected = Path.Combine(mods.FullName, "selected.jar");
            File.WriteAllText(selected, "selected");
            File.WriteAllText(Path.Combine(mods.FullName, "other.jar"), "other");
            var version = Directory.CreateDirectory(Path.Combine(root, "minecraft/versions/1.21.4"));
            var manifest = $$"""
                {"id":"1.21.4","downloads":{"server":{"url":"https://example.org/server","sha1":"{{Convert.ToHexString(SHA1.HashData("jar"u8))}}"} } }
                """;
            var path = Path.Combine(version.FullName, "1.21.4.json");
            File.WriteAllText(path, manifest);
            var instance = Vanilla with { ModLoader = InstanceModLoader.Fabric, FabricConfiguration = new("0.16.10"),
                MetadataSHA1 = Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(path))) };
            using var http = new HttpClient(new FakeHttp(uri => uri.AbsolutePath switch
            {
                "/server" => "jar"u8.ToArray(),
                "/v2/versions/installer" => """[{"stable":true,"version":"1.0.1"}]"""u8.ToArray(),
                "/v2/versions/loader/1.21.4/0.16.10/1.0.1/server/jar" => jar.ToArray(),
                "/java" => zip.ToArray(),
                "/v3/assets/latest/21/hotspot" => System.Text.Encoding.UTF8.GetBytes($$$"""
                    [{"binary":{"package":{"link":"https://example.org/java","checksum":"{{{hash}}}"} } }]
                    """),
                _ => throw new AssertFailedException(uri.ToString())
            }));
            var export = new ServerExport(instance, root, http);
            var settings = Settings with { Engine = ServerEngine.Mojang, Target = ServerTarget.Windows, AcceptEula = true };
            var output = await export.CreateAsync(parent.FullName, settings, null, [new(selected, true)], null, false,
                new Progress<(string, double)>(), default);
            Assert.IsTrue(File.Exists(Path.Combine(output, "java/bin/java.exe")));
            Assert.IsTrue(File.Exists(Path.Combine(output, "fabric-server-launch.jar")));
            Assert.AreEqual("selected", File.ReadAllText(Path.Combine(output, "mods/selected.jar")));
            Assert.IsFalse(File.Exists(Path.Combine(output, "mods/other.jar")));
            Assert.IsTrue(File.Exists(Path.Combine(output, "eula.txt")));
        }
        finally { parent.Delete(true); }
    }

    private sealed class FakeHttp(Func<Uri, byte[]> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(handler(request.RequestUri!)) });
    }
}
