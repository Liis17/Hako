using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using Hako.Core.Instances;
using Hako.Core.Minecraft;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Hako;

public sealed partial class ModrinthCatalogView : UserControl
{
    private readonly ObservableCollection<ModrinthCatalogRow> _rows = [];
    private readonly SemaphoreSlim _versionSlots = new(3);
    private readonly Dictionary<string, string?> _channels = new(StringComparer.Ordinal);
    private LauncherServices? _services;
    private GameInstance? _instance;
    private InstanceContentTarget _target = InstanceContentTarget.Mods;
    private ModrinthContentKind _kind => _target.Kind;
    private string? _targetName;
    private CancellationTokenSource? _activeCancellation;
    private CancellationTokenSource? _searchCancellation;
    private DispatcherQueueTimer? _searchTimer;
    private InstanceContentState _contentState = new();
    private HashSet<string> _installed = new(StringComparer.Ordinal);
    private long _searchGeneration;
    private long _installedGeneration;
    private long _menuGeneration;
    private int _totalHits;
    private int _nextOffset;
    private int _failedOffset;
    private bool _hasMore;
    private bool _active;
    private bool _loadingSearch;
    private bool _loadingInstalled;
    private string _searchError = "";
    private string _actionFeedback = "";
    private string? _addingProjectId;
    private string? _availabilityBlockReason;
    private MenuFlyout? _channelMenu;

    private readonly TextBox SearchBox = new() { MaxWidth = 600, HorizontalAlignment = HorizontalAlignment.Stretch };
    private bool _updatingCategories;

    public ModrinthCatalogView()
    {
        InitializeComponent();
        SearchBox.TextChanged += SearchBox_TextChanged;
        ProjectsRepeater.ItemsSource = _rows;
        ProjectsRepeater.ElementPrepared += (sender, args) =>
        {
            var index = args.Index;
            DispatcherQueue.TryEnqueue(() => _ = CheckChannelAsync(index));
        };
        CatalogPagination.Watch(CatalogScroll, ProjectsRepeater, LoadNextPage);
        SortBox.SelectedIndex = 0;
        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = TimeSpan.FromMilliseconds(300);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += (_, _) => _ = SearchAsync(reset: true);
        Loaded += (_, _) => HakoStrings.LanguageChanged += HakoStrings_LanguageChanged;
        Unloaded += (_, _) => HakoStrings.LanguageChanged -= HakoStrings_LanguageChanged;
        RefreshStrings();
    }

    public event EventHandler? BackRequested;

    internal void Configure(LauncherServices services, GameInstance instance, ModrinthContentKind kind) =>
        Configure(services, instance, kind switch
        {
            ModrinthContentKind.Mod => InstanceContentTarget.Mods,
            ModrinthContentKind.ResourcePack => InstanceContentTarget.Packs,
            _ => throw new ArgumentException("Datapacks require a world target.", nameof(kind))
        });

