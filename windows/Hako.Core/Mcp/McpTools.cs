using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hako.Core.Instances;
using Hako.Core.Minecraft;

namespace Hako.Core.Mcp;

/// <summary>The launcher services that the tools share with the interface, and texts the interface already has.</summary>
public sealed record McpToolServices(
    AppCoordinator App,
    InstanceStore Store,
    UserSettingsService Settings,
    InstallationCoordinator Installations,
    GameLaunchCoordinator Games,
    MojangClient Mojang,
    FabricClient Fabric,
    ModrinthClient Modrinth,
    ModpackInstaller Modpacks,
    InstanceContent Content,
    InstanceWorlds Worlds,
    InstanceBackup Backups,
    WorldBackup WorldBackups,
    Func<string, string> Localize,
    Func<BackupFailure, string> DescribeBackupFailure,
    Func<InstanceWorldFailureReason, string> DescribeWorldFailure,
    Func<string?> CurrentAccessToken,
    Func<byte[], Task<byte[]>>? NormalizeIcon = null);

/// <summary>A wrong argument or a blocked action; the message is shown to the client as is.</summary>
internal sealed class McpToolException(string message) : Exception(message);

/// <summary>MCP tools. Every action goes through the coordinators and leases that the interface uses.</summary>
[SupportedOSPlatform("windows")]
public sealed class McpTools(McpToolServices services) : IAsyncDisposable
{
    private const int MaximumModMetadataBytes = 1024 * 1024;

    private sealed record Tool(string Name, string Description, string Properties, string[] Required, bool ReadOnly, bool OpenWorld,
        Func<McpTools, JsonElement, CancellationToken, Task<JsonObject>> Run);

    private sealed record Operation(string Status, string? Path = null, string? Error = null);

    private const string InstanceId = """ "instance_id":{"type":"string","format":"uuid","description":"Build id from list_instances"} """;
    private const string ProjectId = """ "project_id":{"type":"string","description":"Modrinth project id from search_modpacks"} """;
    private const string Destination = """ "destination_directory":{"type":"string","description":"Absolute path of an existing folder"} """;

