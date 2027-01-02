using System.Text;
using System.Text.RegularExpressions;
using Hako.Core.Instances;

namespace Hako.Core.Minecraft;

internal enum ServerTarget { Windows, Linux, LinuxArm, Mac, MacIntel, Docker }
internal enum ServerLogin { None, Original, Cubicle }
internal enum ServerEngine { Mojang, Paper, Purpur }

internal sealed record ServerSettings(ServerTarget Target, ServerEngine Engine, string Motd, int Memory,
    int Port, int Players, int ViewDistance, int SimulationDistance, string Mode, string Difficulty,
    bool Pvp, ServerLogin Login, bool Whitelist, bool Hardcore, bool CommandBlocks, bool AcceptEula)
{
    internal string Properties()
    {
        if (Memory is < 512 or > 1048576 || Port is < 1 or > 65535 || Players is < 1 or > 10000
            || ViewDistance is < 2 or > 32 || SimulationDistance is < 2 or > 32
            || Mode is not ("survival" or "creative" or "adventure" or "spectator")
            || Difficulty is not ("peaceful" or "easy" or "normal" or "hard"))
            throw new ArgumentException();

        // ISO-8859-1 Properties.load also needs escaping for surrogate pairs and line breaks.
        var description = new StringBuilder();
        foreach (var c in Motd)
            if (c is < ' ' or > '~' or '\\' || c == ' ' && description.Length == 0)
                description.Append($"\\u{(int)c:x4}");
            else description.Append(c);

        return $"""
            motd={description}
            server-port={Port}
            max-players={Players}
            view-distance={ViewDistance}
            simulation-distance={SimulationDistance}
            gamemode={Mode}
            difficulty={Difficulty}
            pvp={Flag(Pvp)}
            online-mode={Flag(Login != ServerLogin.None)}
            white-list={Flag(Whitelist)}
            hardcore={Flag(Hardcore)}
            enable-command-block={Flag(CommandBlocks)}

            """;

        static string Flag(bool value) => value ? "true" : "false";
    }

    internal static void ValidateVersion(GameInstance instance)
    {
        if (!Regex.IsMatch(instance.VersionID, @"^[a-zA-Z0-9][a-zA-Z0-9_.+-]{0,79}\z")
            || instance.ModLoader != InstanceModLoader.Vanilla
                && !Regex.IsMatch(instance.EffectiveLoaderVersion ?? "", @"^[a-zA-Z0-9][a-zA-Z0-9_.+-]{0,79}\z"))
            throw new InvalidDataException();
        if (instance.ModLoader.UsesLoaderProfile())
            LoaderCatalog.Validate(instance.ModLoader, instance.VersionID, instance.EffectiveLoaderVersion);
    }

    internal int Java(GameInstance instance)
    {
        var major = instance.JavaMajorVersion;
        if (major < 8) throw new InvalidDataException();
        if (Engine != ServerEngine.Mojang && Version.TryParse(instance.VersionID, out var game))
            major = Math.Max(major, game >= new Version(1, 20) ? 21 : game >= new Version(1, 17) ? 17 : 8);
        return major == 16 ? 17 : major;
    }

    internal (string Name, string Text) Launcher(GameInstance instance)
    {
        ValidateVersion(instance);
        var windows = Target == ServerTarget.Windows;
        var docker = Target == ServerTarget.Docker;
        var java = Target switch
        {
            ServerTarget.Windows => @".\java\bin\java.exe",
            ServerTarget.Mac or ServerTarget.MacIntel => "./java/Contents/Home/bin/java",
            ServerTarget.Linux or ServerTarget.LinuxArm => "./java/bin/java",
            _ => "java"
        };
        var script = new StringBuilder();
        if (windows) script.Append("@echo off\ncd /d \"%~dp0\" || exit /b 1\n");
        else if (!docker)
            script.Append("#!/bin/sh\nset -eu\ncd \"$(dirname \"$0\")\"\n")
                .Append("if [ -f java.tar.gz ]; then\n  mkdir -p java\n  tar -xzf java.tar.gz -C java --strip-components=1\n  rm java.tar.gz\nfi\n");

        var version = instance.EffectiveLoaderVersion;
        var args = "-jar server.jar";
        string? install = null;
        switch (instance.ModLoader)
        {
            case InstanceModLoader.Fabric:
                args = "-jar fabric-server-launch.jar";
                break;
            case InstanceModLoader.Quilt:
                install = $"install server {instance.VersionID} {version} --install-dir=.";
                args = "-jar quilt-server-launch.jar";
                break;
            case InstanceModLoader.Forge:
            case InstanceModLoader.NeoForge:
                var path = instance.ModLoader == InstanceModLoader.Forge
                    ? $"net/minecraftforge/forge/{instance.VersionID}-{version}"
                    : $"net/neoforged/neoforge/{version}";
                install = "--installServer";
                args = $"@libraries/{path}/{(windows ? "win" : "unix")}_args.txt";
                break;
        }

        if (install != null)
        {
            if (windows)
                script.Append($"if not exist .installed (\n  {java} -jar installer.jar {install} || exit /b 1\n  type nul > .installed\n)\n");
            else
                script.Append($"if [ ! -f .installed ]; then\n  {java} -jar installer.jar {install}\n  touch .installed\nfi\n");
        }
        if (Login == ServerLogin.Cubicle)
            args = "-javaagent:authlib-injector.jar=https://api.cubicle.fooxboy.net/identity/yggdrasil " + args;
        if (!windows) script.Append("exec ");
        script.Append($"{java} -Xmx{Memory}M {args} nogui\n");
        var text = script.ToString();
        if (!docker) return windows ? ("start.cmd", text.ReplaceLineEndings("\r\n")) : ("start.sh", text);
        return ("compose.yaml", $"""
            services:
              minecraft:
                image: eclipse-temurin:{Java(instance)}-jre
                working_dir: /server
                stdin_open: true
                tty: true
                ports:
                  - "{Port}:{Port}/tcp"
                volumes:
                  - ./data:/server
                entrypoint: ["/bin/sh", "-ec"]
                command:
                  - |
                    {text.TrimEnd().Replace("\n", "\n        ")}

            """);
    }
}
