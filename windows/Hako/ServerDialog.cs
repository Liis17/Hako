using System.Collections.Generic;
using System.Linq;
using Hako.Core.Instances;
using Hako.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using static Hako.HakoStrings;

namespace Hako;

internal static class ServerDialog
{
    public static async Task ShowAsync(LauncherServices services, GameInstance instance)
    {
        if (App.MainWindowId is not { } window) return;
        using var http = services.PreviewModrinthHttpClient == null
            ? new HttpClient { Timeout = TimeSpan.FromMinutes(5) }
            : PreviewBuildsFixture.CreateContentHttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd(ModrinthClient.UserAgent);
        var root = await Task.Run(() => services.Store.GetInstanceDirectory(instance.Id));
        var export = new ServerExport(instance, root, http);
        var vanilla = instance.ModLoader == InstanceModLoader.Vanilla;
        var engines = new List<(ServerEngine Engine, ServerFile? File)> { (ServerEngine.Mojang, null) };
        var loading = new ContentDialog
        {
            Title = Get("ServerPrepare"), Content = new ProgressBar { IsIndeterminate = true },
            CloseButtonText = Get("CancelButton")
        };
        var prepared = await HakoDialogs.ShowProgressAsync(loading, token => Task.Run(async () =>
        {
            if (vanilla)
            {
                var paper = export.AlternativeAsync(ServerEngine.Paper, token);
                var purpur = export.AlternativeAsync(ServerEngine.Purpur, token);
                if (await paper is { } first) engines.Add((ServerEngine.Paper, first));
                if (await purpur is { } second) engines.Add((ServerEngine.Purpur, second));
            }
            return await export.ModsAsync(services.Content, services.Modrinth, token);
        }, token));
        if (prepared.Cancelled || prepared.Value == null) return;

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Label($"Minecraft {instance.VersionID}  ·  {InstanceText.LoaderTitle(instance)}"));
        var preview = new Image { Width = 64, Height = 64, Visibility = Visibility.Collapsed };
        var pick = new Button { Content = Get("ServerIcon") };
        var error = Label("");
        error.Visibility = Visibility.Collapsed;
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { preview, pick } });
        panel.Children.Add(error);
        byte[]? icon = null;
        var description = new TextBox { Header = Get("ServerDescription"), Text = instance.Name, MaxLength = 256 };
        panel.Children.Add(description);
        var target = Choice("ServerPlatform", ["Windows · x64", "Linux · x64", "Linux · ARM64", "macOS · Apple Silicon", "macOS · Intel", "Docker Compose"]);
        var engine = Choice("ServerEngine", engines.Select(e => e.Engine.ToString()).ToArray());
        engine.Visibility = vanilla ? Visibility.Visible : Visibility.Collapsed;
        var hint = Label("");
        panel.Children.Add(hint);
        var memory = Number("ServerMemory", 512, 1048576, Math.Clamp(instance.Parameters.MaximumMemoryMiB, 512, 1048576), 512);
        var port = Number("ServerPort", 1, 65535, 25565);
        var players = Number("ServerPlayers", 1, 10000, 20);
        string[] modes = ["survival", "creative", "adventure", "spectator"];
        string[] levels = ["peaceful", "easy", "normal", "hard"];
        var mode = Choice("ServerMode", modes.Select(m => Get("Server_" + m)).ToArray());
        var difficulty = Choice("ServerDifficulty", levels.Select(m => Get("Server_" + m)).ToArray());
        difficulty.SelectedIndex = 2;
        var view = Number("ServerView", 2, 32, 10);
        var simulation = Number("ServerSimulation", 2, 32, 10);
        var pvp = Check("ServerPvp", true);
        var login = Choice("ServerLogin", [Get("ServerNone"), Get("ServerOriginal"), "Cubicle"]);
        login.SelectedIndex = (int)ServerLogin.Original;
        var loginHint = Label(Get("ServerOriginalHint"));
        panel.Children.Add(loginHint);
        login.SelectionChanged += (_, _) => loginHint.Text = Get((ServerLogin)login.SelectedIndex switch
        {
            ServerLogin.None => "ServerNoneHint",
            ServerLogin.Cubicle => "ServerCubicleHint",
            _ => "ServerOriginalHint"
        });
        var whitelist = Check("ServerWhitelist");
        var hardcore = Check("ServerHardcore");
        var commands = Check("ServerCommands");
        var config = Check("ServerConfig");
        config.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
        var mods = new List<(ServerMod Mod, CheckBox Box)>();
        if (!vanilla)
        {
            panel.Children.Add(FieldHeader.Create(Get("ServerMods")));
            if (prepared.Value.Count == 0) panel.Children.Add(Label(Get("ServerNoMods")));
            foreach (var group in prepared.Value.GroupBy(m => m.Confirmed))
            {
                if (!group.Key) panel.Children.Add(Label(Get("ServerUnknown")));
                foreach (var mod in group)
                {
                    var box = new CheckBox { Content = Label(Path.GetFileName(mod.Path)), IsChecked = mod.Confirmed };
                    mods.Add((mod, box));
                    panel.Children.Add(box);
                }
            }
        }
        panel.Children.Add(new HyperlinkButton { Content = "Minecraft EULA", NavigateUri = new Uri("https://aka.ms/MinecraftEULA") });
        var eula = Check("ServerEula");
        panel.Children.Add(Label(Get("ServerEulaHint")));
        var dialog = new ContentDialog
        {
            Title = Get("ServerCreate"), PrimaryButtonText = Get("ServerChooseFolder"), CloseButtonText = Get("CancelButton"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 480, HorizontalScrollMode = ScrollMode.Disabled }
        };
        pick.Click += async (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = pick.IsEnabled = false;
            try
            {
                var picker = new FileOpenPicker(window) { FileTypeFilter = { ".png", ".jpg", ".jpeg" } };
                if (await picker.PickSingleFileAsync() is not { } file) return;
                var data = await InstanceIconImage.NormalizeAsync(file.Path, 64);
                preview.Source = await InstanceIconSource.CreateAsync(data);
                icon = data;
                preview.Visibility = Visibility.Visible;
                error.Visibility = Visibility.Collapsed;
            }
            catch
            {
                error.Text = Get("ServerIconError");
                error.Visibility = Visibility.Visible;
            }
            finally { dialog.IsPrimaryButtonEnabled = pick.IsEnabled = true; }
        };

        ServerSettings Read() => new((ServerTarget)target.SelectedIndex, engines[engine.SelectedIndex].Engine, description.Text,
            (int)memory.Value, (int)port.Value, (int)players.Value, (int)view.Value, (int)simulation.Value,
            modes[mode.SelectedIndex], levels[difficulty.SelectedIndex], pvp.IsChecked == true, (ServerLogin)login.SelectedIndex,
            whitelist.IsChecked == true, hardcore.IsChecked == true, commands.IsChecked == true, eula.IsChecked == true);

        void UpdateHint()
        {
            var settings = Read();
            hint.Text = $"Java {settings.Java(instance)} · " + Get(settings.Target == ServerTarget.Docker ? "ServerDocker" : "ServerLocal");
        }
        target.SelectionChanged += (_, _) => UpdateHint();
        engine.SelectionChanged += (_, _) => UpdateHint();
        UpdateHint();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            foreach (var number in new[] { memory, port, players, view, simulation })
                if (!double.IsInteger(number.Value))
                {
                    args.Cancel = true;
                    number.Focus(FocusState.Programmatic);
                    return;
                }
        };
        if (await HakoDialogs.ShowAsync(dialog) != ContentDialogResult.Primary) return;
        var options = Read();
        var file = engines[engine.SelectedIndex].File;
        var selected = mods.Where(m => m.Box.IsChecked == true).Select(m => m.Mod).ToArray();
        var copyConfig = config.IsChecked == true;
        var folder = await new FolderPicker(window).PickSingleFolderAsync();
        if (folder == null) return;
        var parent = folder.Path;
        var destination = Path.Combine(parent, "Server-" + instance.VersionID);
        if (await Task.Run(() => Directory.Exists(destination) || File.Exists(destination)))
        {
            await HakoDialogs.ShowErrorAsync(Get("ServerExists") + "\n" + destination);
            return;
        }
        var step = Label(Get("ServerCore"));
        var bar = new ProgressBar { Maximum = 100 };
        var progress = new Progress<(string Step, double Value)>(p =>
        {
            step.Text = Get(p.Step);
            bar.Value = p.Value;
        });
        var creating = new ContentDialog
        {
            Title = Get("ServerCreating"), CloseButtonText = Get("CancelButton"),
            Content = new StackPanel { Spacing = 12, Children = { step, bar } }
        };
        var result = await HakoDialogs.ShowProgressAsync(creating, token => Task.Run(() =>
            export.CreateAsync(parent, options, file, selected, icon, copyConfig, progress, token), token));
        if (result.Value == null) return;
        var command = options.Target switch
        {
            ServerTarget.Windows => "start.cmd",
            ServerTarget.Docker => "docker compose up",
            _ => "sh start.sh"
        };
        await HakoDialogs.ShowAsync(new ContentDialog
        {
            Title = Get("ServerDone"), CloseButtonText = Get("CloseButton"),
            Content = new TextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                Text = $"{result.Value}\n\n{command}" + (options.AcceptEula ? "" : "\n\n" + Get("ServerEulaHint")) }
        });

        ComboBox Choice(string key, string[] values)
        {
            var box = new ComboBox { Header = Get(key), ItemsSource = values, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            panel.Children.Add(box);
            return box;
        }

        NumberBox Number(string key, int min, int max, int value, int increment = 1)
        {
            var box = new NumberBox { Header = Get(key), Minimum = min, Maximum = max, Value = value,
                SmallChange = increment, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            panel.Children.Add(box);
            return box;
        }

        CheckBox Check(string key, bool value = false)
        {
            var box = new CheckBox { Content = Label(Get(key)), IsChecked = value };
            panel.Children.Add(box);
            return box;
        }
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
