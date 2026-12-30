using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Hako.Core.Instances;
using Hako.Core.Playtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;

namespace Hako;

public sealed partial class BuildsPage : Page
{
    private readonly ObservableCollection<BuildCardModel> _cards = [];
    private readonly TextBox _searchBox = new() { MaxWidth = 600, HorizontalAlignment = HorizontalAlignment.Stretch };
    private LauncherServices? _services;
    private CoalescedRefresh? _refresh;

    public BuildsPage()
    {
        InitializeComponent();
        Cards.ItemsSource = _cards;
        _searchBox.TextChanged += (_, _) => Refresh();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _services = (LauncherServices)e.Parameter;
        _refresh = new CoalescedRefresh(DispatcherQueue, Refresh);
        _services.Store.InstancesChanged += Changed;
        _services.Store.BusyStateChanged += Changed;
        _services.Installations.PropertyChanged += Changed;
        _services.Games.RunStateChanged += Changed;
        _services.App.MinecraftSessions.PropertyChanged += Changed;
        _services.Playtime.PropertyChanged += Changed;
        HakoStrings.LanguageChanged += HakoStrings_LanguageChanged;
        RefreshStrings();
        ShowSearch();
    }

    internal void ShowSearch() => (App.CurrentWindow as MainWindow)?.SetTitleBarSearch(_searchBox, true);

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _refresh?.Stop();
        (App.CurrentWindow as MainWindow)?.SetTitleBarSearch(_searchBox, false);
        if (_services is { } services)
        {
            services.Store.InstancesChanged -= Changed;
            services.Store.BusyStateChanged -= Changed;
            services.Installations.PropertyChanged -= Changed;
            services.Games.RunStateChanged -= Changed;
            services.App.MinecraftSessions.PropertyChanged -= Changed;
            services.Playtime.PropertyChanged -= Changed;
        }

