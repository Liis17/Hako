using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Hako.Core;
using Hako.Core.Instances;
using Hako.Core.Mcp;

namespace Hako.Tests;

/// <summary>Every test talks to a real server on a free loopback port; builds, settings and tokens are temporary.</summary>
[TestClass]
public sealed class McpTests
{
    private const string Ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

    private static readonly string[] ToolNames =
    [
        "list_instances", "get_instance", "list_mods", "list_resource_packs", "list_worlds", "launch_instance", "read_game_console",
        "list_minecraft_versions", "list_fabric_loaders", "list_loaders", "create_instance", "search_modpacks", "list_modpack_versions",
        "install_modpack", "backup_instance", "backup_world", "get_operation"
    ];

    [TestMethod]
    public async Task RequestsNeedTheTokenAndALocalHostAndOrigin()
    {
        await using var server = await McpTestContext.StartAsync();

        using var noToken = await server.SendAsync(Ping, request => request.Headers.Authorization = null);
        using var wrongToken = await server.SendAsync(Ping,
            request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string('x', 43)));
        using var foreignOrigin = await server.SendAsync(Ping, request => request.Headers.Add("Origin", "https://evil.test"));
        using var nullOrigin = await server.SendAsync(Ping, request => request.Headers.Add("Origin", "null"));
        using var ownOrigin = await server.SendAsync(Ping,
            request => request.Headers.Add("Origin", new Uri(server.Service.Endpoint).GetLeftPart(UriPartial.Authority)));
        using var foreignHost = await server.SendAsync(Ping, request => request.Headers.Host = "evil.test");
        using var authorized = await server.SendAsync(Ping);