    internal void Configure(LauncherServices services, GameInstance instance, InstanceContentTarget target,
        string? targetName = null)
    {
        var previous = _instance;
        var changed = previous?.Id != instance.Id || _target != target;
        var contextChanged = previous is null || _target != target || _targetName != targetName || previous.VersionID != instance.VersionID
            || previous.ModLoader != instance.ModLoader
            || previous.EffectiveLoaderVersion != instance.EffectiveLoaderVersion;
        var queryChanged = changed || contextChanged;
        var wasActive = _active;
        var contentLocationChanged = previous is not null
            && (previous.FolderName != instance.FolderName || previous.LegacyTexturepacks != instance.LegacyTexturepacks);
        var becameReady = previous is not null && previous.State != InstanceInstallationState.Ready
            && instance.State == InstanceInstallationState.Ready;
        if (queryChanged && _active) SetActive(false);
        _services = services;
        _instance = instance;
        _target = target;
        _targetName = targetName;
        var blockReason = BlockReason();
        var availabilityChanged = previous is null || _availabilityBlockReason != blockReason || contentLocationChanged;
        _availabilityBlockReason = blockReason;
        if (availabilityChanged) CloseChannelMenu();
        if (queryChanged)
        {
            _addingProjectId = null;
            _installed.Clear();
            _rows.Clear();
            SearchBox.Text = "";
            _totalHits = 0;
            _nextOffset = 0;
            _hasMore = false;
            _searchError = "";
            _actionFeedback = "";
        }

        if (contextChanged) RefreshStrings();
        else if (availabilityChanged)
        {
            RefreshRows();
            RefreshState();
            if (_active && instance.State == InstanceInstallationState.Ready && (contentLocationChanged || becameReady))
                _ = RefreshInstalledProjectsAsync();
        }

        if (queryChanged && wasActive) SetActive(true);
    }

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (App.CurrentWindow is MainWindow window)
        {
            if (active) window.ShowCatalog(this);
            else window.HideCatalog(this);
            window.SetTitleBarSearch(SearchBox, active);
        }
        if (active)
        {
            _channels.Clear();
            _activeCancellation = new CancellationTokenSource();
            _contentState = _services?.ContentController.GetState(_instance?.Id ?? Guid.Empty, _target) ?? new InstanceContentState();
            RefreshRows();
            _ = RefreshInstalledProjectsAsync();
            _ = SearchAsync(reset: true);
        }
        else
        {
            CloseChannelMenu();
            _searchTimer?.Stop();
            _searchCancellation?.Cancel();
            _searchCancellation?.Dispose();
            _searchCancellation = null;
            _activeCancellation?.Cancel();
            _activeCancellation?.Dispose();
            _activeCancellation = null;
            _loadingSearch = false;
            _loadingInstalled = false;
            RefreshState();
        }
    }

    public void RefreshStrings()
    {
        CatalogTitle.Text = HakoStrings.Get(_kind switch
        {
            ModrinthContentKind.Mod => "ContentCatalogTitleMods",
            ModrinthContentKind.Datapack => "ContentCatalogTitleDatapacks",
            _ => "ContentCatalogTitleResourcePacks"
        });
        BackButton.Content = HakoStrings.Get("ContentCatalogBack");
        SearchBox.PlaceholderText = HakoStrings.Get("ContentCatalogSearchPlaceholder");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        _updatingCategories = true;
        CatalogCategories.Populate(CategoryBox, _kind);
        _updatingCategories = false;
        SetSortLabel(0, "ContentCatalogSortRelevance");
        SetSortLabel(1, "ContentCatalogSortDownloads");
        SetSortLabel(2, "ContentCatalogSortNewest");
        SetSortLabel(3, "ContentCatalogSortUpdated");
        RetryButton.Content = HakoStrings.Get("ContentCatalogRetry");
        CatalogEmptyText.Text = HakoStrings.Get("ContentCatalogNoResults");
        CatalogContextText.Text = _instance is { } instance
            ? _target.WorldId is { } worldId
                ? string.Format(HakoStrings.Get("ContentCatalogDatapackContext"), instance.Name,
                    _targetName ?? worldId, instance.VersionID)
                : instance.Name + " · " + string.Format(HakoStrings.Get("ContentCatalogContext"),
                    InstanceText.LoaderTitle(instance),
                    instance.VersionID)
            : "";
        RefreshRows();
        RefreshState();
    }

    public void ContentStateChanged(InstanceContentState state)
    {
        if (state.Revision < _contentState.Revision) return;
        _contentState = state;
        if (state.IsBusy || state.IsCheckingUpdates) CloseChannelMenu();
        RefreshRows();
        RefreshState();
    }

    private void HakoStrings_LanguageChanged(object? sender, EventArgs e) => RefreshStrings();

    private void SetSortLabel(int index, string resourceKey)
    {
        if (index < SortBox.Items.Count && SortBox.Items[index] is ComboBoxItem item)
            item.Content = HakoStrings.Get(resourceKey);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_active) return;
        _searchTimer?.Stop();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        _searchGeneration++;
        _loadingSearch = false;
        _searchError = "";
        _actionFeedback = "";
        _failedOffset = 0;
        _hasMore = false;
        RefreshState();
        _searchTimer?.Start();
    }

    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_active || _updatingCategories) return;
        _searchTimer?.Stop();
        _ = SearchAsync(reset: true);
    }

    private async Task SearchAsync(bool reset, int? retryOffset = null)
    {
        if (!_active || _services is not { } services || _instance is not { } instance
            || _activeCancellation is not { } activeCancellation) return;
        _searchTimer?.Stop();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(activeCancellation.Token);
        var cancellationToken = _searchCancellation.Token;
        var generation = ++_searchGeneration;
        var offset = retryOffset ?? (reset ? 0 : _nextOffset);
        _failedOffset = offset;
        _loadingSearch = true;
        _searchError = "";
        if (reset)
        {
            _actionFeedback = "";
            CatalogScroll.ChangeView(null, 0, null);
        }
        RefreshState();
        try
        {
            var page = await services.Modrinth.SearchAsync(SearchBox.Text, _kind, instance.VersionID,
                SelectedSort(), offset, 20, cancellationToken, instance.ModLoader, CategoryBox.SelectedValue as string);
            if (!IsCurrentSearch(generation, cancellationToken)) return;
            if (reset || offset == 0) _rows.Clear();
            var firstNewRow = _rows.Count;
            foreach (var project in page.Hits)
            {
                if (_rows.All(row => !string.Equals(row.Project.Id, project.Id, StringComparison.Ordinal)))
                    _rows.Add(new ModrinthCatalogRow(project, _kind));
            }

            _totalHits = page.TotalHits;
            _nextOffset = offset + page.Hits.Count;
            _hasMore = page.Hits.Count > 0 && _nextOffset < _totalHits;
            _failedOffset = -1;
            RefreshRows(firstNewRow);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (IsCurrentSearch(generation, cancellationToken))
            {
                if (offset == 0)
                {
                    _rows.Clear();
                    _totalHits = 0;
                    _nextOffset = 0;
                    _hasMore = false;
                    RefreshRows();
                }
                _searchError = HakoStrings.Get("ContentFailureModrinthRequestFailed");
                _failedOffset = offset;
            }
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                _loadingSearch = false;
                RefreshState();
            }
        }
    }

    private bool IsCurrentSearch(long generation, CancellationToken token) =>
        _active && generation == _searchGeneration && !token.IsCancellationRequested;

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        var offset = _failedOffset < 0 ? 0 : _failedOffset;
        await SearchAsync(reset: offset == 0, retryOffset: offset);
    }

    private void LoadNextPage()
    {
        if (_active && _hasMore && !_loadingSearch && _searchError.Length == 0)
            _ = SearchAsync(reset: false);
    }

    private async Task RefreshInstalledProjectsAsync()
    {
        if (!_active || _services is not { } services || _instance is not { } instance
            || _activeCancellation is not { } activeCancellation || _contentState.IsBusy) return;
        var generation = ++_installedGeneration;
        _loadingInstalled = true;
        RefreshState();
        try
        {
            var installed = await services.ContentController.InstalledProjectsAsync(instance.Id, _target, activeCancellation.Token);
            if (!_active || generation != _installedGeneration || activeCancellation.IsCancellationRequested) return;
            _installed = installed.Keys.ToHashSet(StringComparer.Ordinal);
            CatalogInstalledErrorText.Visibility = Visibility.Collapsed;
            RefreshRows();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (_active && generation == _installedGeneration)
                CatalogInstalledErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (generation == _installedGeneration)
            {
                _loadingInstalled = false;
                RefreshState();
            }
        }
    }

    private void RefreshState()
    {
        var searching = _loadingSearch;
        CatalogStatusPanel.Visibility = searching || _loadingInstalled ? Visibility.Visible : Visibility.Collapsed;
        CatalogProgress.IsActive = searching || _loadingInstalled;
        CatalogStatusText.Text = searching ? HakoStrings.Get("ContentCatalogLoading")
            : _loadingInstalled ? HakoStrings.Get("ContentLoading") : "";
        CatalogErrorText.Text = _searchError;
        CatalogErrorText.Visibility = _searchError.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CatalogActionFeedbackText.Text = _actionFeedback;
        CatalogActionFeedbackText.Visibility = _actionFeedback.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.Visibility = _searchError.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CatalogEmptyText.Visibility = !_loadingSearch && _searchError.Length == 0 && _rows.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        var blocked = _addingProjectId is not null || _contentState.BusyOperation == InstanceContentOperation.Install
            ? null : BlockReason();
        CatalogBlockedText.Text = blocked ?? "";
        CatalogBlockedText.Visibility = blocked is null ? Visibility.Collapsed : Visibility.Visible;
        CatalogInstalledErrorText.Text = HakoStrings.Get("ContentCatalogInstalledLoadFailed");
    }

    private string? BlockReason()
    {
        if (_services is not { } services || _instance is not { } instance) return null;
        if (_kind == ModrinthContentKind.Mod && instance.ModLoader == InstanceModLoader.Vanilla)
            return HakoStrings.Get("ContentBlockedFabric");
        if (instance.State is InstanceInstallationState.Queued or InstanceInstallationState.Installing)
            return HakoStrings.Get("ContentBlockedInstall");
        if (instance.State != InstanceInstallationState.Ready)
            return HakoStrings.Get("ContentBlockedBuild");
        if (services.Store.IsContentBusy(instance.Id))
            return HakoStrings.Get("ContentBlockedFilesBusy");
        if (services.Store.ManagementBlockedError(instance) is { } error)
            return HakoStrings.Get(error.ResourceKey());
        return null;
    }

    private ModrinthSort SelectedSort() => SortBox.SelectedItem is ComboBoxItem { Tag: string value }
        && Enum.TryParse<ModrinthSort>(value, out var sort) ? sort : ModrinthSort.Relevance;

    private async Task CheckChannelAsync(int index)
    {
        if (!_active || _activeCancellation is not { } lifetime || _services is not { } services
            || _instance is not { } instance || index >= _rows.Count || _rows[index].Installed) return;
        var id = _rows[index].Project.Id;
        if (!_channels.TryAdd(id, null)) return;
        var token = lifetime.Token;
        try
        {
            await _versionSlots.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var current = _rows.FirstOrDefault(item => item.Project.Id == id);
                if (current is null || current.Installed || ProjectsRepeater.TryGetElement(_rows.IndexOf(current)) is null)
                {
                    _channels.Remove(id);
                    return;
                }
                // The client prioritizes compatible releases over betas regardless of publication date.
                var version = await services.Modrinth.GetLatestVersionAsync(id, _kind, instance.VersionID,
                    cancellationToken: token, family: instance.ModLoader);
                if (token.IsCancellationRequested) return;
                _channels[id] = version?.VersionType ?? "";
            }
            finally { _versionSlots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            // A failed lookup must never opt the user into a pre-release.
            _channels[id] = "release";
        }

        var row = _rows.FirstOrDefault(item => item.Project.Id == id);
        if (row is not null) RefreshRow(_rows.IndexOf(row));
    }

    private void RefreshRows(int start = 0)
    {
        for (var index = start; index < _rows.Count; index++) RefreshRow(index);
    }

    private void RefreshRow(int index)
    {
        var project = _rows[index].Project;
        var blocked = BlockReason();
        _rows[index] = new ModrinthCatalogRow(project, _kind,
            installed: _installed.Contains(project.Id),
            isBusy: _contentState.IsBusy && (_addingProjectId ?? _contentState.CurrentProjectId) == project.Id,
            canInstall: blocked is null && !_contentState.IsBusy && !_contentState.IsCheckingUpdates,
            channel: _channels.GetValueOrDefault(project.Id), blockReason: blocked);
    }

    private async void ProjectLink_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ModrinthProject project) return;
        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(project.PageUrl))
                await HakoDialogs.ShowErrorAsync(HakoStrings.Get("ContentLinkFailed"));
        }
        catch (Exception) { await HakoDialogs.ShowErrorAsync(HakoStrings.Get("ContentLinkFailed")); }
    }

    private async void AddButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ModrinthCatalogRow { AddEnabled: true } row) return;
        await InstallProjectAsync(row.Project, row.AddChannel, _searchGeneration);
    }

    private async void ChannelMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || _services is not { } services || _instance is not { } instance
            || BlockReason() is not null || _contentState.IsBusy || _contentState.IsCheckingUpdates
            || (sender as FrameworkElement) is not Button button || button.Tag is not ModrinthProject project) return;
        var generation = _searchGeneration;
        var menuGeneration = ++_menuGeneration;
        var token = _activeCancellation?.Token ?? CancellationToken.None;
        var menu = new MenuFlyout();
        _channelMenu?.Hide();
        _channelMenu = menu;
        var beta = new MenuFlyoutItem { Text = HakoStrings.Get("ContentCatalogVersionsLoading"), IsEnabled = false };
        var alpha = new MenuFlyoutItem { Text = HakoStrings.Get("ContentCatalogVersionsLoading"), IsEnabled = false };
        menu.Items.Add(beta);
        menu.Items.Add(alpha);
        menu.ShowAt(button);
        try
        {
            var versions = await services.Modrinth.GetCompatibleVersionsAsync(project.Id, _kind, instance.VersionID, token, instance.ModLoader);
            if (!_active || generation != _searchGeneration || menuGeneration != _menuGeneration || token.IsCancellationRequested) return;
            var betaVersion = versions.FirstOrDefault(version => version.VersionType == "beta");
            var alphaVersion = versions.FirstOrDefault(version => version.VersionType == "alpha");
            beta.Text = betaVersion is null ? HakoStrings.Get("ContentCatalogBetaUnavailable")
                : string.Format(HakoStrings.Get("ContentCatalogInstallBeta"), betaVersion.VersionNumber);
            alpha.Text = alphaVersion is null ? HakoStrings.Get("ContentCatalogAlphaUnavailable")
                : string.Format(HakoStrings.Get("ContentCatalogInstallAlpha"), alphaVersion.VersionNumber);
            var canInstall = BlockReason() is null && !_contentState.IsBusy
                && !_contentState.IsCheckingUpdates && !_installed.Contains(project.Id);
            beta.IsEnabled = canInstall && betaVersion is not null;
            alpha.IsEnabled = canInstall && alphaVersion is not null;
            beta.Click += async (_, _) => await InstallProjectAsync(project, "beta", generation);
            alpha.Click += async (_, _) => await InstallProjectAsync(project, "alpha", generation);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (_active && generation == _searchGeneration)
            {
                _actionFeedback = HakoStrings.Get("ContentFailureModrinthRequestFailed");
                RefreshState();
            }
        }
    }

    private void CloseChannelMenu()
    {
        _menuGeneration++;
        _channelMenu?.Hide();
        _channelMenu = null;
    }

    private async Task InstallProjectAsync(ModrinthProject project, string channel, long generation)
    {
        if (!_active || generation != _searchGeneration || _services is not { } services || _instance is not { } instance
            || BlockReason() is not null || _contentState.IsBusy || _contentState.IsCheckingUpdates
            || _installed.Contains(project.Id))
            return;
        try
        {
            // CurrentProjectId follows dependency downloads. Keep progress on the requested project.
            _addingProjectId = project.Id;
            var result = await services.ContentController.InstallAsync(instance.Id, _target, project, channel);
            if (!_active || generation != _searchGeneration) return;
            if (result.Succeeded)
            {
                _actionFeedback = "";
                _installed.Add(project.Id);
                CatalogErrorText.Visibility = Visibility.Collapsed;
                CatalogErrorText.Text = "";
                RefreshRows();
                await RefreshInstalledProjectsAsync();
            }
            else if (result.Failure is { } failure)
            {
                _actionFeedback = InstanceContentView.FormatFailureDetails(failure);
                RefreshState();
            }
            else
            {
                _actionFeedback = HakoStrings.Get("ContentFailureCancelled");
                RefreshState();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (_active && generation == _searchGeneration)
            {
                _actionFeedback = HakoStrings.Get("ContentFailureOperationFailed");
                RefreshState();
            }
        }
        finally
        {
            if (_addingProjectId == project.Id) _addingProjectId = null;
            if (_active && generation == _searchGeneration)
            {
                _contentState = services.ContentController.GetState(instance.Id, _target);
                RefreshRows();
                RefreshState();
            }
        }
    }
}