    private static readonly Tool[] All =
    [
        new("list_instances", "Lists the launcher's Minecraft builds.", "", [], true, false,
            (tools, _, _) => Task.FromResult(tools.ListInstances())),
        new("get_instance", "Returns one build with its effective settings, installation progress from 0 to 1 and last errors.",
            InstanceId, ["instance_id"], true, false, (tools, input, token) => tools.GetInstanceAsync(input, token)),
        new("list_mods", "Lists the mods installed in a build.", InstanceId, ["instance_id"], true, false,
            (tools, input, token) => tools.ListContentAsync(input, "mods", InstanceContentTarget.Mods, token)),
        new("list_resource_packs", "Lists the resource packs installed in a build.", InstanceId, ["instance_id"], true, false,
            (tools, input, token) => tools.ListContentAsync(input, "resource_packs", InstanceContentTarget.Packs, token)),
        new("list_worlds", "Lists the local worlds of a build with their datapacks.", InstanceId, ["instance_id"], true, false,
            (tools, input, token) => tools.ListWorldsAsync(input, token)),
        new("launch_instance", "Starts Minecraft and answers after the game process has started or the launch has failed.",
            InstanceId, ["instance_id"], false, true, (tools, input, token) => tools.LaunchAsync(input, token)),
        new("read_game_console", "Reads the game output of the last launch. Without offset returns its end; pass next_offset to continue. "
            + "reset means that the log became shorter than offset and is read from its beginning.",
            InstanceId + """
            ,"offset":{"type":"integer","minimum":0,"description":"Byte offset, normally next_offset of the previous answer"}
            ,"max_bytes":{"type":"integer","minimum":4,"maximum":262144,"default":65536}
            """, ["instance_id"], true, false, (tools, input, token) => tools.ReadConsoleAsync(input, token)),
        new("list_minecraft_versions", "Lists Minecraft versions from the Mojang catalog, newest first.",
            """ "include_snapshots":{"type":"boolean","default":false} """, [], true, true,
            (tools, input, token) => tools.ListMinecraftVersionsAsync(input, token)),
        new("list_fabric_loaders", "Lists the Fabric Loader versions for a Minecraft version.",
            """ "minecraft_version":{"type":"string"} """, ["minecraft_version"], true, true,
            (tools, input, token) => tools.ListLoadersAsync(input, token, "fabric")),
        new("list_loaders", "Lists compatible versions of a mod loader for a Minecraft version.",
            """ "minecraft_version":{"type":"string"},"loader":{"type":"string","enum":["fabric","forge","neoforge","quilt"]} """,
            ["minecraft_version", "loader"], true, true,
            (tools, input, token) => tools.ListLoadersAsync(input, token, RequiredText(input, "loader"))),
        new("create_instance", "Creates a build and queues its installation. Follow the progress with get_instance.",
            """
            "name":{"type":"string","minLength":1,"maxLength":60,"description":"Latin letters, digits and spaces"}
            ,"minecraft_version":{"type":"string"}
            ,"loader":{"type":"string","enum":["vanilla","fabric","forge","neoforge","quilt"]}
            ,"loader_version":{"type":"string","description":"Omit for Vanilla. Defaults to a stable version when available. Forge versions exclude the Minecraft prefix."}
            """, ["name", "minecraft_version", "loader"], false, true, (tools, input, token) => tools.CreateInstanceAsync(input, token)),
        new("search_modpacks", "Searches Modrinth for modpacks that the launcher can install.",
            """
            "query":{"type":"string"}
            ,"limit":{"type":"integer","minimum":1,"maximum":100,"default":20}
            ,"offset":{"type":"integer","minimum":0,"default":0}
            """, ["query"], true, true, (tools, input, token) => tools.SearchModpacksAsync(input, token)),
        new("list_modpack_versions", "Lists the versions of a Modrinth modpack that the launcher can install, recommended first.",
            ProjectId, ["project_id"], true, true, (tools, input, token) => tools.ListModpackVersionsAsync(input, token)),
        new("install_modpack", "Creates a build from a Modrinth modpack and queues its installation. Follow the progress with get_instance.",
            ProjectId + """
            ,"version_id":{"type":"string","description":"The recommended version when omitted"}
            ,"name":{"type":"string","minLength":1,"maxLength":60,"description":"Latin letters, digits and spaces; the modpack title when omitted"}
            """, ["project_id"], false, true, (tools, input, token) => tools.InstallModpackAsync(input, token)),
        new("backup_instance", "Starts a backup of a build with its worlds. Existing files are never replaced. Follow it with get_operation.",
            InstanceId + "," + Destination, ["instance_id", "destination_directory"], false, false,
            (tools, input, _) => Task.FromResult(tools.BackupInstance(input))),
        new("backup_world", "Starts a backup of one world. Existing files are never replaced. Follow it with get_operation.",
            InstanceId + """ ,"world_id":{"type":"string","description":"World id from list_worlds"}, """ + Destination,
            ["instance_id", "world_id", "destination_directory"], false, false,
            (tools, input, _) => Task.FromResult(tools.BackupWorld(input))),
        new("get_operation", "Returns the state of a backup started since the launcher was opened.",
            """ "operation_id":{"type":"string","format":"uuid"} """, ["operation_id"], true, false,
            (tools, input, _) => Task.FromResult(tools.GetOperation(input)))
    ];

    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<Guid, Operation> _operations = new();
    private readonly ConcurrentDictionary<Guid, Task> _running = new();

    internal static bool Exists(string name) => All.Any(tool => tool.Name == name);