        HakoStrings.LanguageChanged -= HakoStrings_LanguageChanged;
        base.OnNavigatedFrom(e);
    }

    private void Changed(object? sender, EventArgs e) => _refresh?.Request();

    private void HakoStrings_LanguageChanged(object? sender, EventArgs e) => RefreshStrings();

    private void RefreshStrings()
    {
        BuildsTitle.Text = HakoStrings.Get("BuildsTitle");
        ImportLabel.Text = HakoStrings.Get("BuildsImport");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ImportButton, ImportLabel.Text);
        ImportFileItem.Text = HakoStrings.Get("PackFromFile");
        ImportIdItem.Text = HakoStrings.Get("PackById");
        ToolTipService.SetToolTip(ImportButton, HakoStrings.Get("BuildsImportHint"));
        _searchBox.PlaceholderText = HakoStrings.Get("BuildsSearchPlaceholder");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_searchBox, _searchBox.PlaceholderText);
        SearchEmptyText.Text = HakoStrings.Get("BuildsSearchEmpty");
        BuildsEmptyTitle.Text = HakoStrings.Get("BuildsEmptyTitle");
        BuildsEmptyBody.Text = HakoStrings.Get("BuildsEmptyBody");
        CreateButton.Content = HakoStrings.Get("CreateBuildButton");
        PlaytimeError.Title = HakoStrings.Get("PlaytimeSummaryTitle");
        Refresh();
    }

    /// <summary>Updates cards in place: unchanged cards keep their elements and only changed properties notify.</summary>
    private void Refresh()
    {
        if (_services is not { } services)
        {
            return;
        }

        var loadError = services.Store.LoadError;
        RegistryError.IsOpen = loadError is not null;
        RegistryError.Title = loadError is null ? string.Empty : HakoStrings.Get("ErrorTitle");
        RegistryError.Message = loadError is null ? string.Empty : HakoStrings.Get(loadError.ResourceKey);
        PlaytimeError.IsOpen = services.Playtime.ErrorResourceKey is not null;
        PlaytimeError.Message = PlaytimeErrorText(services.Playtime.ErrorResourceKey, services.Playtime.ErrorDetail);

        var search = _searchBox.Text.Trim();
        var hasBuilds = services.Store.Instances.Count > 0;
        var instances = services.Store.Instances
            .Where(instance => instance.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(instance => instance.CreatedAt).ThenBy(instance => instance.Id).ToList();
        var progress = services.Installations.Progress;
        var ids = instances.Select(instance => instance.Id).ToHashSet();
        for (var index = _cards.Count - 1; index >= 0; index--)
        {
            if (!ids.Contains(_cards[index].Id))
            {
                _cards.RemoveAt(index);
            }
        }

        for (var index = 0; index < instances.Count; index++)
        {
            var instance = instances[index];
            var card = _cards.FirstOrDefault(item => item.Id == instance.Id);
            if (card is null)
            {
                card = new BuildCardModel(instance.Id);
                _cards.Insert(index, card);
            }
            else if (_cards.IndexOf(card) != index)
            {
                _cards.Move(_cards.IndexOf(card), index);
            }

            card.Update(services, instance, progress.GetValueOrDefault(instance.Id));
        }

        EmptyPanel.Visibility = !hasBuilds && loadError is null ? Visibility.Visible : Visibility.Collapsed;
        SearchEmptyText.Visibility = hasBuilds && instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CreateButton_Click(object sender, RoutedEventArgs e) => MainWindow.RequestCreation(App.CurrentWindow);

    private async void ImportId_Click(object sender, RoutedEventArgs e)
    {
        if (_services is not { } services) return;
        if (await PackDialogs.ByIdAsync(services) is { } result) services.App.OpenInstance(result.InstanceId);
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowId is not { } windowId || _services is not { } services) return;

        // Before the first build backup the folder does not exist; the game root also holds the world backups.
        var backups = Path.Combine(services.Store.GameRoot, InstanceStorage.BackupsFolder);
        var picker = new FileOpenPicker(windowId)
        {
            SuggestedFolder = Directory.Exists(backups) ? backups : services.Store.GameRoot,
            FileTypeFilter = { ".hakopack", ".hakobackup", ".hakoworld" }
        };
        var file = await picker.PickSingleFileAsync();
        if (file is not null) App.QueueRestoreFiles([file.Path]);
    }

    private void Card_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!e.Handled && sender is FrameworkElement { Tag: BuildCardModel card })
        {
            _services?.App.OpenInstance(card.Id);
        }
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_services is { } services && sender is FrameworkElement { Tag: BuildCardModel card })
        {
            InstancePlayLogic.Launch(services, card.Id);
        }
    }

    private static string PlaytimeErrorText(string? key, string? detail)
    {
        if (key is null) return string.Empty;
        var message = HakoStrings.Get(key);
        return string.IsNullOrWhiteSpace(detail)
            ? message
            : message + " " + string.Format(HakoStrings.Get("PlaytimeErrorDetails"), detail);
    }
}

