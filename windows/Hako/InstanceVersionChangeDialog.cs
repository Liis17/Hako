using System.Collections.Generic;
using System.Linq;
using Hako.Core.Instances;
using Hako.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Hako;

internal sealed record VersionChangeSelection(PreparedInstallation Minecraft, string? LoaderVersion, bool Downgrade);

internal enum VersionChangeDecision
{
    Cancel,
    Apply,
    RemoveIncompatible,
    DisableIncompatible
}

/// <summary>
/// Picks another Minecraft and loader version for a build, then shows the compatibility plan and lets the user
/// cancel, remove incompatible content or keep it disabled.
/// </summary>
internal static class InstanceVersionChangeDialog
{
    public static async Task<VersionChangeSelection?> PickAsync(LauncherServices services, GameInstance instance)
    {
        var hasLoader = instance.ModLoader != InstanceModLoader.Vanilla;
        var pinned = Enum.TryParse<GameArchitecture>(instance.Architecture, out var architecture) ? architecture : (GameArchitecture?)null;
        var lifetime = new CancellationTokenSource();
        CancellationTokenSource? check = null;
        MojangCatalog? catalog = null;
        PreparedInstallation? prepared = null;
        VersionChangeSelection? selection = null;
        var updating = false;

        var versionBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        var snapshots = new CheckBox { Content = HakoStrings.Get("VersionChangeShowSnapshots") };
        var loaderBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Secondary() };
        var progress = new ProgressRing { Width = 16, Height = 16, IsActive = true };
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { progress, status } };
        var content = new StackPanel { Spacing = 10, MinWidth = 420 };
        content.Children.Add(new TextBlock
        {
            Text = string.Format(HakoStrings.Get("VersionChangeCurrent"), InstanceText.Details(instance)),
            Foreground = Secondary(),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock { Text = HakoStrings.Get("VersionChangeGameVersion"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        content.Children.Add(versionBox);
        content.Children.Add(snapshots);
        if (hasLoader)
        {
            content.Children.Add(new TextBlock { Text = HakoStrings.Get("VersionChangeLoaderVersion"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            content.Children.Add(loaderBox);
        }
        content.Children.Add(statusRow);

        var dialog = new ContentDialog
        {
            Title = HakoStrings.Get("VersionChangeTitle"),
            Content = content,
            PrimaryButtonText = HakoStrings.Get("VersionChangeCheckButton"),
            CloseButtonText = HakoStrings.Get("CancelButton"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        void SetStatus(string text, bool busy)
        {
            status.Text = text;
            progress.IsActive = busy;
            progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            statusRow.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        string? SelectedLoader() => (loaderBox.SelectedItem as ComboBoxItem)?.Tag as string;

        void UpdatePrimary()
        {
            var loader = SelectedLoader();
            dialog.IsPrimaryButtonEnabled = prepared is not null
                && (!hasLoader || loader is not null)
                && (prepared.Version.Id != instance.VersionID || hasLoader && loader != instance.EffectiveLoaderVersion);
        }

        void FillVersions()
        {
            if (catalog is null) return;
            var selectedId = (versionBox.SelectedItem as string) ?? instance.VersionID;
            var visible = catalog.Versions
                .Where(version => version.Type == "release" || snapshots.IsChecked == true && version.Type == "snapshot"
                    || version.Id == instance.VersionID)
                .Select(version => version.Id).ToList();
            updating = true;
            versionBox.ItemsSource = visible;
            versionBox.SelectedItem = visible.Contains(selectedId) ? selectedId : visible.FirstOrDefault();
            updating = false;
            versionBox.IsEnabled = true;
            _ = PrepareAsync();
        }

        async Task PrepareAsync()
        {
            check?.Cancel();
            var token = (check = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)).Token;
            prepared = null;
            loaderBox.ItemsSource = null;
            loaderBox.IsEnabled = false;
            UpdatePrimary();
            if (catalog?.Versions.FirstOrDefault(version => version.Id == versionBox.SelectedItem as string) is not { } entry) return;
            SetStatus(HakoStrings.Get("VersionChangePreparing"), busy: true);
            try
            {
                var candidate = pinned is { } value
                    ? await services.Mojang.PrepareAsync(entry, value, token)
                    : await services.Mojang.PrepareAsync(entry, token);
                if (hasLoader)
                {
                    var java = candidate.Manifest.Java.MajorVersion;
                    var loaders = instance.ModLoader.UsesLoaderProfile()
                        ? await LoaderCatalog.VersionsAsync(services.Mojang, instance.ModLoader, entry.Id, token)
                        : instance.FabricConfiguration?.Api is not null
                        ? (await services.Fabric.PrepareAsync(entry.Id, java, token)).Loaders
                        : await services.Fabric.GetLoaderVersionsAsync(entry.Id, token);
                    if (token.IsCancellationRequested) return;
                    var current = instance.EffectiveLoaderVersion;
                    var items = loaders.Select(loader => new ComboBoxItem
                    {
                        Content = loader.Version + (loader.Stable ? HakoStrings.Get("CreationFabricLoaderStable") : ""),
                        Tag = loader.Version
                    }).ToList();
                    loaderBox.ItemsSource = items;
                    loaderBox.SelectedItem = items.FirstOrDefault(item => (string)item.Tag == current)
                        ?? items.FirstOrDefault(item => loaders.First(loader => loader.Version == (string)item.Tag).Stable)
                        ?? items.FirstOrDefault();
                    loaderBox.IsEnabled = items.Count > 0;
                    if (items.Count == 0) throw new MojangException(MojangError.LoaderUnavailable, "No compatible loader for this version.");
                }

                if (token.IsCancellationRequested) return;
                prepared = candidate;
                SetStatus("", busy: false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                SetStatus(InstanceText.Error(exception), busy: false);
            }

            UpdatePrimary();
        }

        versionBox.SelectionChanged += (_, _) => { if (!updating) _ = PrepareAsync(); };
        loaderBox.SelectionChanged += (_, _) => UpdatePrimary();
        snapshots.Checked += (_, _) => FillVersions();
        snapshots.Unchecked += (_, _) => FillVersions();
        dialog.PrimaryButtonClick += (_, _) =>
        {
            if (prepared is null || catalog is null) return;
            var current = catalog.Versions.FirstOrDefault(version => version.Id == instance.VersionID);
            var target = catalog.Versions.FirstOrDefault(version => version.Id == prepared.Version.Id);
            var downgrade = string.CompareOrdinal(target?.ReleaseTime, current?.ReleaseTime) < 0 && current?.ReleaseTime is not null;
            selection = new VersionChangeSelection(prepared, hasLoader ? SelectedLoader() : null, downgrade);
        };
        dialog.Opened += async (_, _) =>
        {
            SetStatus(HakoStrings.Get("VersionChangeLoadingCatalog"), busy: true);
            try
            {
                catalog = await services.Mojang.CatalogAsync(lifetime.Token);
                SetStatus("", busy: false);
                FillVersions();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                SetStatus(InstanceText.Error(exception), busy: false);
            }
        };

        try
        {
            await HakoDialogs.ShowAsync(dialog);
        }
        finally
        {
            lifetime.Cancel();
        }

        return selection;
    }

    public static async Task<VersionChangeDecision> ConfirmAsync(InstanceVersionChangePlan plan, VersionChangeSelection selection)
    {
        var content = new StackPanel { Spacing = 12, MinWidth = 440 };
        if (selection.Downgrade)
            content.Children.Add(new TextBlock
            {
                Text = HakoStrings.Get("VersionChangeDowngradeWarning"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"]
            });

        var incompatible = plan.Items.Where(item => item.Status == VersionChangeItemStatus.Incompatible).ToArray();
        var updates = plan.Items.Where(item => item.Status == VersionChangeItemStatus.Update).ToArray();
        var unknown = plan.Items.Where(item => item.Status == VersionChangeItemStatus.Unknown).ToArray();
        if (incompatible.Length == 0 && unknown.Length == 0)
            content.Children.Add(new TextBlock { Text = HakoStrings.Get("VersionChangeNoIssues"), TextWrapping = TextWrapping.Wrap });
        AddSection(content, "VersionChangeIncompatibleHeader", incompatible, item => ItemName(item));
        AddSection(content, "VersionChangeUpdateHeader", updates,
            item => string.Format(HakoStrings.Get("VersionChangeUpdateLine"), ItemName(item), item.NewVersionNumber));
        AddSection(content, "VersionChangeUnknownHeader", unknown, item => ItemName(item));
        content.Children.Add(new TextBlock
        {
            Text = HakoStrings.Get("VersionChangeReinstallNote"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Secondary()
        });

        var target = plan.Minecraft.Version.Id + (plan.LoaderVersion is { } loader ? $" · {plan.ModLoader} {loader}" : "");
        var dialog = new ContentDialog
        {
            Title = string.Format(HakoStrings.Get("VersionChangeResultTitle"), target),
            Content = new ScrollViewer { Content = content, MaxHeight = 420 },
            CloseButtonText = HakoStrings.Get("CancelButton"),
            DefaultButton = ContentDialogButton.Close
        };
        if (plan.HasIncompatible)
        {
            dialog.PrimaryButtonText = HakoStrings.Get("VersionChangeRemoveButton");
            dialog.SecondaryButtonText = HakoStrings.Get("VersionChangeDisableButton");
        }
        else
        {
            dialog.PrimaryButtonText = HakoStrings.Get("VersionChangeApplyButton");
            dialog.DefaultButton = ContentDialogButton.Primary;
        }

        return await HakoDialogs.ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => plan.HasIncompatible ? VersionChangeDecision.RemoveIncompatible : VersionChangeDecision.Apply,
            ContentDialogResult.Secondary => VersionChangeDecision.DisableIncompatible,
            _ => VersionChangeDecision.Cancel
        };
    }

    private static void AddSection(StackPanel content, string headerKey, IReadOnlyList<VersionChangeItem> items,
        Func<VersionChangeItem, string> line)
    {
        if (items.Count == 0) return;
        var section = new StackPanel { Spacing = 4 };
        section.Children.Add(new TextBlock
        {
            Text = string.Format(HakoStrings.Get(headerKey), items.Count),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        foreach (var item in items)
            section.Children.Add(new TextBlock { Text = "• " + line(item), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        content.Children.Add(section);
    }

    private static string ItemName(VersionChangeItem item)
    {
        var kind = HakoStrings.Get(item.Target.Kind switch
        {
            ModrinthContentKind.Mod => "VersionChangeKindMod",
            ModrinthContentKind.ResourcePack => "VersionChangeKindResourcePack",
            _ => "VersionChangeKindDatapack"
        });
        var name = string.Format(HakoStrings.Get("VersionChangeItemFormat"), kind, item.Item.LogicalName);
        return item.WorldName is { } world ? string.Format(HakoStrings.Get("VersionChangeWorldItem"), name, world) : name;
    }

    private static Brush Secondary() => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
}