        Assert.AreEqual(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, foreignOrigin.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, nullOrigin.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, ownOrigin.StatusCode);
        // HTTP.sys rejects a foreign Host with 400 before the request reaches the launcher.
        Assert.IsTrue(foreignHost.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden);
        Assert.AreEqual(HttpStatusCode.OK, authorized.StatusCode);
    }

    [TestMethod]
    public async Task TransportRejectsOtherMethodsTypesPathsAndLargeBodies()
    {
        await using var server = await McpTestContext.StartAsync();
        var oversized = new string(' ', 1024 * 1024 + 1);

        using var get = await server.SendAsync(null, request => request.Method = HttpMethod.Get);
        using var delete = await server.SendAsync(null, request => request.Method = HttpMethod.Delete);
        using var text = await server.SendAsync(Ping, request => request.Content!.Headers.ContentType = new MediaTypeHeaderValue("text/plain"));
        using var path = await server.SendAsync(Ping, request => request.RequestUri = new Uri(server.Service.Endpoint + "/other"));
        using var large = await server.SendAsync(oversized);
        using var chunked = await server.SendAsync(oversized, request => request.Headers.TransferEncodingChunked = true);
        using var notification = await server.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        using var broken = await server.SendAsync("{");
        using var batch = await server.SendAsync("[" + Ping + "]");

        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, delete.StatusCode);
        Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, path.StatusCode);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, notification.StatusCode);
        Assert.AreEqual("", await notification.Content.ReadAsStringAsync());
        Assert.AreEqual(-32700, await ErrorCodeAsync(broken));
        Assert.AreEqual(-32600, await ErrorCodeAsync(batch));
    }

    [TestMethod]
    [DataRow("2025-06-18", "2025-06-18")]
    [DataRow("2025-11-25", "2025-11-25")]
    [DataRow("2024-11-05", "2025-11-25")]
    public async Task InitializeNegotiatesTheVersion(string requested, string expected)
    {
        await using var server = await McpTestContext.StartAsync();

        using var response = await server.SendAsync("""
            {"jsonrpc":"2.0","id":"a","method":"initialize","params":{"protocolVersion":"VERSION","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
            """.Replace("VERSION", requested));
        var message = await McpTestContext.JsonAsync(response);
        using var next = await server.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            request => request.Headers.Add("MCP-Protocol-Version", expected));
        using var unknown = await server.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
            request => request.Headers.Add("MCP-Protocol-Version", "1999-01-01"));

        Assert.AreEqual("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.IsFalse(response.Headers.Contains("Mcp-Session-Id"));
        Assert.AreEqual("a", message.GetProperty("id").GetString());
        var result = message.GetProperty("result");
        Assert.AreEqual(expected, result.GetProperty("protocolVersion").GetString());
        Assert.AreEqual(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("tools").ValueKind);
        Assert.AreEqual("hako", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [TestMethod]
    public async Task StatelessRevisionChecksHeadersAndMarksResults()
    {
        await using var server = await McpTestContext.StartAsync();

        using var discover = await StatelessAsync("server/discover");
        using var call = await StatelessAsync("tools/call", "list_instances",
            "=?base64?" + Convert.ToBase64String("list_instances"u8) + "?=");
        using var mismatch = await StatelessAsync("tools/call", "list_instances", "get_instance");
        using var unknown = await StatelessAsync("resources/list");

        var discovered = (await McpTestContext.JsonAsync(discover)).GetProperty("result");
        Assert.AreEqual("complete", discovered.GetProperty("resultType").GetString());
        CollectionAssert.AreEqual(new[] { "2026-07-28", "2025-11-25", "2025-06-18" },
            discovered.GetProperty("supportedVersions").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.AreEqual("complete", (await McpTestContext.JsonAsync(call)).GetProperty("result").GetProperty("resultType").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.AreEqual(-32020, await ErrorCodeAsync(mismatch));
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        Task<HttpResponseMessage> StatelessAsync(string method, string? tool = null, string? nameHeader = null)
        {
            var parameters = new Dictionary<string, object>
            {
                ["_meta"] = new Dictionary<string, object>
                {
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientCapabilities"] = new { }
                }
            };
            if (tool is not null) parameters["name"] = tool;
            return server.SendAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), request =>
            {
                request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
                request.Headers.Add("Mcp-Method", method);
                if (nameHeader is not null) request.Headers.Add("Mcp-Name", nameHeader);
            });
        }
    }

    [TestMethod]
    public async Task ToolsListDescribesExactlyTheContractWithAnnotations()
    {
        await using var server = await McpTestContext.StartAsync();

        using var response = await server.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        var tools = (await McpTestContext.JsonAsync(response)).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();

        CollectionAssert.AreEquivalent(ToolNames, tools.Select(tool => tool.GetProperty("name").GetString()).ToArray());
        string[] changing = ["launch_instance", "create_instance", "install_modpack", "backup_instance", "backup_world"];
        foreach (var tool in tools)
        {
            var annotations = tool.GetProperty("annotations");
            Assert.AreEqual(!changing.Contains(tool.GetProperty("name").GetString()), annotations.GetProperty("readOnlyHint").GetBoolean());
            Assert.IsFalse(annotations.GetProperty("destructiveHint").GetBoolean());
            var schema = tool.GetProperty("inputSchema");
            foreach (var required in schema.GetProperty("required").EnumerateArray())
            {
                Assert.IsTrue(schema.GetProperty("properties").TryGetProperty(required.GetString()!, out _));
            }
        }
    }

    [TestMethod]
    public async Task ErrorsAreToolResultsExceptForAnUnknownTool()
    {
        await using var server = await McpTestContext.StartAsync();

        using var unknownTool = await server.SendAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"delete_instance","arguments":{}}}""");
        Assert.AreEqual(-32602, await ErrorCodeAsync(unknownTool));
        StringAssert.Contains(await server.CallErrorAsync("get_instance", new { }), "instance_id");
        StringAssert.Contains(await server.CallErrorAsync("get_instance", new { instance_id = Guid.NewGuid() }), "Unknown instance_id");
        StringAssert.Contains(await server.CallErrorAsync("get_operation", new { operation_id = Guid.NewGuid() }), "Unknown operation_id");
        StringAssert.Contains(await server.CallErrorAsync("list_modpack_versions", new { project_id = "../user" }), "project_id");
        Assert.AreEqual("InstallationErrorStorageInvalidBuildName", await server.CallErrorAsync("create_instance",
            new { name = "../x", minecraft_version = "1.21.4", loader = "vanilla" }));
        StringAssert.Contains(await server.CallErrorAsync("create_instance",
            new { name = "Build", minecraft_version = "1.21.4", loader = "unknown" }), "loader");
    }

    [TestMethod]
    public async Task InstancesExposeStateAndEffectiveSettings()
    {
        await using var server = await McpTestContext.StartAsync(new UserSettings("en", JavaArguments: "-Dglobal=true", Fullscreen: true));
        var custom = server.CreateInstance("Custom Build", source: LaunchArgumentSource.Custom);
        var global = server.CreateInstance("Global Build", source: LaunchArgumentSource.Global);

        var listed = (await server.CallAsync("list_instances")).GetProperty("instances").EnumerateArray().ToArray();
        var customResult = await server.CallAsync("get_instance", new { instance_id = custom.Id });
        var globalResult = await server.CallAsync("get_instance", new { instance_id = global.Id });

        Assert.AreEqual(2, listed.Length);
        var first = listed.Single(item => item.GetProperty("id").GetGuid() == custom.Id);
        Assert.AreEqual("Custom Build", first.GetProperty("name").GetString());
        Assert.AreEqual("1.21.4", first.GetProperty("minecraft_version").GetString());
        Assert.AreEqual("vanilla", first.GetProperty("loader").GetString());
        Assert.AreEqual(JsonValueKind.Null, first.GetProperty("loader_version").ValueKind);
        Assert.AreEqual(server.Store.GetInstanceDirectory(custom.Id), first.GetProperty("path").GetString());
        Assert.AreEqual("ready", first.GetProperty("install_state").GetString());
        Assert.AreEqual("idle", first.GetProperty("run_state").GetString());
        var customSettings = customResult.GetProperty("settings");
        Assert.AreEqual("custom", customSettings.GetProperty("argument_source").GetString());
        Assert.AreEqual("-Dcustom=true", customSettings.GetProperty("java_arguments").GetString());
        Assert.IsFalse(customSettings.GetProperty("fullscreen").GetBoolean());
        Assert.AreEqual(21, customSettings.GetProperty("java_major_version").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, customResult.GetProperty("install_error").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, customResult.GetProperty("run_error").ValueKind);
        Assert.AreEqual("-Dglobal=true", globalResult.GetProperty("settings").GetProperty("java_arguments").GetString());
        Assert.IsTrue(globalResult.GetProperty("settings").GetProperty("fullscreen").GetBoolean());
    }

    [TestMethod]
    public async Task ContentListsReadModsPacksWorldsAndDatapacks()
    {
        await using var server = await McpTestContext.StartAsync();
        var instance = server.CreateInstance("Build");
        var minecraft = Path.Combine(server.Store.GetInstanceDirectory(instance.Id), "minecraft");
        WriteZip(Path.Combine(minecraft, "mods", "sodium-1.jar"), "fabric.mod.json", """{"id":"sodium","name":"Sodium","version":"0.6.0"}""");
        WriteZip(Path.Combine(minecraft, "mods", "plain.jar.disabled"), "readme.txt", "");
        WriteZip(Path.Combine(minecraft, "resourcepacks", "Faithful.zip"), "pack.mcmeta", "{}");
        var world = Path.Combine(minecraft, "saves", "New World");
        Directory.CreateDirectory(world);
        await File.WriteAllBytesAsync(Path.Combine(world, "level.dat"),
            WorldTestFixture.Create("Мой мир", gameType: 1, lastPlayed: 1_700_000_000_000).Compressed);
        WriteZip(Path.Combine(world, "datapacks", "Extra.zip"), "pack.mcmeta", "{}");
        var arguments = new { instance_id = instance.Id };

        var mods = (await server.CallAsync("list_mods", arguments)).GetProperty("mods").EnumerateArray()
            .ToDictionary(item => item.GetProperty("file_name").GetString()!);
        var pack = (await server.CallAsync("list_resource_packs", arguments)).GetProperty("resource_packs").EnumerateArray().Single();
        var listedWorld = (await server.CallAsync("list_worlds", arguments)).GetProperty("worlds").EnumerateArray().Single();

        Assert.AreEqual("Sodium", mods["sodium-1.jar"].GetProperty("name").GetString());
        Assert.AreEqual("0.6.0", mods["sodium-1.jar"].GetProperty("version").GetString());
        Assert.IsTrue(mods["sodium-1.jar"].GetProperty("enabled").GetBoolean());
        Assert.AreEqual("local", mods["sodium-1.jar"].GetProperty("source").GetString());
        Assert.AreEqual("plain", mods["plain.jar.disabled"].GetProperty("name").GetString());
        Assert.AreEqual(JsonValueKind.Null, mods["plain.jar.disabled"].GetProperty("version").ValueKind);
        Assert.IsFalse(mods["plain.jar.disabled"].GetProperty("enabled").GetBoolean());
        Assert.AreEqual("Faithful", pack.GetProperty("name").GetString());
        Assert.AreEqual("New World", listedWorld.GetProperty("id").GetString());
        Assert.AreEqual("Мой мир", listedWorld.GetProperty("name").GetString());
        Assert.AreEqual("creative", listedWorld.GetProperty("game_mode").GetString());
        Assert.AreEqual("2023-11-14T22:13:20Z", listedWorld.GetProperty("last_played").GetString());
        Assert.IsTrue(listedWorld.GetProperty("size_bytes").GetInt64() > 0);
        Assert.AreEqual("Extra.zip", listedWorld.GetProperty("datapacks")[0].GetProperty("file_name").GetString());
        Assert.IsFalse(listedWorld.GetProperty("datapacks")[0].TryGetProperty("version", out _));
    }

    [TestMethod]
    public async Task DamagedContentHidesOnlyTheUnreadablePart()
    {
        await using var server = await McpTestContext.StartAsync();
        var instance = server.CreateInstance("Build");
        var minecraft = Path.Combine(server.Store.GetInstanceDirectory(instance.Id), "minecraft");
        WriteZip(Path.Combine(minecraft, "mods", "plain.jar"), "readme.txt", "");
        await File.WriteAllTextAsync(Path.Combine(minecraft, "mods", ".hako-mods.json"), "damaged");
        foreach (var name in new[] { "Damaged", "Good" })
        {
            var world = Directory.CreateDirectory(Path.Combine(minecraft, "saves", name)).FullName;
            await File.WriteAllBytesAsync(Path.Combine(world, "level.dat"), WorldTestFixture.Create(name).Compressed);
        }

        await File.WriteAllTextAsync(Path.Combine(minecraft, "saves", "Damaged", "datapacks"), "not a folder");
        var arguments = new { instance_id = instance.Id };

        var mod = (await server.CallAsync("list_mods", arguments)).GetProperty("mods").EnumerateArray().Single();
        var worlds = (await server.CallAsync("list_worlds", arguments)).GetProperty("worlds").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!);

        Assert.AreEqual("plain.jar", mod.GetProperty("file_name").GetString());
        Assert.AreEqual(JsonValueKind.Null, worlds["Damaged"].GetProperty("datapacks").ValueKind);
        Assert.AreEqual(0, worlds["Good"].GetProperty("datapacks").GetArrayLength());
    }

    [TestMethod]
    public async Task LaunchFollowsTheRulesOfThePlayButton()
    {
        await using var server = await McpTestContext.StartAsync();
        var broken = server.CreateInstance("Broken", ready: false);
        server.Store.SetInstallationStatus(broken.Id, InstanceInstallationState.Failed, pauseRequested: false);
        var ready = server.CreateInstance("Ready", offline: true);

        var online = server.CreateInstance("Online");

        Assert.AreEqual("PlayBlockedNoSession", await server.CallErrorAsync("launch_instance", new { instance_id = online.Id }));
        Assert.IsNull(server.Games.GetState(online.Id));
        Assert.AreEqual("PlayBlockedNotReady", await server.CallErrorAsync("launch_instance", new { instance_id = broken.Id }));
        var launched = await server.CallAsync("launch_instance", new { instance_id = ready.Id });
        var again = await server.CallErrorAsync("launch_instance", new { instance_id = ready.Id });
        server.Exit.SetResult(7);
        await TestData.WaitUntilAsync(() => server.Games.GetState(ready.Id)?.Phase == GameRunPhase.Failed);
        var failed = await server.CallAsync("get_instance", new { instance_id = ready.Id });

        Assert.AreEqual("running", launched.GetProperty("run_state").GetString());
        Assert.AreEqual("PlayBlockedRunning", again);
        Assert.AreEqual(1, server.StartCount);
        Assert.AreEqual("failed", failed.GetProperty("run_state").GetString());
        Assert.AreEqual("LaunchGameExitCode", failed.GetProperty("run_error").GetString());
    }

    [TestMethod]
    public async Task ConsoleIsReadByOffsetWithoutBreakingCharactersOrLeakingTokens()
    {
        await using var server = await McpTestContext.StartAsync();
        var instance = server.CreateInstance("Build");
        var empty = await server.CallAsync("read_game_console", new { instance_id = instance.Id });
        Assert.AreEqual("", empty.GetProperty("text").GetString());
        Assert.AreEqual(0, empty.GetProperty("total_bytes").GetInt64());

        var log = server.Games.GetLaunchLogPath(instance.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJlLXZhbHVl";
        await File.WriteAllTextAsync(log, $"Привет, мир 🎮\n--accessToken, {jwt}\nAuthorization: Bearer unknown-secret-value\nsession {McpTestContext.AccessToken} end\n");

        var collected = new StringBuilder();
        long offset = 0;
        long total;
        do
        {
            var chunk = await server.CallAsync("read_game_console", new { instance_id = instance.Id, offset, max_bytes = 7 });
            Assert.IsTrue(chunk.GetProperty("next_offset").GetInt64() > offset);
            collected.Append(chunk.GetProperty("text").GetString());
            offset = chunk.GetProperty("next_offset").GetInt64();
            total = chunk.GetProperty("total_bytes").GetInt64();
        }
        while (offset < total);

        var text = collected.ToString();
        StringAssert.StartsWith(text, "Привет, мир 🎮\n");
        StringAssert.EndsWith(text, " end\n");
        for (var end = 8; end <= jwt.Length; end += 8)
        {
            Assert.IsFalse(text.Contains(jwt[(end - 8)..end], StringComparison.Ordinal));
        }

        Assert.IsFalse(text.Contains(McpTestContext.AccessToken, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("unknown", StringComparison.Ordinal));

        await File.AppendAllTextAsync(log, "next\n");
        var appended = await server.CallAsync("read_game_console", new { instance_id = instance.Id, offset });
        Assert.AreEqual("next\n", appended.GetProperty("text").GetString());
        Assert.IsFalse(appended.GetProperty("reset").GetBoolean());

        await File.WriteAllTextAsync(log, "new log\n");
        var restarted = await server.CallAsync("read_game_console", new { instance_id = instance.Id, offset });
        Assert.IsTrue(restarted.GetProperty("reset").GetBoolean());
        Assert.AreEqual("new log\n", restarted.GetProperty("text").GetString());

        await File.WriteAllTextAsync(log, new string('a', 300 * 1024) + "tail");
        var tail = await server.CallAsync("read_game_console", new { instance_id = instance.Id });
        Assert.AreEqual(64 * 1024, tail.GetProperty("text").GetString()!.Length);
        StringAssert.EndsWith(tail.GetProperty("text").GetString(), "tail");
        StringAssert.Contains(await server.CallErrorAsync("read_game_console",
            new { instance_id = instance.Id, max_bytes = 256 * 1024 + 1 }), "max_bytes");
    }

    [TestMethod]
    public async Task BackupsNeverReplaceFilesAndReportTheirPath()
    {
        await using var server = await McpTestContext.StartAsync();
        var instance = server.CreateInstance("Build");
        var world = Path.Combine(server.Store.GetInstanceDirectory(instance.Id), "minecraft", "saves", "World");
        Directory.CreateDirectory(world);
        await File.WriteAllBytesAsync(Path.Combine(world, "level.dat"), WorldTestFixture.Create().Compressed);
        var destination = Directory.CreateDirectory(Path.Combine(server.Root, "My Backups")).FullName;
        var occupied = Path.Combine(destination, "Build_2025-01-01_00-00-00.hakobackup");
        await File.WriteAllTextAsync(occupied, "mine");
        var arguments = new { instance_id = instance.Id, destination_directory = destination };
        var worldArguments = new { instance_id = instance.Id, world_id = "World", destination_directory = destination };

        var build = await server.CompleteAsync(await server.CallAsync("backup_instance", arguments));
        var firstWorld = await server.CompleteAsync(await server.CallAsync("backup_world", worldArguments));
        var secondWorld = await server.CompleteAsync(await server.CallAsync("backup_world", worldArguments));

        Assert.AreEqual("mine", await File.ReadAllTextAsync(occupied));
        Assert.AreEqual("succeeded", build.GetProperty("status").GetString());
        Assert.AreEqual(Path.Combine(destination, "Build_2025-01-01_00-00-00 (2).hakobackup"), build.GetProperty("path").GetString());
        Assert.AreEqual(JsonValueKind.Null, build.GetProperty("error").ValueKind);
        Assert.AreEqual(Path.Combine(destination, "Build_World_2025-01-01_00-00-00.hakoworld"), firstWorld.GetProperty("path").GetString());
        Assert.AreEqual(Path.Combine(destination, "Build_World_2025-01-01_00-00-00 (2).hakoworld"), secondWorld.GetProperty("path").GetString());
        using (var archive = ZipFile.OpenRead(build.GetProperty("path").GetString()!)) Assert.IsTrue(archive.Entries.Count > 1);
        // No partial files and no standard backup folder are left.
        Assert.AreEqual(4, Directory.GetFileSystemEntries(destination).Length);
        Assert.IsFalse(Directory.Exists(Path.Combine(server.Store.GameRoot, InstanceStorage.BackupsFolder)));
    }

    [TestMethod]
    public async Task BackupsRejectWrongDestinationsAndBuildsThatAreNotReady()
    {
        await using var server = await McpTestContext.StartAsync();
        var instance = server.CreateInstance("Build");
        var broken = server.CreateInstance("Broken", ready: false);
        server.Store.SetInstallationStatus(broken.Id, InstanceInstallationState.Failed, pauseRequested: false);
        var root = server.Store.GetInstanceDirectory(instance.Id);

        var junction = Path.Combine(server.Root, "junction");
        using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            ["/c", "mklink", "/J", junction, root]) { CreateNoWindow = true })!) await process.WaitForExitAsync();
        Assert.IsTrue(Directory.Exists(junction));

        foreach (var destination in new[]
        {
            "relative", Path.Combine(server.Root, "missing"), root, Path.Combine(root, "java"), @"\\?\" + server.Root,
            "//?/" + root.Replace('\\', '/'), junction, Path.Combine(junction, "java")
        })
        {
            StringAssert.Contains(await server.CallErrorAsync("backup_instance",
                new { instance_id = instance.Id, destination_directory = destination }), "destination");
        }

        Directory.Delete(junction);
        StringAssert.Contains(await server.CallErrorAsync("backup_world",
            new { instance_id = instance.Id, world_id = "..", destination_directory = server.Root }), nameof(InstanceWorldFailureReason.InvalidWorldId));
        var operation = await server.CompleteAsync(await server.CallAsync("backup_instance",
            new { instance_id = broken.Id, destination_directory = server.Root }));
        Assert.AreEqual("failed", operation.GetProperty("status").GetString());
        Assert.AreEqual(nameof(BackupFailureReason.BuildNotReady), operation.GetProperty("error").GetString());
        Assert.AreEqual(JsonValueKind.Null, operation.GetProperty("path").ValueKind);
    }

    [TestMethod]
    public async Task LoaderToolsPinForgeWithoutFabricApi()
    {
        await using var server = await McpTestContext.StartAsync();
        var loaders = await server.CallAsync("list_loaders", new { minecraft_version = "1.21.4", loader = "forge" });
        Assert.AreEqual("54.1.0", loaders.GetProperty("loaders")[0].GetProperty("version").GetString());
        var created = await server.CallAsync("create_instance",
            new { name = "Forge", minecraft_version = "1.21.4", loader = "forge" });
        var instance = server.Store.List().Single(item => item.Id == created.GetProperty("instance_id").GetGuid());
        Assert.AreEqual(InstanceModLoader.Forge, instance.ModLoader);
        Assert.AreEqual("54.1.0", instance.LoaderVersion);
        Assert.IsNull(instance.FabricConfiguration);
    }

    [TestMethod]
    public async Task CatalogToolsCreateABuildAndInstallAModpack()
    {
        await using var server = await McpTestContext.StartAsync();

        var versions = (await server.CallAsync("list_minecraft_versions")).GetProperty("versions").EnumerateArray().ToArray();
        var snapshots = (await server.CallAsync("list_minecraft_versions", new { include_snapshots = true })).GetProperty("versions");
        var loader = (await server.CallAsync("list_fabric_loaders", new { minecraft_version = "1.21.4" })).GetProperty("loaders")[0];
        var created = await server.CallAsync("create_instance", new { name = "Made By Tool", minecraft_version = "1.21.4", loader = "vanilla" });
        var found = (await server.CallAsync("search_modpacks", new { query = "pack", limit = 5 })).GetProperty("modpacks")[0];
        var packVersion = (await server.CallAsync("list_modpack_versions", new { project_id = "project123" })).GetProperty("versions")[0];
        var installed = await server.CallAsync("install_modpack", new { project_id = "project123" });

        Assert.AreEqual("1.21.4", versions.Single().GetProperty("id").GetString());
        Assert.AreEqual(2, snapshots.GetArrayLength());
        Assert.AreEqual("0.16.10", loader.GetProperty("version").GetString());
        Assert.IsTrue(loader.GetProperty("stable").GetBoolean());
        Assert.AreEqual("Made By Tool", server.Store.List().Single(item => item.Id == created.GetProperty("instance_id").GetGuid()).Name);
        Assert.IsTrue(created.GetProperty("install_state").GetString() is "queued" or "installing");
        var progress = (await server.CallAsync("get_instance", new { instance_id = created.GetProperty("instance_id").GetGuid() })).GetProperty("install_progress");
        Assert.IsTrue(progress.ValueKind == JsonValueKind.Null || progress.GetDouble() is >= 0 and <= 1);
        Assert.AreEqual("project123", found.GetProperty("project_id").GetString());
        Assert.AreEqual("Author", found.GetProperty("author").GetString());
        Assert.AreEqual(42, found.GetProperty("downloads").GetInt64());
        Assert.AreEqual("version123", packVersion.GetProperty("version_id").GetString());
        Assert.AreEqual("1.21.4", packVersion.GetProperty("minecraft_version").GetString());
        Assert.AreEqual("vanilla", packVersion.GetProperty("loader").GetString());
        var pack = server.Store.List().Single(item => item.Id == installed.GetProperty("instance_id").GetGuid());
        Assert.AreEqual("Fixture Pack", pack.Name);
        Assert.AreEqual("version123", pack.ModpackVersionID);
        Assert.AreEqual("InstallationErrorStorageDuplicateBuildName",
            await server.CallErrorAsync("install_modpack", new { project_id = "project123" }));
        StringAssert.Contains(await server.CallErrorAsync("install_modpack",
            new { project_id = "project123", version_id = "other", name = "Other" }), "version");
    }

    [TestMethod]
    public async Task ServerIsOffByDefaultAndTheSwitchIsSaved()
    {
        await using var server = await McpTestContext.StartAsync(enable: false);
        await server.Service.StartAsync();
        Assert.IsFalse(server.Service.Enabled);
        Assert.IsFalse(server.Service.Running);
        Assert.IsFalse(File.Exists(server.TokenPath));
        await Assert.ThrowsAsync<HttpRequestException>(() => server.SendAsync(Ping));

        await server.Service.SetEnabledAsync(true);
        await server.Service.StartAsync();
        Assert.IsTrue(server.Service.Running);
        Assert.IsNull(server.Service.ErrorResourceKey);
        Assert.AreEqual(true, server.Settings.Settings!.McpEnabled);

        await server.Service.SetEnabledAsync(false);
        Assert.IsFalse(server.Service.Running);
        Assert.AreEqual(false, server.Settings.Settings!.McpEnabled);
        await Assert.ThrowsAsync<HttpRequestException>(() => server.SendAsync(Ping));

        server.Settings.FailSave = true;
        await server.Service.SetEnabledAsync(true);
        Assert.IsFalse(server.Service.Enabled);
        Assert.IsFalse(server.Service.Running);
        Assert.AreEqual("McpErrorSettings", server.Service.ErrorResourceKey);
    }

    [TestMethod]
    public async Task ClosingWaitsForTheRunningCall()
    {
        await using var server = await McpTestContext.StartAsync();
        var instance = server.CreateInstance("Build", offline: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeStart = () => { started.SetResult(); return release.Task; };

        var call = server.CallAsync("launch_instance", new { instance_id = instance.Id });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var closing = server.Service.DisposeAsync().AsTask();
        Assert.AreNotSame(closing, await Task.WhenAny(closing, Task.Delay(200)));
        release.SetResult();
        await closing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsFalse(server.Service.Running);
        // The connection is closed with the server, so the client may get no answer.
        try { await call; } catch (HttpRequestException) { }
    }

    [TestMethod]
    public async Task OccupiedPortIsReportedAndTheServerStartsAfterItIsReleased()
    {
        await using var first = await McpTestContext.StartAsync();
        await using var second = await McpTestContext.StartAsync(port: first.Port);

        Assert.IsTrue(second.Service.Enabled);
        Assert.IsFalse(second.Service.Running);
        Assert.AreEqual("McpErrorPortInUse", second.Service.ErrorResourceKey);

        await first.Service.SetEnabledAsync(false);
        await second.Service.SetEnabledAsync(true);
        Assert.IsTrue(second.Service.Running);
        Assert.IsNull(second.Service.ErrorResourceKey);
        await second.Service.SetEnabledAsync(false);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            await using var third = await McpTestContext.StartAsync(port: ((IPEndPoint)listener.LocalEndpoint).Port);
            Assert.AreEqual("McpErrorPortInUse", third.Service.ErrorResourceKey);
        }
        finally { listener.Stop(); }
    }

    [TestMethod]
    public async Task RenewedTokenReplacesTheOldOneAndIsStoredProtected()
    {
        await using var server = await McpTestContext.StartAsync();
        var old = server.Token;

        await server.Service.RenewTokenAsync();

        Assert.AreNotEqual(old, server.Token);
        using var rejected = await server.SendAsync(Ping, request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", old));
        using var accepted = await server.SendAsync(Ping);
        Assert.AreEqual(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        Assert.AreEqual(43, server.Token.Length);
        var stored = await File.ReadAllBytesAsync(server.TokenPath);
        Assert.AreEqual(-1, stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(server.Token)));
    }

    private static async Task<int> ErrorCodeAsync(HttpResponseMessage response) =>
        (await McpTestContext.JsonAsync(response)).GetProperty("error").GetProperty("code").GetInt32();

    private static void WriteZip(string path, string entry, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
        writer.Write(text);
    }
}