public sealed class BuildCardModel(Guid id) : INotifyPropertyChanged
{
    private static readonly Style SecondaryStyle = (Style)Application.Current.Resources["SecondaryTextStyle"];
    private static readonly Style CriticalStyle = (Style)Application.Current.Resources["CriticalTextStyle"];
    private Guid? _iconRevision;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; } = id;
    public string Name { get; private set; } = "";
    public string Details { get; private set; } = "";
    public string? IconSymbol { get; private set; }
    public ImageSource? IconImage { get; private set; }
    public string Status { get; private set; } = "";
    public Style StatusStyle { get; private set; } = SecondaryStyle;
    public Visibility StatusVisibility { get; private set; } = Visibility.Collapsed;
    public double Progress { get; private set; }
    public bool ProgressIndeterminate { get; private set; }
    public Visibility ProgressVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility PlayVisibility { get; private set; } = Visibility.Collapsed;
    public bool PlayEnabled { get; private set; }
    public string PlayText { get; private set; } = "";
    public string? PlayHint { get; private set; }
    public string Playtime { get; private set; } = "";
    public Visibility PlaytimeVisibility { get; private set; } = Visibility.Collapsed;

    internal void Update(LauncherServices services, GameInstance instance, Hako.Core.Minecraft.InstallationProgress? progress)
    {
        Set(nameof(Name), Name, instance.Name, value => Name = value);
        Set(nameof(Details), Details, InstanceText.Details(instance), value => Details = value);
        Set(nameof(Playtime), Playtime, string.Format(HakoStrings.Get("PlaytimeInstanceFormat"),
            PlaytimeFormatter.Format(services.Playtime.InstanceSeconds(instance.Id, services.App.Account?.Xuid), services.App.Language, HakoStrings.Get)), value => Playtime = value);
        Set(nameof(PlaytimeVisibility), PlaytimeVisibility, readyVisibility(instance), value => PlaytimeVisibility = value);
        Set(nameof(IconSymbol), IconSymbol, instance.IconSymbol, value => IconSymbol = value);
        if (_iconRevision != instance.IconRevision)
        {
            _iconRevision = instance.IconRevision;
            _ = LoadIconAsync(services, instance);
        }

        var ready = instance.State == InstanceInstallationState.Ready;
        string status;
        var style = SecondaryStyle;
        double? fraction = null;
        var showProgress = false;
        if (ready)
        {
            var run = services.Games.GetState(instance.Id);
            status = run?.Phase switch
            {
                Hako.Core.Instances.GameRunPhase.Preparing => HakoStrings.Get("PlayPreparing"),
                Hako.Core.Instances.GameRunPhase.Running => HakoStrings.Get("GameRunning"),
                Hako.Core.Instances.GameRunPhase.Failed => LaunchErrorText(run),
                _ => ""
            };
            if (run?.Phase == Hako.Core.Instances.GameRunPhase.Failed)
            {
                style = CriticalStyle;
            }
        }
        else if (instance.State == InstanceInstallationState.Failed)
        {
            status = InstanceText.InstallationError(instance);
            style = CriticalStyle;
        }
        else
        {
            status = InstanceText.Status(instance, progress);
            showProgress = instance.State == InstanceInstallationState.Installing;
            fraction = InstanceText.Fraction(progress);
        }

        Set(nameof(Status), Status, status, value => Status = value);
        Set(nameof(StatusStyle), StatusStyle, style, value => StatusStyle = value);
        Set(nameof(StatusVisibility), StatusVisibility, status.Length > 0 || ready ? Visibility.Visible : Visibility.Collapsed, value => StatusVisibility = value);
        Set(nameof(ProgressVisibility), ProgressVisibility, showProgress ? Visibility.Visible : Visibility.Collapsed, value => ProgressVisibility = value);
        Set(nameof(ProgressIndeterminate), ProgressIndeterminate, showProgress && fraction is null, value => ProgressIndeterminate = value);
        Set(nameof(Progress), Progress, fraction ?? 0, value => Progress = value);

        var play = ready ? InstancePlayLogic.Evaluate(services, instance) : null;
        Set(nameof(PlayVisibility), PlayVisibility, ready ? Visibility.Visible : Visibility.Collapsed, value => PlayVisibility = value);
        Set(nameof(PlayEnabled), PlayEnabled, play?.Enabled == true, value => PlayEnabled = value);
        Set(nameof(PlayText), PlayText, HakoStrings.Get("PlayButton"), value => PlayText = value);
        Set(nameof(PlayHint), PlayHint, play?.Reason() ?? HakoStrings.Get("PlayHint"), value => PlayHint = value);
    }

    private static Visibility readyVisibility(GameInstance instance) =>
        instance.State == InstanceInstallationState.Ready ? Visibility.Visible : Visibility.Collapsed;

    internal static string LaunchErrorText(Hako.Core.Instances.GameRunState run)
    {
        var text = HakoStrings.Get(run.ErrorResourceKey ?? "LaunchProcessStartFailed");
        return run.ExitCode is { } code ? string.Format(text, code) : text;
    }

    private async Task LoadIconAsync(LauncherServices services, GameInstance instance)
    {
        var image = await InstanceIconSource.CreateAsync(await InstanceIconSource.ReadAsync(services.Store, instance));
        if (_iconRevision == instance.IconRevision)
        {
            IconImage = image;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconImage)));
        }
    }

    private void Set<T>(string name, T current, T value, Action<T> assign)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        assign(value);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
