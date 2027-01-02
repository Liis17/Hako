using System.Collections.Generic;
using System.Linq;
using Hako.Core;
using Hako.Core.Instances;
using Hako.Core.Minecraft;
using Hako.Core.Updates;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.Graphics;
using WinRT.Interop;

namespace Hako;

public sealed partial class MainWindow : Window
{
    private readonly LauncherServices _services;
    private readonly AppCoordinator _coordinator;
    private readonly MinecraftSkinPreviewService _skinPreviewService;
    private readonly ProfilePreviewOptions? _previewOptions;
    private readonly Dictionary<Guid, NavigationViewItem> _instanceItems = [];
    private readonly Dictionary<Guid, Guid> _instanceIconRevisions = [];
    private readonly CoalescedRefresh _instancesRefresh;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private bool _changingSelection;
    private bool _windowActive;
    private bool _windowVisible;
    private bool _closed;
    private string? _accountIconProfileId;
    private bool _closeConfirmed;
    private bool _closeRequested;
    private bool _navigating;
    private Guid? _shownInstanceId;
    private InstanceProfileSection? _restoreProfileSection;
    private string? _notifiedUpdate;

    private void Updates_Changed(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_closed) return;
        var updates = _services.Updates.Coordinator;
        AppUpdateNotice.Title = updates.Release is { } release
            ? string.Format(HakoStrings.Get("AppUpdateAvailable"), release.GetVersion()!.ToString(3)) : "";
        OpenAppUpdateButton.Content = HakoStrings.Get("AppUpdateOpen");
        if (updates.Release is { } available && available.Tag != _notifiedUpdate)
        {
            _notifiedUpdate = available.Tag;
            AppUpdateNotice.IsOpen = true;
        }
        if (updates.Release is null) AppUpdateNotice.IsOpen = false;
    });

    private async void OpenAppUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.IsApplyingUpdate || RootNavigation.Visibility != Visibility.Visible) return;
        await NavigateAsync(() =>
        {
            _coordinator.OpenSettings(SettingsSection.General);
            AppUpdateNotice.IsOpen = false;
        });
    }

    internal async Task ApplyAppUpdateAsync(DownloadedAppUpdate update, CancellationToken cancellationToken)
    {
        if (_closeRequested || _closed || _navigating || App.IsApplyingUpdate)
            throw new AppUpdateException("AppUpdateWaitOperations");
        App.IsApplyingUpdate = true;
        _navigating = true;
        RootNavigation.IsEnabled = false;
        FlowFrame.IsEnabled = false;
        AppUpdateNotice.IsEnabled = false;
        try
        {
            if (ShellFrame.Content is INavigationGuard guard && !await guard.ConfirmLeaveAsync())
                throw new OperationCanceledException();
            await _services.Settings.WaitForPendingSavesAsync(cancellationToken);
            if (ShellFrame.Content is SettingsPage { AppUpdateHasUnsavedSettings: true })
                throw new AppUpdateException("AppUpdateSettingsNotSaved");
            using var lease = await _services.Store.TryBeginAppUpdateAsync(cancellationToken)
                ?? throw new AppUpdateException("AppUpdateWaitOperations");
            if (await _services.Updates.Coordinator.GetBlockReasonAsync(cancellationToken) is { } reason)
                throw new AppUpdateException(reason);
            await _services.Playtime.StopAsync();
            await _services.Playtime.RefreshAsync(cancellationToken);
            if (await _services.Playtime.HasActiveProcessesAsync(cancellationToken))
                throw new AppUpdateException("AppUpdateWaitGames");
            cancellationToken.ThrowIfCancellationRequested();
            await WindowsAppUpdateService.DeployAsync(update, cancellationToken);
        }
        finally
        {
            // Deployment normally terminates this process. If it fails, restore a fully usable launcher.
            _services.Playtime.Start();
            App.IsApplyingUpdate = false;
            _navigating = false;
            RootNavigation.IsEnabled = true;
            FlowFrame.IsEnabled = true;
            AppUpdateNotice.IsEnabled = true;
            App.ResumeRestoreQueue();
        }
    }

    internal MainWindow(LauncherServices services)
    {
        InitializeComponent();
        Title = App.ProductName;
        AppTitleBar.Title = App.ProductName;
        _dispatcher = DispatcherQueue;
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppVersionLabel.Text = $"v{services.Updates.Coordinator.CurrentVersion.ToString(3)}";
        _services = services;
        _coordinator = services.App;
        _skinPreviewService = services.SkinPreview;
        _previewOptions = services.PreviewOptions;
        _instancesRefresh = new CoalescedRefresh(DispatcherQueue, RefreshInstanceItems);
        AppUpdateNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => UpdateNoticeVisibility());
        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionButtonsTheme();
        ApplySavedTheme();
        UpdateCaptionButtonsTheme();
        SetInitialWindowSize();
        _coordinator.PropertyChanged += Coordinator_PropertyChanged;
        _services.SkinPreview.AppearanceChanged += SkinPreview_AppearanceChanged;
        _services.Store.InstancesChanged += Store_InstancesChanged;
        _services.Updates.Coordinator.Changed += Updates_Changed;
        HakoStrings.LanguageChanged += Updates_Changed;
        RootGrid.Loaded += (_, _) =>
        {
            if (RootGrid.XamlRoot is { } root)
            {
                HakoDialogs.AttachWindow(DispatcherQueue, root);
                App.RestoreWindowReady();
            }
        };
        // Left mode opens the pane on first layout; start from the compact rail, the title bar button expands it.
        RootNavigation.Loaded += (_, _) => RootNavigation.IsPaneOpen = false;
        Activated += Window_Activated;
        VisibilityChanged += Window_VisibilityChanged;
        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        Closed += Window_Closed;
        HakoStrings.SetLanguage(_coordinator.Language, true);
        UpdateNavigationLabels();
        RefreshInstanceItems();
        ShowScreen();
        UpdateSkinAvailability();
    }

    private void SetInitialWindowSize()
    {
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d;
        var initialWindowSize = AppWindow.Size;
        var initialClientSize = AppWindow.ClientSize;
        AppWindow.Resize(new SizeInt32(
            (int)Math.Round((_previewOptions?.ClientWidth ?? 1280) * scale) + initialWindowSize.Width - initialClientSize.Width,
            (int)Math.Round((_previewOptions?.ClientHeight ?? 720) * scale) + initialWindowSize.Height - initialClientSize.Height));

        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;
        if (workArea is not { } area)
        {
            return;
        }

        var windowSize = AppWindow.Size;
        var width = Math.Min(windowSize.Width, area.Width);
        var height = Math.Min(windowSize.Height, area.Height);
        if (width != windowSize.Width || height != windowSize.Height)
        {
            AppWindow.Resize(new SizeInt32(width, height));
            windowSize = AppWindow.Size;
        }

        AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - windowSize.Width) / 2,
            area.Y + (area.Height - windowSize.Height) / 2,
            windowSize.Width,
            windowSize.Height));
    }

    private void Coordinator_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => Coordinator_PropertyChanged(sender, e));
            return;
        }

        if (_closed)
        {
            return;
        }

        if (e.PropertyName == nameof(AppCoordinator.Language))
        {
            HakoStrings.SetLanguage(_coordinator.Language);
            UpdateNavigationLabels();
            RefreshInstanceItems();
        }

        if (e.PropertyName == nameof(AppCoordinator.Screen))
        {
            ShowScreen();
        }
        else if (e.PropertyName == nameof(AppCoordinator.SelectedInstanceId)
                 && _coordinator.Screen == LauncherScreen.Instance)
        {
            ShowScreen();
        }
        else if (e.PropertyName == nameof(AppCoordinator.SelectedSettingsSection)
                 && ShellFrame.Content is SettingsPage settingsPage)
        {
            settingsPage.SelectSection(_coordinator.SelectedSettingsSection);
            UpdateSelection();
            UpdateSkinAvailability();
        }
        else if (e.PropertyName is nameof(AppCoordinator.IsGuest) or nameof(AppCoordinator.Account)
                 or nameof(AppCoordinator.HakoSession) or nameof(AppCoordinator.HakoSessionStatus)
                 or nameof(AppCoordinator.HakoVerificationError) or nameof(AppCoordinator.HakoAvatarUpdatedAt))
        {
            UpdateNavigationLabels();
            if (ShellFrame.Content is SettingsPage currentSettingsPage)
            {
                currentSettingsPage.RefreshProfile();
                UpdateSkinAvailability();
            }
        }
        else if (e.PropertyName == nameof(AppCoordinator.CurrentStartupNotice)
                 && FlowFrame.Content is WelcomePage welcomePage)
        {
            welcomePage.RefreshStartupNotice();
        }
    }

    private void ShowScreen()
    {
        var screen = _coordinator.Screen;
        AppTitleBar.IsBackButtonVisible = screen is LauncherScreen.Login or LauncherScreen.HakoLogin or LauncherScreen.CubicleLogin;
        UpdateNoticeVisibility();
        if (screen is LauncherScreen.Builds or LauncherScreen.Instance or LauncherScreen.InstanceCreation
            or LauncherScreen.ModpackCatalog or LauncherScreen.ModpackCreation or LauncherScreen.CubicleServers or LauncherScreen.Settings)
        {
            if (FlowFrame.Content is CubicleLoginPage login)
            {
                login.CloseForm();
                FlowFrame.Content = null;
                if (ShellFrame.Content is SettingsPage settings) _ = settings.LoadCubicleAsync();
            }
            FlowFrame.Visibility = Visibility.Collapsed;
            RootNavigation.Visibility = Visibility.Visible;
            AppTitleBar.IsPaneToggleButtonVisible = true;
            UpdateSelection();

            switch (screen)
            {
                case LauncherScreen.Builds when ShellFrame.Content is not BuildsPage:
                    ShellFrame.Navigate(typeof(BuildsPage), _services);
                    break;
                case LauncherScreen.Builds:
                    // The sign-in screens clear the title bar while this page stays loaded.
                    ((BuildsPage)ShellFrame.Content).ShowSearch();
                    break;
                case LauncherScreen.Instance when _coordinator.SelectedInstanceId is { } id
                                                  && (ShellFrame.Content is not InstanceProfilePage || _shownInstanceId != id):
                {
                    _shownInstanceId = id;
                    var initialSection = _restoreProfileSection;
                    _restoreProfileSection = null;
                    ShellFrame.Navigate(typeof(InstanceProfilePage), new InstanceProfileContext(_services, id, initialSection));
                    break;
                }
                case LauncherScreen.InstanceCreation when ShellFrame.Content is not InstanceCreationPage:
                    ShellFrame.Navigate(typeof(InstanceCreationPage), _services);
                    break;
                case LauncherScreen.ModpackCatalog when ShellFrame.Content is not ModpackCatalogPage:
                    ShellFrame.Navigate(typeof(ModpackCatalogPage), _services);
                    break;
                case LauncherScreen.ModpackCreation when ShellFrame.Content is not ModpackCreationPage:
                    ShellFrame.Navigate(typeof(ModpackCreationPage), new ModpackCreationContext(_services, _pendingModpack));
                    break;
                case LauncherScreen.CubicleServers when ShellFrame.Content is not CubicleServersPage:
                    ShellFrame.Navigate(typeof(CubicleServersPage));
                    break;
                case LauncherScreen.Settings when ShellFrame.Content is not SettingsPage:
                    ShellFrame.Navigate(
                        typeof(SettingsPage),
                        new SettingsPageContext(_coordinator, _skinPreviewService, _previewOptions, _services.Settings, _services.Playtime, _services.Updates, _services.Store, _services.HakoAvatars, _services.Mcp));
                    break;
            }

            if (screen != LauncherScreen.Instance)
            {
                _shownInstanceId = null;
            }

            UpdateSkinAvailability();
            return;
        }

        _shownInstanceId = null;
        AppTitleBar.Content = null;
        RootNavigation.Visibility = Visibility.Collapsed;
        AppTitleBar.IsPaneToggleButtonVisible = false;
        UpdateSkinAvailability();
        FlowFrame.Visibility = Visibility.Visible;
        var page = screen switch
        {
            LauncherScreen.Login => typeof(LoginPage),
            LauncherScreen.CubicleLogin => typeof(CubicleLoginPage),
            LauncherScreen.HakoLogin => typeof(HakoLoginPage),
            LauncherScreen.Welcome => typeof(WelcomePage),
            _ => typeof(LoadingPage)
        };
        FlowFrame.Navigate(page, _coordinator);
    }

    /// <summary>Collapses a closed notice: its margin would otherwise leave a gap under the title bar.</summary>
    private void UpdateNoticeVisibility() =>
        AppUpdateNotice.Visibility = AppUpdateNotice.IsOpen
            && _coordinator.Screen is not (LauncherScreen.Loading or LauncherScreen.Welcome or LauncherScreen.Login or LauncherScreen.CubicleLogin or LauncherScreen.HakoLogin)
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Applies the saved colour theme; follows Windows unless one was chosen in settings.</summary>
    internal void ApplySavedTheme() => RootGrid.RequestedTheme = AppThemes.Parse(_services.Settings.Current.Theme) switch
    {
        AppTheme.Light => ElementTheme.Light,
        AppTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    /// <summary>The system draws the caption buttons, so they need the theme separately.</summary>
    private void UpdateCaptionButtonsTheme() => AppWindow.TitleBar.PreferredTheme =
        RootGrid.ActualTheme == ElementTheme.Light ? TitleBarTheme.Light : TitleBarTheme.Dark;

    /// <summary>Applies the saved window material; acrylic unless Mica was chosen in settings.</summary>
    internal void ApplySavedBackdrop()
    {
        var mica = WindowBackdrops.Parse(_services.Settings.Current.WindowBackdrop) == WindowBackdrop.Mica;
        if (mica && SystemBackdrop is not MicaBackdrop) SystemBackdrop = new MicaBackdrop();
        else if (!mica && SystemBackdrop is not DesktopAcrylicBackdrop) SystemBackdrop = new DesktopAcrylicBackdrop();
    }

    internal void ShowCatalog(ModrinthCatalogView catalog)
    {
        ShellFrame.Visibility = Visibility.Collapsed;
        CatalogHost.Content = catalog;
        CatalogHost.Visibility = Visibility.Visible;
    }

    internal void HideCatalog(ModrinthCatalogView catalog)
    {
        if (!ReferenceEquals(CatalogHost.Content, catalog)) return;
        CatalogHost.Content = null;
        CatalogHost.Visibility = Visibility.Collapsed;
        ShellFrame.Visibility = Visibility.Visible;
    }

    internal void SetTitleBarSearch(TextBox search, bool visible)
    {
        if (visible) AppTitleBar.Content = search;
        else if (AppTitleBar.Content == search) AppTitleBar.Content = null;
    }

    private void AppTitleBar_BackRequested(TitleBar sender, object args)
    {
        if (!FlowFrame.IsEnabled) return;
        switch (_coordinator.Screen)
        {
            case LauncherScreen.Login:
                _coordinator.BackFromSignIn();
                break;
            case LauncherScreen.HakoLogin:
                _coordinator.BackFromHakoSignIn();
                break;
            case LauncherScreen.CubicleLogin:
                _coordinator.OpenSettings(SettingsSection.Profile);
                break;
        }
    }

    private void AppTitleBar_PaneToggleRequested(TitleBar sender, object args) =>
        RootNavigation.IsPaneOpen = !RootNavigation.IsPaneOpen;

    private void UpdateSelection()
    {
        _changingSelection = true;
        RootNavigation.SelectedItem = _coordinator.Screen switch
        {
            LauncherScreen.Builds => BuildsNavigationItem,
            LauncherScreen.Instance when _coordinator.SelectedInstanceId is { } id => _instanceItems.GetValueOrDefault(id),
            LauncherScreen.InstanceCreation or LauncherScreen.ModpackCatalog or LauncherScreen.ModpackCreation => CreateNavigationItem,
            LauncherScreen.CubicleServers => CubicleNavigationItem,
            LauncherScreen.Settings => _coordinator.SelectedSettingsSection == SettingsSection.Profile
                ? AccountNavigationItem
                : SettingsNavigationItem,
            _ => null
        };
        _changingSelection = false;
    }

    private void Store_InstancesChanged(object? sender, EventArgs e) => _instancesRefresh.Request();

    /// <summary>Updates rail items in place so selection and the shown page survive store notifications.</summary>
    private void RefreshInstanceItems()
    {
        if (_closed)
        {
            return;
        }

        var instances = _services.Store.Instances.OrderBy(instance => instance.CreatedAt).ThenBy(instance => instance.Id).ToList();
        var present = instances.Select(instance => instance.Id).ToHashSet();
        _changingSelection = true;
        try
        {
            foreach (var removed in _instanceItems.Keys.Where(id => !present.Contains(id)).ToList())
            {
                RootNavigation.MenuItems.Remove(_instanceItems[removed]);
                _instanceItems.Remove(removed);
                _instanceIconRevisions.Remove(removed);
            }

            for (var index = 0; index < instances.Count; index++)
            {
                var instance = instances[index];
                if (!_instanceItems.TryGetValue(instance.Id, out var item))
                {
                    item = new NavigationViewItem { Tag = instance.Id };
                    _instanceItems[instance.Id] = item;
                }

                item.Content = instance.Name;
                ToolTipService.SetToolTip(item, $"{instance.Name}\n{InstanceText.Details(instance)}");
                if (!_instanceIconRevisions.TryGetValue(instance.Id, out var revision) || revision != instance.IconRevision
                    || item.Icon is null)
                {
                    _instanceIconRevisions[instance.Id] = instance.IconRevision;
                    item.Icon = new FontIcon { Glyph = InstanceIconGlyphs.Glyph(instance.IconSymbol), FontFamily = new FontFamily("Segoe Fluent Icons") };
                    _ = LoadNavigationIconAsync(item, instance);
                }

                // Builds follow the "Сборки" item and its separator.
                var target = index + 2;
                var current = RootNavigation.MenuItems.IndexOf(item);
                if (current != target)
                {
                    if (current >= 0)
                    {
                        RootNavigation.MenuItems.RemoveAt(current);
                    }

                    RootNavigation.MenuItems.Insert(target, item);
                }
            }

            BuildsSeparator.Visibility = instances.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CreateNavigationItem.IsEnabled = _services.Store.LoadError is null;
        }
        finally
        {
            _changingSelection = false;
        }

        if (_coordinator.SelectedInstanceId is { } selected && !present.Contains(selected))
        {
            _coordinator.CloseInstance(selected);
        }

        UpdateSelection();
        UpdatePaneLength();
    }

    /// <summary>Sizes the expanded pane to its longest label plus a right margin, within 190–250.</summary>
    private void UpdatePaneLength()
    {
        // Labels start about 48 px from the pane edge: item margin, selection indicator and the icon column.
        const double labelOffset = 48, rightMargin = 25;
        var longest = RootNavigation.MenuItems.Concat(RootNavigation.FooterMenuItems)
            .OfType<NavigationViewItem>()
            .Where(item => item.Visibility == Visibility.Visible && item.Content is string)
            .Select(item =>
            {
                var text = new TextBlock { Text = (string)item.Content, FontSize = 14 };
                text.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                return text.DesiredSize.Width;
            })
            .DefaultIfEmpty(0)
            .Max();
        RootNavigation.OpenPaneLength = Math.Clamp(Math.Ceiling(labelOffset + longest + rightMargin), 190, 250);
    }

    private async Task LoadNavigationIconAsync(NavigationViewItem item, GameInstance instance)
    {
        var data = await InstanceIconSource.ReadAsync(_services.Store, instance);
        if (data is null || await InstanceIconSource.CreateAsync(data) is not { } image)
        {
            return;
        }

        if (_instanceIconRevisions.GetValueOrDefault(instance.Id) == instance.IconRevision)
        {
            item.Icon = new ImageIcon { Source = image };
        }
    }

    private void RootNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_changingSelection || args.SelectedItemContainer?.Tag is not { } tag)
        {
            return;
        }

        Action? action = tag switch
        {
            "Builds" => _coordinator.OpenBuilds,
            "Cubicle" => () => _coordinator.OpenCubicleServers(),
            "Settings" => () => _coordinator.OpenSettings(),
            "Account" => () => _coordinator.OpenSettings(SettingsSection.Profile),
            Guid id => () => _coordinator.OpenInstance(id),
            _ => null
        };
        if (action is not null)
        {
            _ = NavigateAsync(action);
        }
    }

    private void RootNavigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (_changingSelection) return;
        if (args.InvokedItemContainer == CreateNavigationItem)
        {
            _ = NavigateAsync(null, chooseCreation: true);
        }
    }

    /// <summary>Asks the current page about unsaved input before leaving it; restores the rail selection when it stays.</summary>
    private async Task NavigateAsync(Action? action, bool chooseCreation = false)
    {
        if (_navigating)
        {
            UpdateSelection();
            return;
        }

        _navigating = true;
        try
        {
            UpdateSelection();
            if (chooseCreation && ShellFrame.Content is InstanceCreationPage)
            {
                return;
            }

            if (ShellFrame.Content is INavigationGuard guard && !await guard.ConfirmLeaveAsync())
            {
                return;
            }

            if (chooseCreation)
            {
                var choice = await InstanceCreationChoiceDialog.ShowAsync();
                if (choice == InstanceCreationChoice.Custom)
                {
                    _coordinator.OpenInstanceCreation();
                }
                else if (choice == InstanceCreationChoice.Modpack)
                {
                    _coordinator.OpenModpackCatalog();
                }

                return;
            }

            action?.Invoke();
        }
        finally
        {
            _navigating = false;
            UpdateSelection();
        }
    }

    internal Task NavigateToRestoreAsync(RestoreNavigation navigation) => NavigateAsync(() =>
    {
        if (_shownInstanceId == navigation.InstanceId && ShellFrame.Content is InstanceProfilePage profile)
        {
            _coordinator.OpenInstance(navigation.InstanceId);
            profile.SelectSection(navigation.Section);
            return;
        }

        _restoreProfileSection = navigation.Section;
        _coordinator.OpenInstance(navigation.InstanceId);
    });

    /// <summary>Opens the build creation flow from a page (the empty state of Сборки) with the same guard as the rail.</summary>
    internal static void RequestCreation(Window? window)
    {
        if (window is MainWindow main)
        {
            _ = main.NavigateAsync(null, chooseCreation: true);
        }
    }

    private ModpackSelection? _pendingModpack;

    internal static void OpenModpackCreation(Window? window, ModrinthProject project, ModrinthVersion version, string? minecraftFilter)
    {
        if (window is MainWindow main)
        {
            main._pendingModpack = new ModpackSelection(project, version, minecraftFilter);
            main._coordinator.OpenModpackCreation();
        }
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsApplyingUpdate || HakoDialogs.IsBlockingOperationActive) { args.Cancel = true; return; }
        if (_closeConfirmed)
        {
            return;
        }

        args.Cancel = true;
        if (_closeRequested)
        {
            return;
        }

        _closeRequested = true;
        HakoDialogs.BeginWindowClose();
        try
        {
            if (RootNavigation.Visibility == Visibility.Visible
                && ShellFrame.Content is INavigationGuard guard
                && !await guard.ConfirmLeaveAsync())
            {
                return;
            }

            // The user may have started a copy while the page was saving its changes.
            if (HakoDialogs.IsBlockingOperationActive) return;
            _closeConfirmed = true;
            await App.ShutdownServicesAsync();
            Close();
        }
        finally
        {
            _closeRequested = false;
            if (!_closeConfirmed) HakoDialogs.EndWindowClose();
        }
    }

    private void Window_Activated(object sender, WindowActivatedEventArgs e)
    {
        var wasActive = _windowActive;
        _windowActive = e.WindowActivationState != WindowActivationState.Deactivated;
        if (!wasActive && _windowActive && ShellFrame.Content is InstanceProfilePage profilePage)
            profilePage.WindowReturned();
        UpdateSkinAvailability();
    }

    private void Window_VisibilityChanged(object sender, WindowVisibilityChangedEventArgs e)
    {
        _windowVisible = e.Visible;
        UpdateSkinAvailability();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs e)
    {
        if (e.DidVisibilityChange || e.DidPresenterChange)
        {
            _windowVisible = sender.IsVisible;
            UpdateSkinAvailability();
        }
    }

    private void Window_Closed(object sender, WindowEventArgs e)
    {
        _closed = true;
        HakoDialogs.CloseWindow();
        _windowActive = false;
        _windowVisible = false;
        _instancesRefresh.Stop();
        _coordinator.PropertyChanged -= Coordinator_PropertyChanged;
        _services.SkinPreview.AppearanceChanged -= SkinPreview_AppearanceChanged;
        _services.Store.InstancesChanged -= Store_InstancesChanged;
        _services.Updates.Coordinator.Changed -= Updates_Changed;
        HakoStrings.LanguageChanged -= Updates_Changed;
        AppWindow.Changed -= AppWindow_Changed;
        AppWindow.Closing -= AppWindow_Closing;
        _coordinator.CancelSignIn();
        _coordinator.Hako.CancelAttempt();
        UpdateSkinAvailability();
        _skinPreviewService.Dispose();
    }

    private void UpdateSkinAvailability()
    {
        if (ShellFrame.Content is not SettingsPage settingsPage)
        {
            return;
        }

        var settingsVisible = !_closed
            && _coordinator.Screen == LauncherScreen.Settings
            && RootNavigation.Visibility == Visibility.Visible;
        settingsPage.SetScreenVisible(settingsVisible);
        var windowVisible = !_closed && _windowVisible
            && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        settingsPage.SetWindowState(windowVisible, windowVisible && _windowActive);
    }

    private void UpdateNavigationLabels()
    {
        BuildsNavigationItem.Content = HakoStrings.Get("BuildsTitle");
        SettingsNavigationItem.Content = HakoStrings.Get("SettingsTitle");
        CreateNavigationItem.Content = HakoStrings.Get("CreateBuildButton");
        ToolTipService.SetToolTip(CreateNavigationItem, HakoStrings.Get("CreateBuildButton"));
        AccountNavigationItem.Content = _coordinator.Account?.MinecraftName
            ?? _coordinator.Account?.Gamertag
            ?? _coordinator.HakoSession?.Account.Username
            ?? HakoStrings.Get(_coordinator.IsGuest ? "GuestProfileTitle" : "ProfileTitle");
        UpdatePaneLength();
        _ = UpdateAccountIconAsync();
    }

    private void SkinPreview_AppearanceChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        // A saved skin changes the head; drop the shown one so it is loaded again.
        _accountIconProfileId = null;
        if (!_closed) _ = UpdateAccountIconAsync();
    });

    /// <summary>Shows the Minecraft head instead of the generic account icon once Minecraft is signed in.</summary>
    private async Task UpdateAccountIconAsync()
    {
        var profileId = _coordinator.Account is { MinecraftName.Length: > 0, MinecraftProfileId.Length: > 0 } account
            ? account.MinecraftProfileId
            : null;
        if (profileId == _accountIconProfileId) return;
        _accountIconProfileId = profileId;
        if (profileId is null)
        {
            AccountNavigationItem.Icon = new SymbolIcon(Symbol.Contact);
            return;
        }

        try
        {
            var skin = _services.PreviewOptions?.Mode == ProfilePreviewMode.Fixture
                ? await _services.SkinPreview.LoadFixtureAsync(profileId)
                : await _services.SkinPreview.LoadAsync(profileId, Guid.NewGuid());
            if (_closed || _accountIconProfileId != profileId) return;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(64, 64);
            using (var stream = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(bitmap.PixelBuffer))
            {
                var bgra = MinecraftSkinHeadBitmapConverter.ConvertStraightRgbaToPremultipliedBgra(RoundCorners(skin.HeadRgba));
                stream.Write(bgra, 0, bgra.Length);
            }

            bitmap.Invalidate();
            AccountNavigationItem.Icon = new ImageIcon { Source = bitmap };
        }
        catch (Exception)
        {
            // The generic icon stays when the skin cannot be loaded; the next account change retries.
            if (_accountIconProfileId == profileId) _accountIconProfileId = null;
        }
    }

    /// <summary>Clears the corners of a 64×64 RGBA head so the icon matches the rounded avatars.</summary>
    private static byte[] RoundCorners(byte[] rgba)
    {
        const int size = 64, radius = 12;
        var result = (byte[])rgba.Clone();
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var dx = Math.Max(0, Math.Max(radius - x, x - (size - 1 - radius)));
            var dy = Math.Max(0, Math.Max(radius - y, y - (size - 1 - radius)));
            if (dx * dx + dy * dy > radius * radius) result[(y * size + x) * 4 + 3] = 0;
        }

        return result;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);
}