public sealed class ModrinthCatalogRow
{
    public ModrinthCatalogRow(ModrinthProject project, ModrinthContentKind kind, bool installed = false, bool isBusy = false,
        bool canInstall = true, string? channel = null, string? blockReason = null)
    {
        Project = project;
        SidesVisibility = kind == ModrinthContentKind.Mod ? Visibility.Visible : Visibility.Collapsed;
        Title = project.Title;
        Description = project.Description;
        Icon = project.IconUrl is { IsAbsoluteUri: true, Scheme: "https" } icon ? new BitmapImage(icon) : null;
        IconVisibility = Icon is null ? Visibility.Collapsed : Visibility.Visible;
        PlaceholderVisibility = Icon is null ? Visibility.Visible : Visibility.Collapsed;
        PlaceholderGlyph = project.ProjectType == "mod" ? "\uE8A5" : "\uE8B7";
        Installed = installed;
        IsBusy = isBusy;
        AddChannel = channel == "beta" ? "beta" : "release";
        AddText = HakoStrings.Get(installed ? "ContentCatalogInstalled"
            : AddChannel == "beta" ? "ContentCatalogAddBeta" : "ContentCatalogAdd");
        AddEnabled = !installed && !isBusy && canInstall && (channel is "release" or "beta");
        AddHint = blockReason ?? (!canInstall ? HakoStrings.Get("ContentCatalogBusy")
            : channel is null && !installed ? HakoStrings.Get("ContentCatalogVersionsLoading") : "");
        MenuEnabled = !installed && !isBusy && canInstall;
        ChannelMenuHint = blockReason ?? HakoStrings.Get("ContentCatalogVersionsLoading");
        ReleaseHint = !installed && (channel is "alpha" or "") ? HakoStrings.Get("ContentCatalogNoRelease") : "";
        ReleaseHintVisibility = ReleaseHint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public ModrinthProject Project { get; }
    public Visibility SidesVisibility { get; }
    public string OpenLabel => HakoStrings.Get("ModpackOpenProject");
    public string Title { get; }
    public string Description { get; }
    public ImageSource? Icon { get; }
    public Visibility IconVisibility { get; }
    public Visibility PlaceholderVisibility { get; }
    public string PlaceholderGlyph { get; }
    public bool Installed { get; }
    public bool IsBusy { get; }
    public Visibility AddingVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public string AddingText => IsBusy ? HakoStrings.Get("ContentCatalogAdding") : "";
    public string AddChannel { get; }
    public string AddText { get; }
    public bool AddEnabled { get; }
    public string AddHint { get; }
    public bool MenuEnabled { get; }
    public string ChannelMenuHint { get; }
    public string ReleaseHint { get; }
    public Visibility ReleaseHintVisibility { get; }
}