    internal static JsonArray Describe() => new(All.Select(tool => (JsonNode?)new JsonObject
    {
        ["name"] = tool.Name,
        ["description"] = tool.Description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = JsonNode.Parse("{" + tool.Properties + "}"),
            ["required"] = new JsonArray(tool.Required.Select(name => (JsonNode?)name).ToArray()),
            ["additionalProperties"] = false
        },
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = tool.ReadOnly,
            ["destructiveHint"] = false,
            ["openWorldHint"] = tool.OpenWorld
        }
    }).ToArray());

    /// <summary>Runs a tool. The action continues when the client disconnects and is cancelled only when the launcher closes.</summary>
    internal async Task<JsonObject> CallAsync(string name, JsonElement arguments)
    {
        if (services.Store.LoadError is { } error) throw error;
        if (!services.Store.IsLoaded)
        {
            throw new InstanceStorageException(InstanceStorageError.InstanceRegistryNotLoaded, "The builds are still loading.");
        }

        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[id] = completion.Task;
        try
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            return await All.First(tool => tool.Name == name).Run(this, arguments, _lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            _running.TryRemove(id, out _);
            completion.SetResult();
        }
    }

    internal string DescribeError(Exception exception) => exception switch
    {
        McpToolException => exception.Message,
        InstanceWorldException world => services.DescribeWorldFailure(world.Error),
        _ => services.Localize(InstallationResourceKeys.ErrorResourceKey(exception))
    };

    /// <summary>Cancels the running calls and backups and waits until they have stopped and removed their partial files.</summary>
    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        // A call that is ending can still have started a backup.
        while (!_running.IsEmpty) await Task.WhenAll(_running.Values).ConfigureAwait(false);
    }

    private JsonObject ListInstances() => new()
    {
        ["instances"] = Array(services.Store.List(), Summary)
    };

    private JsonObject Summary(GameInstance instance) => new()
    {
        ["id"] = instance.Id.ToString(),
        ["name"] = instance.Name,
        ["minecraft_version"] = instance.VersionID,
        ["loader"] = instance.ModLoader.Id(),
        ["loader_version"] = instance.EffectiveLoaderVersion,
        ["path"] = services.Store.GetInstanceDirectory(instance.Id),
        ["install_state"] = InstallState(instance),
        ["run_state"] = RunState(instance.Id)
    };

    private async Task<JsonObject> GetInstanceAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var instance = Instance(input);
        var result = Summary(instance);
        result["settings"] = await SettingsAsync(instance, cancellationToken).ConfigureAwait(false);
        result["install_progress"] = services.Installations.Progress.GetValueOrDefault(instance.Id) is { } progress
            ? progress.TotalBytes > 0 ? Math.Min(1, (double)progress.CompletedBytes / progress.TotalBytes) : 0
            : null;
        result["install_error"] = instance.State == InstanceInstallationState.Failed
            ? services.Localize(InstallationResourceKeys.ErrorResourceKey(instance.ErrorCode ?? ""))
            : null;
        result["run_error"] = services.Games.GetState(instance.Id) is { Phase: GameRunPhase.Failed, ErrorResourceKey: { } key } run
            ? string.Format(CultureInfo.InvariantCulture, services.Localize(key), run.ExitCode)
            : null;
        return result;
    }

    /// <summary>The values that a launch would use now, in the form the settings of the build show them.</summary>
    private async Task<JsonObject> SettingsAsync(GameInstance instance, CancellationToken cancellationToken)
    {
        var global = services.Settings.GetGameLaunchDefaults();
        var parameters = GameLaunchCoordinator.EffectiveParameters(instance, global);
        GameArchitecture? architecture = Enum.TryParse<GameArchitecture>(instance.Architecture, out var pinned) ? pinned : null;
        if (architecture is { } known)
        {
            parameters = parameters with { MaximumMemoryMiB = JavaMemoryPolicy.Current.Normalize(parameters.MaximumMemoryMiB, known) };
        }

        var (java, game) = await ArgumentsAsync(instance, parameters, architecture, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["argument_source"] = instance.ArgumentSource.ToString().ToLowerInvariant(),
            ["java_arguments"] = java,
            ["minecraft_arguments"] = game,
            ["maximum_memory_mib"] = parameters.MaximumMemoryMiB,
            ["fullscreen"] = parameters.Fullscreen,
            ["window_width"] = parameters.WindowWidth,
            ["window_height"] = parameters.WindowHeight,
            ["offline_mode"] = instance.OfflineMode,
            ["offline_username"] = instance.OfflineUsername,
            ["java_major_version"] = instance.JavaMajorVersion > 0 ? instance.JavaMajorVersion : null,
            ["java_executable"] = instance.ArgumentSource == LaunchArgumentSource.Global && !string.IsNullOrWhiteSpace(global.JavaPath)
                ? global.JavaPath
                : instance.JavaExecutable,
            ["legacy_texturepacks"] = instance.LegacyTexturepacks,
            ["architecture"] = instance.Architecture?.ToLowerInvariant()
        };
    }

    private async Task<(string? Java, string? Game)> ArgumentsAsync(GameInstance instance, InstanceParameters parameters,
        GameArchitecture? architecture, CancellationToken cancellationToken)
    {
        if (instance.ArgumentSource != LaunchArgumentSource.Custom && architecture is { } known)
        {
            try
            {
                var root = services.Store.GetInstanceDirectory(instance.Id);
                if (MojangClient.ReadInstalledManifest(root, instance) is { } manifest)
                {
                    MinecraftLaunchProfile? profile = null;
                    if (instance is { FabricConfiguration: { } fabric, FabricProfileSHA1: { } sha1 })
                    {
                        var installed = await FabricClient.ReadInstalledProfileAsync(root, instance.VersionID, fabric.LoaderVersion, sha1,
                            cancellationToken).ConfigureAwait(false);
                        profile = new MinecraftLaunchProfile(installed.MainClass, installed.InheritsFrom, installed.Id,
                            JvmArguments: installed.Arguments?.GetValueOrDefault("jvm"),
                            GameArguments: installed.Arguments?.GetValueOrDefault("game"));
                    }

                    if (instance.ModLoader.UsesLoaderProfile())
                        profile = await MinecraftInstaller.LoadLoaderProfileAsync(root, instance, cancellationToken).ConfigureAwait(false);

                    var templates = MinecraftLaunchPlan.ArgumentTemplates(manifest, instance.ArgumentSource, parameters, known, profile: profile);
                    return (LaunchArguments.Format(templates.Java), LaunchArguments.Format(templates.Minecraft));
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Arguments that cannot be resolved are returned as typed; the launch reports the error.
            }
        }

        return instance.ArgumentSource == LaunchArgumentSource.Mojang ? (null, null) : (parameters.JavaArguments, parameters.MinecraftArguments);
    }

    private async Task<JsonObject> ListContentAsync(JsonElement input, string property, InstanceContentTarget target,
        CancellationToken cancellationToken)
    {
        return new JsonObject { [property] = await ContentAsync(Instance(input).Id, target, cancellationToken).ConfigureAwait(false) };
    }

    private async Task<JsonArray> ContentAsync(Guid id, InstanceContentTarget target, CancellationToken cancellationToken)
    {
        IReadOnlyList<InstanceContentItem> items;
        try
        {
            items = await services.Content.ListAsync(id, target, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (InstanceContentController.IsRegistryCorruption(exception))
        {
            // As in the interface, a damaged registry hides only where the files came from.
            items = await services.Content.ListAsync(id, target, true, readOrigins: false, cancellationToken).ConfigureAwait(false);
        }

        return Array(items, item => ContentItem(item, target.Kind));
    }

    private static JsonObject ContentItem(InstanceContentItem item, ModrinthContentKind kind)
    {
        var (name, version) = kind == ModrinthContentKind.Mod ? ModMetadata(item.Path) : default;
        var result = new JsonObject
        {
            ["file_name"] = item.Name,
            ["name"] = name ?? (item.IsDirectory ? item.Name : Path.GetFileNameWithoutExtension(item.LogicalName)),
            ["enabled"] = item.Enabled,
            ["source"] = item.Source.ToString().ToLowerInvariant()
        };
        if (kind != ModrinthContentKind.Datapack) result["version"] = version ?? item.Origin?.VersionNumber;
        return result;
    }

    /// <summary>Name and version from fabric.mod.json; a file without readable metadata is still listed.</summary>
    private static (string? Name, string? Version) ModMetadata(string path)
    {
        try
        {
            using var archive = new ZipArchive(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            if (archive.GetEntry("fabric.mod.json") is not { Length: <= MaximumModMetadataBytes } entry) return default;
            // The declared length is untrusted: the buffer never grows, and a longer entry is ignored.
            var data = new byte[entry.Length + 1];
            using var stream = entry.Open();
            var length = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            if (length > entry.Length) return default;
            using var document = JsonDocument.Parse(data.AsMemory(0, length));
            return (Text(document.RootElement, "name"), Text(document.RootElement, "version"));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
            or UnauthorizedAccessException or NotSupportedException)
        {
            return default;
        }

        static string? Text(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private async Task<JsonObject> ListWorldsAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var instance = Instance(input);
        var worlds = new List<JsonNode?>();
        foreach (var world in await services.Worlds.ListAsync(instance.Id, cancellationToken).ConfigureAwait(false))
        {
            JsonArray? datapacks = null;
            try
            {
                datapacks = await ContentAsync(instance.Id, InstanceContentTarget.WorldDatapacks(world.Id), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // An unreadable datapack folder of one world must not hide the others.
            }

            worlds.Add(new JsonObject
            {
                ["id"] = world.Id,
                ["name"] = world.Name,
                ["game_mode"] = world.GameType switch
                {
                    0 => "survival",
                    1 => "creative",
                    2 => "adventure",
                    3 => "spectator",
                    _ => null
                },
                ["last_played"] = world.LastPlayed?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["size_bytes"] = world.Size,
                ["datapacks"] = datapacks
            });
        }

        return new JsonObject { ["worlds"] = new JsonArray(worlds.ToArray()) };
    }

    private async Task<JsonObject> LaunchAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var instance = Instance(input);
        // The same rules as the Play button; the launch itself takes the lease again.
        if (PlayAvailability.Evaluate(services.Store, services.Games, services.App, instance).ReasonKey is { } blocked)
        {
            throw new McpToolException(services.Localize(blocked));
        }

        try
        {
            await services.Games.LaunchAsync(instance.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new McpToolException(services.Localize(GameLaunchCoordinator.ResourceKey(exception)));
        }

        return new JsonObject { ["run_state"] = RunState(instance.Id) };
    }

    private async Task<JsonObject> ReadConsoleAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var instance = Instance(input);
        var offset = Integer(input, "offset", 0, long.MaxValue);
        var maximum = Integer(input, "max_bytes", GameConsoleReader.MinimumBytes, GameConsoleReader.MaximumBytes) ?? GameConsoleReader.DefaultBytes;
        var chunk = await Task.Run(() => GameConsoleReader.Read(services.Games.GetLaunchLogPath(instance.Id), offset, (int)maximum,
            services.CurrentAccessToken()), cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["text"] = chunk.Text,
            ["next_offset"] = chunk.NextOffset,
            ["total_bytes"] = chunk.TotalBytes,
            ["reset"] = chunk.Reset,
            ["run_state"] = RunState(instance.Id)
        };
    }

    private async Task<JsonObject> ListMinecraftVersionsAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var snapshots = Value(input, "include_snapshots") switch
        {
            null => false,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw new McpToolException("include_snapshots must be a boolean.")
        };
        var catalog = await services.Mojang.CatalogAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["versions"] = Array(catalog.Versions.Where(version => snapshots || version.Type != "snapshot"),
                version => new JsonObject { ["id"] = version.Id, ["type"] = version.Type })
        };
    }

    private async Task<JsonObject> ListLoadersAsync(JsonElement input, CancellationToken cancellationToken, string loaderId)
    {
        var game = RequiredText(input, "minecraft_version");
        if (ModLoaders.Parse(loaderId) is not { } family || family == InstanceModLoader.Vanilla)
            throw new McpToolException("Unknown mod loader.");
        var loaders = family == InstanceModLoader.Fabric
            ? await services.Fabric.GetLoaderVersionsAsync(game, cancellationToken).ConfigureAwait(false)
            : await LoaderCatalog.VersionsAsync(services.Mojang, family, game, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["loaders"] = Array(loaders, loader => new JsonObject { ["version"] = loader.Version, ["stable"] = loader.Stable })
        };
    }

    private async Task<JsonObject> CreateInstanceAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var name = RequiredText(input, "name");
        var minecraft = RequiredText(input, "minecraft_version");
        var loaderVersion = OptionalText(input, "loader_version");
        var family = ModLoaders.Parse(RequiredText(input, "loader")) ?? throw new McpToolException("Unknown loader.");
        if (family == InstanceModLoader.Vanilla && loaderVersion is not null)
            throw new McpToolException("Vanilla does not have a loader_version.");
        services.Store.ValidateName(name);

        var catalog = await services.Mojang.CatalogAsync(cancellationToken).ConfigureAwait(false);
        var version = catalog.Versions.FirstOrDefault(entry => entry.Id == minecraft)
            ?? throw new McpToolException("Unknown minecraft_version; use list_minecraft_versions.");
        var prepared = await services.Mojang.PrepareAsync(version, cancellationToken).ConfigureAwait(false);
        FabricConfiguration? configuration = null;
        if (family.UsesLoaderProfile())
        {
            var versions = await LoaderCatalog.VersionsAsync(services.Mojang, family, minecraft, cancellationToken).ConfigureAwait(false);
            loaderVersion ??= (versions.FirstOrDefault(entry => entry.Stable) ?? versions.FirstOrDefault())?.Version;
            if (!versions.Any(entry => entry.Version == loaderVersion))
                throw new McpToolException("This loader is unavailable for minecraft_version; use list_loaders.");
        }
        else if (family == InstanceModLoader.Fabric)
        {
            var preparation = await services.Fabric.PrepareAsync(version.Id, prepared.Manifest.Java.MajorVersion, cancellationToken).ConfigureAwait(false);
            var loader = loaderVersion is null
                ? preparation.Loaders.FirstOrDefault(item => item.Stable) ?? preparation.Loaders.FirstOrDefault()
                : preparation.Loaders.FirstOrDefault(item => item.Version == loaderVersion);
            if (loader is null)
            {
                throw new McpToolException("This Fabric Loader version is not available for minecraft_version; use list_fabric_loaders.");
            }

            _ = await services.Fabric.GetProfileAsync(version.Id, loader.Version, cancellationToken).ConfigureAwait(false);
            configuration = new FabricConfiguration(loader.Version, preparation.Api);
        }

        var created = await services.Installations.CreateAndEnqueueAsync(Draft(name, prepared) with
        {
            ModLoader = family,
            LoaderVersion = family.UsesLoaderProfile() ? loaderVersion : null,
            FabricConfiguration = configuration
        }, prepared, prepared.Manifest.LegacyTexturepacks).ConfigureAwait(false);
        return Created(created);
    }

    private async Task<JsonObject> SearchModpacksAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var query = Value(input, "query") is { ValueKind: JsonValueKind.String } value
            ? value.GetString()!
            : throw new McpToolException("query is required and must be a string.");
        var limit = Integer(input, "limit", 1, 100) ?? 20;
        var offset = Integer(input, "offset", 0, int.MaxValue) ?? 0;
        var page = await services.Modrinth.SearchModpacksAsync(query, null, ModrinthSort.Relevance, (int)offset, (int)limit, cancellationToken)
            .ConfigureAwait(false);
        return new JsonObject
        {
            ["modpacks"] = Array(page.Hits, project => new JsonObject
            {
                ["project_id"] = project.Id,
                ["title"] = project.Title,
                ["description"] = project.Description,
                ["author"] = project.Author,
                ["downloads"] = project.Downloads
            })
        };
    }

    private async Task<JsonObject> ListModpackVersionsAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var versions = await ModpackVersionsAsync(ModrinthId(input, "project_id"), cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["versions"] = Array(versions, version => new JsonObject
            {
                ["version_id"] = version.Id,
                ["name"] = version.VersionNumber,
                // The exact version is inside the archive when the project declares several.
                ["minecraft_version"] = version.GameVersions.Count == 1 ? version.GameVersions[0] : null,
                ["loader"] = version.Loaders.FirstOrDefault(id => id != "minecraft") ?? "vanilla"
            })
        };
    }

    private async Task<JsonObject> InstallModpackAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var projectId = ModrinthId(input, "project_id");
        var versionId = OptionalText(input, "version_id");
        var name = OptionalText(input, "name");
        if (name is not null) services.Store.ValidateName(name);

        var project = (await services.Modrinth.GetProjectsAsync([projectId], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Id == projectId && item.ProjectType == "modpack")
            ?? throw new McpToolException("Unknown project_id; use search_modpacks.");
        name ??= project.Title.Length > 60 ? project.Title[..60] : project.Title;
        services.Store.ValidateName(name);
        var version = (await ModpackVersionsAsync(projectId, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => versionId is null || item.Id == versionId)
            ?? throw new McpToolException("The modpack has no such version that can be installed; use list_modpack_versions.");

        var prepared = await services.Modpacks.PrepareAsync(project, version, null, cancellationToken).ConfigureAwait(false);
        var icon = await ModpackIconAsync(project, cancellationToken).ConfigureAwait(false);
        var draft = Draft(name, prepared.Minecraft);
        var loader = prepared.Plan.Manifest.LoaderVersion;
        var created = await services.Installations.CreateAndEnqueueModpackAsync(draft with
        {
            IconSymbol = icon is null ? draft.IconSymbol : "",
            IconData = icon,
            ModLoader = prepared.Plan.Manifest.ModLoader,
            LoaderVersion = prepared.Plan.Manifest.ModLoader.UsesLoaderProfile() ? loader : null,
            FabricConfiguration = prepared.Plan.Manifest.ModLoader == InstanceModLoader.Fabric ? new FabricConfiguration(loader!) : null
        }, prepared).ConfigureAwait(false);
        return Created(created);
    }

    private Task<IReadOnlyList<ModrinthVersion>> ModpackVersionsAsync(string projectId, CancellationToken cancellationToken) =>
        services.Modrinth.GetModpackVersionsAsync(projectId, null, cancellationToken);

    private async Task<byte[]?> ModpackIconAsync(ModrinthProject project, CancellationToken cancellationToken)
    {
        if (services.NormalizeIcon is not { } normalize) return null;
        try
        {
            return await services.Modpacks.DownloadIconAsync(project, cancellationToken).ConfigureAwait(false) is { } image
                ? await normalize(image).ConfigureAwait(false)
                : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Invalid or unavailable project artwork leaves the standard icon.
            return null;
        }
    }

    /// <summary>The initial values of the build creation page.</summary>
    private InstanceDraft Draft(string name, PreparedInstallation prepared)
    {
        var global = services.Settings.GetGameLaunchDefaults();
        return new InstanceDraft
        {
            Name = name,
            Parameters = new InstanceParameters
            {
                Fullscreen = global.Fullscreen,
                WindowWidth = global.WindowWidth,
                WindowHeight = global.WindowHeight,
                MaximumMemoryMiB = JavaMemoryPolicy.Current.InitialMiB(prepared.Architecture)
            },
            JavaMajorVersion = prepared.Manifest.Java.MajorVersion,
            LegacyTexturepacks = prepared.Manifest.LegacyTexturepacks
        };
    }

    private static JsonObject Created(GameInstance instance) => new()
    {
        ["instance_id"] = instance.Id.ToString(),
        ["install_state"] = InstallState(instance)
    };

    private JsonObject BackupInstance(JsonElement input)
    {
        var instance = Instance(input);
        var destination = DestinationDirectory(input);
        return StartBackup(token => services.Backups.CreateAsync(instance.Id, includeWorlds: true, destination, token));
    }

    private JsonObject BackupWorld(JsonElement input)
    {
        var instance = Instance(input);
        var world = RequiredText(input, "world_id");
        var destination = DestinationDirectory(input);
        _ = InstanceWorlds.WorldFolder(world, services.Store.GetInstanceDirectory(instance.Id));
        return StartBackup(token => services.WorldBackups.CreateAsync(instance.Id, world, destination, token));
    }

    private string DestinationDirectory(JsonElement input)
    {
        try
        {
            return BackupDestination.Validate(RequiredText(input, "destination_directory"), services.Store);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
            throw new McpToolException(exception.Message);
        }
    }

    private JsonObject StartBackup(Func<CancellationToken, Task<BackupResult>> create)
    {
        var id = Guid.NewGuid();
        _operations[id] = new Operation("running");
        // The task is registered before it can finish, so it always removes itself.
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[id] = RunAsync();
        registered.SetResult();
        return new JsonObject { ["operation_id"] = id.ToString() };

        async Task RunAsync()
        {
            await registered.Task.ConfigureAwait(false);
            try
            {
                var result = await create(_lifetime.Token).ConfigureAwait(false);
                _operations[id] = result.Failure is { } failure
                    ? new Operation("failed", Error: services.DescribeBackupFailure(failure))
                    : new Operation("succeeded", result.Path);
            }
            catch (Exception exception)
            {
                _operations[id] = new Operation("failed", Error: DescribeError(exception));
            }

            _running.TryRemove(id, out _);
        }
    }

    private JsonObject GetOperation(JsonElement input)
    {
        if (!Guid.TryParse(RequiredText(input, "operation_id"), out var id) || !_operations.TryGetValue(id, out var operation))
        {
            throw new McpToolException("Unknown operation_id. Operations are kept only until the launcher closes.");
        }

        return new JsonObject { ["status"] = operation.Status, ["path"] = operation.Path, ["error"] = operation.Error };
    }

    private GameInstance Instance(JsonElement input) =>
        Guid.TryParse(RequiredText(input, "instance_id"), out var id) && services.Store.List().FirstOrDefault(item => item.Id == id) is { } instance
            ? instance
            : throw new McpToolException("Unknown instance_id; use list_instances.");

    private static string InstallState(GameInstance instance) => instance.State.ToString().ToLowerInvariant();

    private string RunState(Guid id) => services.Games.GetState(id)?.Phase.ToString().ToLowerInvariant() ?? "idle";

    private static JsonArray Array<T>(IEnumerable<T> items, Func<T, JsonObject> convert) =>
        new(items.Select(item => (JsonNode?)convert(item)).ToArray());

    private static JsonElement? Value(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static string? OptionalText(JsonElement input, string name) => Value(input, name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } value when value.GetString() is { Length: > 0 } text => text,
        _ => throw new McpToolException($"{name} must be a non-empty string.")
    };

    private static string RequiredText(JsonElement input, string name) =>
        OptionalText(input, name) ?? throw new McpToolException($"{name} is required.");

    /// <summary>The id becomes a part of a request path, so only Modrinth's own alphabet is accepted.</summary>
    private static string ModrinthId(JsonElement input, string name) =>
        RequiredText(input, name) is var id && id.All(char.IsAsciiLetterOrDigit)
            ? id
            : throw new McpToolException($"{name} must be a Modrinth id.");

    private static long? Integer(JsonElement input, string name, long minimum, long maximum) => Value(input, name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var number) && number >= minimum && number <= maximum => number,
        _ => throw new McpToolException($"{name} must be an integer from {minimum} to {maximum}.")
    };
}
