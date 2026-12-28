using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hako.Core;
using Hako.Core.Instances;
using Hako.Core.Mcp;
using Hako.Core.Minecraft;

namespace Hako.Tests;

/// <summary>A running MCP server over temporary builds; Mojang, Fabric and Modrinth are answered locally.</summary>
internal sealed class McpTestContext : IAsyncDisposable
{
    internal const string AccessToken = "opaque-minecraft-token-value";
    private readonly TemporaryDirectory _temporary = new();
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false });
    private readonly HttpClient _catalog = new(new CallbackHttpHandler((request, _) => Task.FromResult(McpTestCatalog.Respond(request.RequestUri!))));
    private InstallationCoordinator _installations = null!;
    private int _startCount;

    public string Root => _temporary.Root;
    public string TokenPath => Path.Combine(_temporary.Paths.DataRoot, "mcp-token.dat");
    public int Port { get; private init; }
    public InstanceStore Store { get; private set; } = null!;
    public GameLaunchCoordinator Games { get; private set; } = null!;
    public McpService Service { get; private set; } = null!;
    public MemorySettingsStore Settings { get; private init; } = null!;
    public TaskCompletionSource<int?> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<Task>? BeforeStart { get; set; }
    public int StartCount => Volatile.Read(ref _startCount);

    public string Token
    {
        get
        {
            using var document = JsonDocument.Parse(Service.CreateClientConfiguration()!);
            return document.RootElement.GetProperty("mcpServers").GetProperty("hako").GetProperty("headers")
                .GetProperty("Authorization").GetString()!["Bearer ".Length..];
        }
    }

    public static async Task<McpTestContext> StartAsync(UserSettings? settings = null, bool enable = true, int? port = null)
    {
        var context = new McpTestContext
        {
            Port = port ?? FreePort(),
            Settings = new MemorySettingsStore(settings ?? new UserSettings("en"))
        };
        Directory.CreateDirectory(context.Root);
        var paths = context._temporary.Paths;
        var settingsService = new UserSettingsService(context.Settings);
        var app = new AppCoordinator(settingsService, new MemoryAccountStore(), new RefreshAuthService());
        await app.InitializeAsync();
        var store = context.Store = new InstanceStore(paths);
        await store.LoadAsync();
        var mojang = new MojangClient(context._catalog);
        var fabric = new FabricClient(context._catalog, paths, metaBase: new Uri("https://meta.test/v2/"),
            modrinthBase: new Uri("https://api.test/v2/"));
        // Installations wait until the end of the test, so a created build stays queued or installing.
        context._installations = new InstallationCoordinator(store, (_, _, _) => throw new InvalidOperationException(),
            async (_, _, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException();
            });
        await context._installations.StartAsync();
        context.Games = new GameLaunchCoordinator(store, settingsService, app.MinecraftSessions, new GameProcessRunner(),
            javaValidation: null,
            prepare: (request, _) => Task.FromResult(new MinecraftLaunchPlan(request.Executable, [], request.InstanceRoot, 21)),
            start: context.StartGameAsync,
            timeProvider: null);
        var content = new InstanceContent(store);
        var worlds = new InstanceWorlds(store);
        var now = DateTimeOffset.Parse("2025-01-01T00:00:00Z");
        context.Service = new McpService(settingsService, new McpTokenStore(paths.DataRoot),
            new McpTools(new McpToolServices(app, store, settingsService, context._installations, context.Games, mojang, fabric, fabric.Modrinth,
                new ModpackInstaller(fabric.Modrinth, mojang, fabric, paths), content, worlds,
                new InstanceBackup(store, content, () => now, null), new WorldBackup(store, content, worlds, () => now, null),
                key => key, failure => failure.Reason.ToString(), reason => reason.ToString(), () => AccessToken)),
            "1.2.3", context.Port);
        if (enable) await context.Service.SetEnabledAsync(true);
        return context;
    }

    public GameInstance CreateInstance(string name, bool ready = true, bool offline = false,
        LaunchArgumentSource source = LaunchArgumentSource.Mojang)
    {
        var prepared = new PreparedInstallation(
            new MojangVersionEntry { Id = "1.21.4", Type = "release", Url = "https://test.invalid/a.json", Sha1 = new string('a', 40) },
            GameArchitecture.X64,
            new MojangVersionMetadata
            {
                Id = "1.21.4",
                JavaVersion = new MojangJavaRequirement { Component = "java-runtime", MajorVersion = 21 }
            },
            [], new MojangJavaRuntimePackage(), new MojangJavaRuntimeManifest(), [], []);
        var instance = Store.Create(new InstanceDraft
        {
            Name = name,
            OfflineMode = offline,
            ArgumentSource = source,
            Parameters = new InstanceParameters { JavaArguments = "-Dcustom=true" }
        }, prepared);
        var root = Store.GetInstanceDirectory(instance.Id);
        Directory.CreateDirectory(Path.Combine(root, "java", "bin"));
        File.WriteAllText(Path.Combine(root, "java", "bin", "javaw.exe"), "");
        if (ready) Store.CompleteInstallation(instance.Id, new InstallationResult(GameArchitecture.X64, "bin/javaw.exe", 21, false));
        return Store.List().Single(item => item.Id == instance.Id);
    }

    public async Task<HttpResponseMessage> SendAsync(string? body, Action<HttpRequestMessage>? change = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Service.Endpoint);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (Service.Running) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        change?.Invoke(request);
        return await _client.SendAsync(request);
    }

    /// <summary>Returns the structured result after checking that the text content repeats it.</summary>
    public async Task<JsonElement> CallAsync(string tool, object? arguments = null)
    {
        var result = await ResultAsync(tool, arguments ?? new { });
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.IsFalse(result.GetProperty("isError").GetBoolean(), text);
        Assert.AreEqual(result.GetProperty("structuredContent").GetRawText(), text);
        return result.GetProperty("structuredContent");
    }

    public async Task<string> CallErrorAsync(string tool, object arguments)
    {
        var result = await ResultAsync(tool, arguments);
        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        Assert.IsFalse(result.TryGetProperty("structuredContent", out _));
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    public async Task<JsonElement> CompleteAsync(JsonElement started)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var operation = await CallAsync("get_operation", new { operation_id = started.GetProperty("operation_id").GetGuid() });
            if (operation.GetProperty("status").GetString() != "running") return operation;
            await Task.Delay(20, timeout.Token);
        }
    }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await Service.DisposeAsync();
        Exit.TrySetResult(0);
        await _installations.DisposeAsync();
        await Store.DisposeAsync();
        _client.Dispose();
        _catalog.Dispose();
        await _temporary.DisposeAsync();
    }

    private async Task<JsonElement> ResultAsync(string tool, object arguments)
    {
        using var response = await SendAsync(JsonSerializer.Serialize(
            new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("result");
    }

    private async Task<GameProcessLaunch> StartGameAsync(MinecraftLaunchPlan plan, Guid id, string root, Guid? session, CancellationToken token)
    {
        Interlocked.Increment(ref _startCount);
        if (BeforeStart is { } wait) await wait();
        return new GameProcessLaunch(new GameProcessRecord(id, 4242, 1_700_000_000, 0, session), Games.GetLaunchLogPath(id), Exit.Task);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }
}

/// <summary>Answers of Mojang, Fabric and Modrinth for one version and one modpack without files.</summary>
internal static class McpTestCatalog
{
    private const string Mojang = "https://piston-meta.mojang.com/";
    private static readonly byte[] Metadata = JsonSerializer.SerializeToUtf8Bytes(new
    {
        id = "1.21.4",
        downloads = new { client = new { url = Mojang + "client.jar", sha1 = new string('0', 40), size = 0 } },
        libraries = Array.Empty<object>(),
        javaVersion = new { component = "java-runtime", majorVersion = 21 },
        mainClass = "net.minecraft.client.main.Main",
        arguments = new { game = Array.Empty<object>(), jvm = Array.Empty<object>() }
    });
    private static readonly byte[] Runtime = JsonSerializer.SerializeToUtf8Bytes(new
    {
        files = new Dictionary<string, object>
        {
            ["bin/javaw.exe"] = new
            {
                type = "file",
                executable = true,
                downloads = new { raw = new { url = Mojang + "javaw.exe", sha1 = new string('0', 40), size = 0 } }
            }
        }
    });
    private static readonly byte[] Pack = CreatePack();

    internal static HttpResponseMessage Respond(Uri uri) => uri.AbsolutePath switch
    {
        _ when uri.AbsoluteUri == MojangClient.CatalogUrl => Json(new
        {
            latest = new { release = "1.21.4" },
            versions = new[]
            {
                new { id = "25w01a", type = "snapshot", url = Mojang + "snapshot.json", sha1 = new string('0', 40) },
                new { id = "1.21.4", type = "release", url = Mojang + "metadata.json", sha1 = Sha1(Metadata) }
            }
        }),
        _ when uri.AbsoluteUri == MojangClient.RuntimeIndexUrl => Json(new[] { "windows-x64", "windows-arm64" }.ToDictionary(key => key, _ =>
            new Dictionary<string, object>
            {
                ["java-runtime"] = new[]
                {
                    new
                    {
                        manifest = new { url = Mojang + "runtime.json", sha1 = Sha1(Runtime), size = Runtime.Length },
                        version = new { name = "21.0.1", released = "2026-01-01T00:00:00Z" }
                    }
                }
            })),
        "/net/minecraftforge/forge/maven-metadata.xml" => Bytes("<versions><version>1.21.4-54.1.0</version></versions>"u8.ToArray()),
        "/metadata.json" => Bytes(Metadata),
        "/runtime.json" => Bytes(Runtime),
        "/packs/fixture.mrpack" => Bytes(Pack),
        "/v2/versions/loader/1.21.4" => Json(new[] { new { loader = new { version = "0.16.10", stable = true } } }),
        "/v2/search" => Json(new
        {
            hits = new[]
            {
                new
                {
                    project_id = "project123", slug = "fixture", title = "Fixture Pack", description = "Test",
                    project_type = "modpack", author = "Author", downloads = 42
                }
            },
            total_hits = 1
        }),
        "/v2/projects" => Json(new[]
        {
            new { id = "project123", slug = "fixture", title = "Fixture Pack", description = "Test", project_type = "modpack", downloads = 42 }
        }),
        "/v2/project/project123/version" => Json(new[]
        {
            new
            {
                id = "version123",
                project_id = "project123",
                version_number = "1.0.0",
                version_type = "release",
                date_published = "2026-01-01T00:00:00Z",
                game_versions = new[] { "1.21.4" },
                loaders = new[] { "minecraft" },
                dependencies = Array.Empty<object>(),
                files = new[]
                {
                    new
                    {
                        filename = "fixture.mrpack",
                        url = "https://cdn.modrinth.com/packs/fixture.mrpack",
                        size = Pack.Length,
                        primary = true,
                        hashes = new { sha1 = Sha1(Pack), sha512 = Convert.ToHexString(SHA512.HashData(Pack)).ToLowerInvariant() }
                    }
                }
            }
        }),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound)
    };

    private static byte[] CreatePack()
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        using (var stream = archive.CreateEntry("modrinth.index.json").Open())
        {
            stream.Write("""
                {"formatVersion":1,"game":"minecraft","versionId":"1","name":"Fixture Pack","files":[],"dependencies":{"minecraft":"1.21.4"}}
                """u8);
        }

        return output.ToArray();
    }

    private static HttpResponseMessage Json<T>(T value) => Bytes(JsonSerializer.SerializeToUtf8Bytes(value));
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static string Sha1(byte[] bytes) => Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
}
