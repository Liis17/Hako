using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using Hako.Core.Instances;
using Hako.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using static Hako.HakoStrings;

namespace Hako;

internal static class PackDialogs
{
    private static readonly PackClient Client = new();

    public static async Task ShareAsync(LauncherServices services, Guid id, bool online)
    {
        try
        {
            var session = services.App.HakoSession;
            if (online && session == null)
            {
                await HakoDialogs.ShowErrorAsync(Get("PackLogin"));
                return;
            }
            var exporter = new PackExporter(services.Store, services.Content, services.Modrinth);
            var export = await RunAsync("PackPreparing", (_, ct) =>
                exporter.PreviewAsync(id, services.Settings.GetGameLaunchDefaults(), ct));
            if (export == null) return;

            var selected = export.Preview.Manifest.Profile.Extras.ToHashSet();
            var visible = selected.ToList();
            while (true)
            {
                var panel = await PreviewAsync(export.Preview);
                panel.Children.Add(Heading(Get("PackExtras")));
                foreach (var path in visible)
                {
                    var check = new CheckBox { Content = path, IsChecked = selected.Contains(path) };
                    check.Click += (_, _) =>
                    {
                        if (check.IsChecked == true) selected.Add(path);
                        else selected.Remove(path);
                    };
                    panel.Children.Add(check);
                }
                panel.Children.Add(Note(Get(online ? "PackVisibility" : "PackPrivacy")));
                var dialog = Dialog("PackShare", panel, "PackCreate");
                dialog.SecondaryButtonText = Get("ContentCatalogAdd");
                var answer = await HakoDialogs.ShowAsync(dialog);
                if (answer == ContentDialogResult.Primary) break;
                if (answer != ContentDialogResult.Secondary) return;

                var choices = export.Choices.Select(p => new CheckBox { Content = p, IsChecked = selected.Contains(p) }).ToArray();
                var picker = new StackPanel();
                foreach (var choice in choices) picker.Children.Add(choice);
                if (choices.Length == 0) picker.Children.Add(Note(Get("PackNoFiles")));
                if (await HakoDialogs.ShowAsync(Dialog("PackExtras", picker, "ContentCatalogAdd")) == ContentDialogResult.Primary)
                {
                    selected = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Content).ToHashSet();
                    visible = visible.Union(selected).ToList();
                }
            }

            var result = await RunAsync(online ? "PackPublishing" : "PackCreating", async (bar, ct) =>
            {
                var zip = await exporter.CreateAsync(export, selected.ToArray(),
                    new Progress<double>(p => SetProgress(bar, online ? p * 0.5 : p)), ct);
                if (!online) return zip;
                if (services.App.HakoSession != session) throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
                return await Client.PublishAsync(zip, session!.Token,
                    new Progress<double>(p => SetProgress(bar, 0.5 + p * 0.5)), ct);
            });
            if (result == null) return;
            if (!online)
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{result}\"", UseShellExecute = true });
                return;
            }
            var code = new StackPanel { Spacing = 12 };
            code.Children.Add(new TextBlock { Text = result, FontSize = 26, IsTextSelectionEnabled = true });
            code.Children.Add(Note(Get("PackCodeHint")));
            var receipt = Dialog("PackCode", code, "PackCopy");
            receipt.CloseButtonText = Get("CloseButton");
            if (await HakoDialogs.ShowAsync(receipt) == ContentDialogResult.Primary)
            {
                var data = new DataPackage();
                data.SetText(result);
                Clipboard.SetContent(data);
            }
        }
        catch (Exception e) { await ErrorAsync(e); }
    }

    public static async Task<RestoreNavigation?> ByIdAsync(LauncherServices services)
    {
        string? download = null;
        try
        {
            var input = new TextBox { PlaceholderText = "aaaa-bbbb-cccc", MaxLength = 16 };
            var prompt = Dialog("PackCode", input, "PackFind");
            prompt.IsPrimaryButtonEnabled = false;
            input.TextChanged += (_, _) =>
            {
                try { PackClient.Normalize(input.Text); prompt.IsPrimaryButtonEnabled = true; }
                catch (FormatException) { prompt.IsPrimaryButtonEnabled = false; }
            };
            if (await HakoDialogs.ShowAsync(prompt) != ContentDialogResult.Primary) return null;
            var id = PackClient.Normalize(input.Text);
            var info = await RunAsync("PackPreparing", (_, ct) => Client.GetInfoAsync(id, ct));
            if (info == null) return null;
            var size = WorldResourceKeys.FormatSize(info.SizeBytes, CultureInfo.CurrentCulture, Get);
            if (await HakoDialogs.ConfirmAsync(info.Name, $"Minecraft {info.MinecraftVersion} · {info.Loader}\n{size}",
                Get("PackDownload"), Get("CancelButton")) != ContentDialogResult.Primary) return null;
            download = await RunAsync("PackDownloading", (bar, ct) => Client.DownloadAsync(id, info,
                new Progress<double>(p => SetProgress(bar, p)), ct), cancelledPath => File.Delete(cancelledPath));
            return download == null ? null : await FromFileAsync(services, download, info.Sha256);
        }
        catch (Exception e) { await ErrorAsync(e); return null; }
        finally
        {
            if (download != null)
            {
                try { File.Delete(download); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Debug.WriteLine(e.Message); }
            }
        }
    }

    public static async Task<RestoreNavigation?> FromFileAsync(LauncherServices services, string path, string? expectedHash = null)
    {
        try
        {
            var pack = await RunAsync("PackPreparing", (_, ct) => services.Modpacks.InspectSharedAsync(path, ct));
            if (pack == null) return null;
            if (expectedHash != null && !expectedHash.Equals(pack.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var manifest = pack.Preview.Manifest;
            var name = manifest.Name;
            while (true)
            {
                var panel = await PreviewAsync(pack.Preview);
                if (pack.Preview.WarnsAboutMemory(JavaMemoryPolicy.Current.PhysicalBytes))
                    panel.Children.Insert(1, Warning(Get("PackMemoryWarning")));
                panel.Children.Insert(1, Warning(Get("PackTrust")));
                var input = new TextBox { Text = name, Header = Get("PackName") };
                panel.Children.Insert(1, input);
                if (await NameErrorAsync(services, name) is { } error)
                    panel.Children.Insert(2, Warning(error));
                if (manifest.Profile.Extras.Length > 0)
                {
                    panel.Children.Add(Heading(Get("PackExtras")));
                    foreach (var file in manifest.Profile.Extras) panel.Children.Add(Note(file));
                }
                var dialog = Dialog("PackImport", panel, "PackInstall");
                dialog.DefaultButton = ContentDialogButton.None;
                if (await HakoDialogs.ShowAsync(dialog) != ContentDialogResult.Primary) return null;
                name = input.Text.Trim();
                if (await NameErrorAsync(services, name) != null) continue;
                var instance = await RunAsync("PackPreparing", (_, ct) =>
                    services.Modpacks.QueueSharedAsync(pack, name, services.Store, services.Installations, ct));
                return instance == null ? null : new RestoreNavigation(instance.Id, InstanceProfileSection.Settings);
            }
        }
        catch (Exception e) { await ErrorAsync(e); return null; }
    }

    private static Task<string?> NameErrorAsync(LauncherServices services, string name) => Task.Run(() =>
    {
        try { services.Store.ValidateName(name); return null; }
        catch (InstanceStorageException e) when (e.Error is InstanceStorageError.BuildFolderExists or InstanceStorageError.DuplicateBuildName)
        {
            return Get("PackRename");
        }
        catch (InstanceStorageException e) { return Get(e.Error.ResourceKey()); }
    });

    private static async Task<StackPanel> PreviewAsync(PackPreview preview)
    {
        var manifest = preview.Manifest;
        var panel = new StackPanel { Spacing = 6 };
        var header = new Grid { ColumnSpacing = 14 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new InstanceIconView { Width = 56, Height = 56, Symbol = manifest.Profile.Symbol,
            Picture = await InstanceIconSource.CreateAsync(preview.Icons.GetValueOrDefault("icon.png")) };
        header.Children.Add(icon);
        var details = new StackPanel { Spacing = 2 };
        Grid.SetColumn(details, 1);
        details.Children.Add(new TextBlock { Text = manifest.Name, FontSize = 18, TextWrapping = TextWrapping.Wrap });
        details.Children.Add(Note($"Minecraft {manifest.MinecraftVersion} · {ModLoaders.Parse(manifest.Loader)} {manifest.Profile.LoaderVersion}"));
        details.Children.Add(Note(string.Format(Get("PackMemory"), manifest.Profile.MemoryMiB)));
        header.Children.Add(details);
        panel.Children.Add(header);
        foreach (var mods in new[] { true, false })
        {
            var files = manifest.Items.Where(x => x.Path.StartsWith("mods/", StringComparison.Ordinal) == mods)
                .OrderBy(x => x.Name).ToList();
            var label = Get(mods ? "InstanceSectionMods" : "InstanceSectionResourcePacks");
            panel.Children.Add(Heading($"{label} · {files.Count}"));
            foreach (var file in files)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                var source = file.Icon == null ? null : await InstanceIconSource.CreateAsync(preview.Icons[file.Icon]);
                if (source != null) row.Children.Add(new Image { Source = source, Width = 30, Height = 30 });
                else row.Children.Add(new FontIcon { Glyph = mods ? "\uE74C" : "\uEB9F", Width = 30, FontSize = 18 });
                var text = new StackPanel();
                Grid.SetColumn(text, 1);
                text.Children.Add(new TextBlock { Text = file.Name, TextWrapping = TextWrapping.Wrap });
                var origin = file.ProjectId == null ? Get("PackIncluded") : "Modrinth · " + Path.GetFileName(file.Path);
                text.Children.Add(Note(file.Enabled ? origin : origin + " · " + Get("PackDisabled")));
                row.Children.Add(text);
                panel.Children.Add(row);
            }
        }
        return panel;
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, 10, 0, 2) };

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["SecondaryTextStyle"] };

    private static TextBlock Warning(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["CautionTextStyle"] };

    private static ContentDialog Dialog(string title, UIElement content, string primary) => new()
    {
        Title = Get(title), PrimaryButtonText = Get(primary), CloseButtonText = Get("CancelButton"),
        Content = new ScrollViewer { Content = content, MaxHeight = 430, Padding = new Thickness(0, 0, 16, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        DefaultButton = ContentDialogButton.Primary
    };

    private static void SetProgress(ProgressBar bar, double fraction)
    {
        bar.IsIndeterminate = false;
        bar.Value = fraction;
    }

    private static async Task<T?> RunAsync<T>(string title, Func<ProgressBar, CancellationToken, Task<T>> run,
        Action<T>? cancelled = null) where T : class
    {
        var bar = new ProgressBar { IsIndeterminate = true, Maximum = 1, Margin = new Thickness(0, 12, 0, 12) };
        var dialog = new ContentDialog { Title = Get(title), Content = bar, CloseButtonText = Get("CancelButton") };
        var result = await HakoDialogs.ShowProgressAsync(dialog, ct => run(bar, ct));
        // If cancellation raced the registry commit, navigate to the build that was actually queued.
        if (!result.Cancelled || result.Value is GameInstance) return result.Value;
        if (result.Value != null) cancelled?.Invoke(result.Value);
        return null;
    }

    private static Task ErrorAsync(Exception e) => HakoDialogs.ShowErrorAsync(e is MissingPackVersionException missing
        ? string.Format(Get("PackVersionMissing"), missing.FileName)
        : Get(e switch
    {
        ShareFolderOccupiedException => "PackFolderOccupied",
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType } => "ModpackErrorInvalid",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "PackLogin",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "PackMissing",
        HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge } => "PackTooLarge",
        HttpRequestException or TaskCanceledException => "PackNetwork",
        InstanceStorageException storage => storage.Error.ResourceKey(),
        ModpackException or InvalidDataException or System.Text.Json.JsonException => "ModpackErrorInvalid",
        _ => "PackFailed"
    }));
}
