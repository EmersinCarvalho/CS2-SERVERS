using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Microsoft.Win32;

namespace CS2Servers.Desktop;

public partial class MainWindow : Window
{
    private readonly PanelViewModel panel = new();
    private readonly UiPreferencesStore uiPreferencesStore = new();
    private readonly Services.ModuleUiStateCache moduleUiStateCache = new();
    private bool userWantsSidebarCollapsed;
    private bool userWantsRightPanel = true;
    private bool userWantsStartMaximized;
    private bool? sidebarOverride;
    private bool? rightPanelOverride;
    private bool applyingStartupUiState;
    private SettingsSectionId activeSettingsSection = SettingsSectionId.General;
    private bool? settingsRightNavUserOverride;
    private bool settingsRightNavCollapsed;
    private readonly Dictionary<SettingsSectionId, Button> settingsNavButtons = [];

    public MainWindow()
    {
        var rawPrefs = uiPreferencesStore.Load();
        var (monitorWorkAreas, activeWorkArea) = WindowPlacementHelper.GetMonitorWorkAreas();
        var prefs = UiPreferences.ResolveStartupPlacement(rawPrefs, monitorWorkAreas, activeWorkArea);
        Width = prefs.Width;
        Height = prefs.Height;
        if (prefs.Left is double left && prefs.Top is double top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        if (prefs.IsMaximized)
            WindowState = WindowState.Maximized;

        userWantsSidebarCollapsed = prefs.IsSidebarCollapsed;
        userWantsRightPanel = prefs.IsRightPanelVisible;
        userWantsStartMaximized = prefs.StartMaximized;
        panel.ActiveSection = prefs.ActiveSection;
        panel.DashboardViewMode = prefs.DashboardViewMode;
        panel.DashboardStatusFilter = prefs.DashboardStatusFilter;
        panel.DashboardSortMode = prefs.DashboardSortMode;

        InitializeComponent();
        applyingStartupUiState = true;
        try
        {
            StartMaximizedCheckBox.IsChecked = userWantsStartMaximized;
        }
        finally
        {
            applyingStartupUiState = false;
        }
        if (CS2Servers.Core.AppMetadata.IsUiPreview)
            Title += " · Preview 2.2.12";
        InitializeSettingsNavigation();
        InitializeLifecycle();
        DataContext = panel;
        ArrangePanel();
        SizeChanged += (_, _) => ArrangePanel();
        ContentHost.SizeChanged += (_, _) => UpdateServerDetailGridHeight();
        ContentRendered += FirstRender;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            SaveUiPreferences();
            DisposeModuleViews();
            panel.Dispose();
            DisposeLifecycle();
        };
    }

    private async void FirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= FirstRender;
        EnsureModuleForSection(panel.ActiveSection)?.OnNavigatedTo();
        _ = RefreshCs2BaseSummaryAsync();
        await RunProfile(async () => { snapshot = await store.ReadAsync(); ShowProfile(); });
    }

    private async void UseDemo(object sender, RoutedEventArgs e)
    {
        ContentRendered -= FirstRender;
        editingProfile = false;
        panel.AccessModeText = "Só de leitura · Demonstração";
        panel.SystemHealthSummaryText = "Demonstração";
        InstanceTabs.SelectedIndex = 0;
        await panel.UseDemoAsync();
        panel.AddActivity("Modo demonstração carregado.", "Sistema");
        if (panel.ActiveSection == NavSection.Settings)
            panel.ActiveSection = NavSection.Dashboard;
    }

    private async void OpenCatalog(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Abrir catálogo",
            Filter = "Catálogo JSON (*.json)|*.json|Todos os ficheiros (*.*)|*.*",
            AddToRecent = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            ContentRendered -= FirstRender;
            editingProfile = false;
            panel.AccessModeText = "Só de leitura · importar para editar";
            panel.SystemHealthSummaryText = "Só de leitura";
            InstanceTabs.SelectedIndex = 0;
            await panel.OpenAsync(dialog.FileName);
            panel.AddActivity($"Catálogo aberto: {System.IO.Path.GetFileName(dialog.FileName)}.", "Catálogo");
            panel.ActiveSection = NavSection.Servers;
            ArrangePanel();
        }
    }

    private void ShowDiagnostics(object sender, RoutedEventArgs e)
    {
        new DiagnosticsWindow { Owner = this, DataContext = panel }.ShowDialog();
    }

    private void NavigateToDashboard(object sender, RoutedEventArgs e) => NavigateToSection(NavSection.Dashboard);

    private void NavigateToServers(object sender, RoutedEventArgs e) => NavigateToSection(NavSection.Servers);

    private void NavigateToSettings(object sender, RoutedEventArgs e)
    {
        NavigateToSection(NavSection.Settings);
        SyncGovernanceControlsFromPanel();
        _ = RefreshCs2BaseSummaryAsync();
    }

    internal void NavigateToSection(NavSection target)
    {
        var previousSection = panel.ActiveSection;
        if (previousSection == NavSection.Settings && target != NavSection.Settings && !ConfirmLeaveSettingsIfDirty())
            return;

        var previous = GetModuleViewForSection(previousSection);
        panel.ActiveSection = target;
        var next = EnsureModuleForSection(target);
        if (!ReferenceEquals(previous, next))
        {
            if (previous is not null)
            {
                previous.SaveUiState(moduleUiStateCache);
                previous.OnNavigatedFrom();
                if (!previous.HasActiveOperation)
                    ReleaseModuleSection(previousSection);
            }
            next?.OnNavigatedTo();
        }
        else if (next is not null)
        {
            next.OnNavigatedTo();
        }
        ArrangePanel();
        if (target == NavSection.Dashboard)
            _ = SyncUpdatesAcrossAppAsync();
    }

    private void ReleaseModuleSection(NavSection section)
    {
        var view = GetModuleViewForSection(section);
        view?.Dispose();
        switch (section)
        {
            case NavSection.Cs2Base: Cs2BaseHost.Content = null; break;
            case NavSection.MapsWorkshop: MapsWorkshopHost.Content = null; break;
            case NavSection.Extensions: ExtensionsHost.Content = null; break;
            case NavSection.Automations: AutomationsHost.Content = null; break;
            case NavSection.Backups: BackupsHost.Content = null; break;
            case NavSection.History: HistoryHost.Content = null; break;
            case NavSection.Integrations: IntegrationsHost.Content = null; break;
        }
    }

    private void TryReleaseInactiveModule(NavSection section)
    {
        if (panel.ActiveSection == section) return;
        var view = GetModuleViewForSection(section);
        if (view is null || view.HasActiveOperation) return;
        view.SaveUiState(moduleUiStateCache);
        ReleaseModuleSection(section);
    }

    private T AttachModuleLifecycle<T>(NavSection section, T view) where T : class, IModuleView
    {
        view.RestoreUiState(moduleUiStateCache);
        view.ActiveOperationCompleted += () => Dispatcher.BeginInvoke(() => TryReleaseInactiveModule(section));
        return view;
    }

    private IEnumerable<IModuleView> EnumerateInstantiatedModuleViews()
    {
        if (Cs2BaseHost.Content is IModuleView b) yield return b;
        if (MapsWorkshopHost.Content is IModuleView m) yield return m;
        if (ExtensionsHost.Content is IModuleView ext) yield return ext;
        if (AutomationsHost.Content is IModuleView auto) yield return auto;
        if (BackupsHost.Content is IModuleView bk) yield return bk;
        if (HistoryHost.Content is IModuleView hist) yield return hist;
        if (IntegrationsHost.Content is IModuleView integ) yield return integ;
    }

    private IModuleView? GetModuleViewForSection(NavSection section) => section switch
    {
        NavSection.Cs2Base => Cs2BaseHost.Content as IModuleView,
        NavSection.MapsWorkshop => MapsWorkshopHost.Content as IModuleView,
        NavSection.Extensions => ExtensionsHost.Content as IModuleView,
        NavSection.Automations => AutomationsHost.Content as IModuleView,
        NavSection.Backups => BackupsHost.Content as IModuleView,
        NavSection.History => HistoryHost.Content as IModuleView,
        NavSection.Integrations => IntegrationsHost.Content as IModuleView,
        _ => null
    };

    private IModuleView? EnsureModuleForSection(NavSection section)
    {
        switch (section)
        {
            case NavSection.Cs2Base:
                if (Cs2BaseHost.Content is not Cs2BaseView baseView)
                {
                    baseView = AttachModuleLifecycle(NavSection.Cs2Base, new Cs2BaseView(
                        () => sharedAutomationHttp,
                        () =>
                        {
                            _ = RefreshCs2BaseSummaryAsync();
                            _ = SyncUpdatesAcrossAppAsync();
                            _ = RefreshPersistedActivityFeedAsync();
                        },
                        onOpenExtensions: () => NavigateToSection(NavSection.Extensions)));
                    Cs2BaseHost.Content = baseView;
                }
                return baseView;
            case NavSection.MapsWorkshop:
                if (MapsWorkshopHost.Content is not MapsWorkshopView mapsView)
                {
                    mapsView = AttachModuleLifecycle(NavSection.MapsWorkshop, new MapsWorkshopView(
                        panel,
                        () => CS2Servers.Core.Operations.Installation.TryCreate(Services.InstallationPathStore.SelectedRoot, out _),
                        rotationStore,
                        rconService,
                        sharedWorkshopService!,
                        panel.ArtworkService,
                        SetInitialMapForInstanceAsync,
                        GetActiveInstanceMaps,
                        saved => lifecycle?.RefreshRotation(saved.InstanceId, saved),
                        () =>
                        {
                            _ = RefreshWorkshopArtworkListAsync();
                            _ = SyncUpdatesAcrossAppAsync();
                        }));
                    MapsWorkshopHost.Content = mapsView;
                }
                return mapsView;
            case NavSection.Extensions:
                if (ExtensionsHost.Content is not ExtensionsView extView)
                {
                    extView = AttachModuleLifecycle(NavSection.Extensions, new ExtensionsView(
                        panel,
                        () => CS2Servers.Core.Operations.Installation.TryCreate(Services.InstallationPathStore.SelectedRoot, out _),
                        rconService,
                        () => sharedAutomationHttp,
                        () => panel.VisibleInstances.Any(v => v.IsProfileMode && v.LifecycleState is
                            CS2Servers.Core.Operations.InstanceLifecycleState.StartRequested or
                            CS2Servers.Core.Operations.InstanceLifecycleState.ProcessCreated or
                            CS2Servers.Core.Operations.InstanceLifecycleState.Ready or
                            CS2Servers.Core.Operations.InstanceLifecycleState.Stopping),
                        async (trigger, comps) =>
                        {
                            if (backupService is not null)
                                await backupService.CreateRecoveryPointAsync(trigger, comps);
                        },
                        () =>
                        {
                            _ = SyncUpdatesAcrossAppAsync();
                            _ = RefreshPersistedActivityFeedAsync();
                        },
                        sharedPluginService,
                        sharedFrameworkService,
                        pluginAutoUpdate,
                        maintenanceOrchestrator,
                        sendRconCommand: async (id, port, cmd, ct) =>
                        {
                            if (workerModeActive && workerBridge is not null)
                            {
                                var resp = await workerBridge.SendRconAsync(id, cmd, ct);
                                if (!resp.Succeeded)
                                    throw new InvalidOperationException(resp.ErrorMessage ?? $"Falha ao executar '{cmd}' via Worker RCON.");
                                return resp.Lines ?? [];
                            }
                            if (rconService is null)
                                throw new InvalidOperationException("Serviço RCON indisponível.");
                            return await rconService.SendCommandAsync(id, port, cmd, ct);
                        },
                        resolveInstallationError: () =>
                        {
                            _ = CS2Servers.Core.Operations.Installation.TryCreate(Services.InstallationPathStore.SelectedRoot, out string? err);
                            return err;
                        },
                        onOpenCs2Base: () => NavigateToSection(NavSection.Cs2Base)));
                    extView.BusyStateChanged += busy => Dispatcher.BeginInvoke(() =>
                    {
                        ExtHeaderAddPluginBtn.IsEnabled = !busy;
                        ExtHeaderCheckUpdatesBtn.IsEnabled = !busy;
                        panel.IsCheckingUpdates = busy;
                    });
                    ExtensionsHost.Content = extView;
                }
                return extView;
            case NavSection.Automations:
                if (AutomationsHost.Content is not AutomationsView autoView &&
                    automationScheduler is not null && autoRecovery is not null)
                {
                    autoView = AttachModuleLifecycle(NavSection.Automations, new AutomationsView(
                        automationScheduler,
                        autoRecovery,
                        lifecycle,
                        () => panel.VisibleInstances
                            .Where(v => v.IsProfileMode)
                            .Select(v => (v.Data.Id, v.Data.Name))
                            .ToArray(),
                        () => editingProfile,
                        () =>
                        {
                            _ = RefreshPersistedActivityFeedAsync();
                            _ = RefreshSelectedInstanceContextAsync();
                        },
                        maintenanceOrchestrator,
                        centralUpdateCoordinator,
                        workerBridge,
                        () => workerModeActive));
                    AutomationsHost.Content = autoView;
                }
                return AutomationsHost.Content as IModuleView;
            case NavSection.Backups:
                if (BackupsHost.Content is not BackupsView bkView && backupService is not null)
                {
                    bkView = AttachModuleLifecycle(NavSection.Backups, new BackupsView(
                        backupService,
                        automationScheduler,
                        () => panel.VisibleInstances
                            .Where(v => v.IsProfileMode)
                            .Select(v => (v.Data.Id, v.Data.Name))
                            .ToArray(),
                        () => editingProfile,
                        async () =>
                        {
                            if (editingProfile)
                            {
                                snapshot = await store.ReadAsync();
                                ShowProfile();
                            }
                        },
                        () =>
                        {
                            _ = RefreshPersistedActivityFeedAsync();
                            _ = RefreshSelectedInstanceContextAsync();
                        },
                        workerBridge,
                        () => workerModeActive));
                    BackupsHost.Content = bkView;
                }
                return BackupsHost.Content as IModuleView;
            case NavSection.History:
                if (HistoryHost.Content is not HistoryView histView)
                {
                    histView = AttachModuleLifecycle(NavSection.History, new HistoryView(
                        QueryUnifiedHistoryFromHostAsync,
                        ExportUnifiedHistoryFromHostAsync,
                        SaveHistoryExportToFile));
                    HistoryHost.Content = histView;
                }
                return HistoryHost.Content as IModuleView;
            case NavSection.Integrations:
                if (IntegrationsHost.Content is not IntegrationsView integView)
                {
                    integView = AttachModuleLifecycle(NavSection.Integrations, CreateIntegrationsView());
                    IntegrationsHost.Content = integView;
                }
                return IntegrationsHost.Content as IModuleView;
            default:
                return null;
        }
    }

    private void DisposeModuleViews()
    {
        foreach (var view in EnumerateInstantiatedModuleViews())
            view.Dispose();
        Cs2BaseHost.Content = null;
        MapsWorkshopHost.Content = null;
        ExtensionsHost.Content = null;
        AutomationsHost.Content = null;
        BackupsHost.Content = null;
        HistoryHost.Content = null;
        IntegrationsHost.Content = null;
    }

    private void BackFromServerDetail(object sender, RoutedEventArgs e)
    {
        panel.ReturnFromServerDetail();
        ArrangePanel();
    }

    private void ManageInstanceFromDashboard(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstanceViewModel instance })
            OpenDetailForInstance(instance);
    }

    private void ManageSelectedFromServers(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is not null)
            OpenDetailForInstance(panel.Selected);
    }

    private void InstancesDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Instances.SelectedItem is InstanceViewModel vm)
            OpenDetailForInstance(vm);
    }

    private void OpenDetailForInstance(InstanceViewModel instance)
    {
        var origin = panel.ActiveSection == NavSection.ServerDetail
            ? panel.ServerDetailReturnSection
            : panel.ActiveSection;
        if (origin == NavSection.Settings)
            origin = NavSection.Servers;
        panel.OpenServerDetail(instance, origin);
        _ = RefreshSelectedInstanceContextAsync();
        ArrangePanel();
    }

    private void OpenDetailMoreMenu(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
        {
            ConfigureDetailContextMenu(btn);
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void OnDetailMoreMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
            ConfigureDetailContextMenu(btn);
    }

    private void ConfigureDetailContextMenu(Button btn)
    {
        btn.ContextMenu!.DataContext = panel.Selected;
        btn.ContextMenu.PlacementTarget = btn;
        btn.ContextMenu.Placement = PlacementMode.Bottom;
        btn.ContextMenu.HorizontalOffset = -6;
        btn.ContextMenu.VerticalOffset = 0;
    }

    private void CreateInstanceFromDashboard(object sender, RoutedEventArgs e)
    {
        CreateInstance(sender, e);
    }

    private void SetDashboardGridView(object sender, RoutedEventArgs e) =>
        panel.DashboardViewMode = DashboardViewMode.Grid;

    private void SetDashboardListView(object sender, RoutedEventArgs e) =>
        panel.DashboardViewMode = DashboardViewMode.List;

    private void ClearDashboardFilters(object sender, RoutedEventArgs e)
    {
        panel.DashboardQuery = "";
        panel.DashboardStatusFilter = DashboardStatusFilter.All;
        panel.DashboardSortMode = DashboardSortMode.Name;
    }

    private void CardManageRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            OpenDetailForInstance(vm);
    }

    private async void CardStartRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            await StartInstanceByIdAsync(vm.Data.Id);
    }

    private async void CardStopRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            await StopInstanceByIdAsync(vm.Data.Id);
    }

    private async void CardRestartRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            await RestartInstanceByIdAsync(vm.Data.Id);
    }

    private async void CardEditRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            await EditInstanceByIdAsync(vm.Data.Id);
    }

    private void CardCopyConnectRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            CopyLocalConnectionFor(vm);
    }

    private void CardMapsRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            OpenMapsWorkshopFor(vm);
    }

    private async void CardArchiveRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is InstanceViewModel vm)
            await ArchiveInstanceByIdAsync(vm.Data.Id);
    }

    private async void ListCardStartClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstanceViewModel vm })
            await StartInstanceByIdAsync(vm.Data.Id);
    }

    private async void ListCardStopClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstanceViewModel vm })
            await StopInstanceByIdAsync(vm.Data.Id);
    }

    private async void ListCardRestartClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstanceViewModel vm })
            await RestartInstanceByIdAsync(vm.Data.Id);
    }

    private async void CheckUpdatesNowClick(object sender, RoutedEventArgs e) =>
        await CheckUpdatesNowAsync();

    private void OpenMaintenanceCenterClick(object sender, RoutedEventArgs e)
    {
        NavigateToSection(NavSection.Automations);
        if (AutomationsHost.Content is AutomationsView autoView)
            autoView.SelectTab("AutoTabMaintenance");
    }

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        userWantsSidebarCollapsed = !panel.IsSidebarCollapsed;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        sidebarOverride = w < 920 ? userWantsSidebarCollapsed : null;
        ArrangePanel();
    }

    private void ToggleRightPanel(object sender, RoutedEventArgs e)
    {
        if (panel.IsExtensionsActive) return;
        userWantsRightPanel = !panel.IsRightPanelVisible;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        rightPanelOverride = w < 1100 ? userWantsRightPanel : null;
        ArrangePanel();
    }

    private void AddPluginFromHeader(object sender, RoutedEventArgs e) =>
        (EnsureModuleForSection(NavSection.Extensions) as ExtensionsView)?.TriggerAddPlugin();

    private void CheckExtensionsUpdatesFromHeader(object sender, RoutedEventArgs e) =>
        (EnsureModuleForSection(NavSection.Extensions) as ExtensionsView)?.TriggerCheckAllUpdates();

    private void AddSiteFromHeader(object sender, RoutedEventArgs e) =>
        (EnsureModuleForSection(NavSection.Integrations) as IntegrationsView)?.TriggerAddSite();

    private void OnStartMaximizedChanged(object sender, RoutedEventArgs e)
    {
        if (applyingStartupUiState) return;
        userWantsStartMaximized = StartMaximizedCheckBox.IsChecked == true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        System.Windows.Media.TextOptions.SetTextFormattingMode(
            this,
            newDpi.DpiScaleX >= 1.5 ? System.Windows.Media.TextFormattingMode.Ideal : System.Windows.Media.TextFormattingMode.Display);
        ArrangePanel();
    }

    private void ResetUiLayout(object sender, RoutedEventArgs e)
    {
        userWantsSidebarCollapsed = false;
        userWantsRightPanel = true;
        userWantsStartMaximized = false;
        applyingStartupUiState = true;
        try { StartMaximizedCheckBox.IsChecked = false; }
        finally { applyingStartupUiState = false; }
        sidebarOverride = null;
        rightPanelOverride = null;
        panel.DashboardViewMode = DashboardViewMode.Grid;
        panel.DashboardStatusFilter = DashboardStatusFilter.All;
        panel.DashboardSortMode = DashboardSortMode.Name;
        var adaptive = UiPreferences.ComputeAdaptiveDefault(
            WindowPlacementHelper.GetCurrentMonitorWorkArea(this),
            startMaximizedPreference: false);
        if (WindowState == WindowState.Maximized && !adaptive.IsMaximized)
            WindowState = WindowState.Normal;
        Width = adaptive.Width;
        Height = adaptive.Height;
        if (adaptive.Left is double l && adaptive.Top is double t)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
        }
        if (adaptive.IsMaximized)
            WindowState = WindowState.Maximized;
        ArrangePanel();
        panel.AddActivity("Layout da interface reposto para os valores predefinidos.", "Interface");
    }

    private void SaveUiPreferences()
    {
        bool maximized = WindowState == WindowState.Maximized;
        double w = maximized && RestoreBounds.Width > 0 ? RestoreBounds.Width : (ActualWidth > 0 ? ActualWidth : Width);
        double h = maximized && RestoreBounds.Height > 0 ? RestoreBounds.Height : (ActualHeight > 0 ? ActualHeight : Height);
        double? left = maximized && !RestoreBounds.IsEmpty && double.IsFinite(RestoreBounds.Left) ? RestoreBounds.Left : (double.IsFinite(Left) ? Left : null);
        double? top = maximized && !RestoreBounds.IsEmpty && double.IsFinite(RestoreBounds.Top) ? RestoreBounds.Top : (double.IsFinite(Top) ? Top : null);
        var sectionToSave = panel.ActiveSection == NavSection.ServerDetail
            ? panel.ServerDetailReturnSection
            : panel.ActiveSection;
        var prefs = UiPreferences.ClampToBounds(
            new UiPreferences(
                w,
                h,
                maximized,
                userWantsSidebarCollapsed,
                userWantsRightPanel,
                sectionToSave,
                panel.DashboardViewMode,
                panel.DashboardStatusFilter,
                panel.DashboardSortMode,
                left,
                top,
                userWantsStartMaximized,
                UiPreferences.CurrentLayoutVersion),
            WindowPlacementHelper.GetCurrentMonitorWorkArea(this));
        uiPreferencesStore.Save(prefs);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (busy) { e.Handled = true; return; }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            if (panel.IsDashboardActive)
            {
                DashSearchBox.Focus();
                DashSearchBox.SelectAll();
            }
            else if (panel.IsServerDetailActive)
            {
                InstanceTabs.SelectedIndex = 1;
            }
            else if (panel.IsExtensionsActive)
            {
                (ExtensionsHost.Content as ExtensionsView)?.FocusSearchBox();
            }
            else if (panel.IsSettingsActive)
            {
                SettingsSearchBox.Focus();
                SettingsSearchBox.SelectAll();
            }
            else if (panel.IsCs2BaseActive)
            {
                (Cs2BaseHost.Content as Cs2BaseView)?.FocusConsoleSearchBox();
            }
            else
            {
                if (!panel.IsServersActive)
                {
                    panel.ActiveSection = NavSection.Servers;
                    ArrangePanel();
                }
                Search.Focus();
                Search.SelectAll();
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
            OpenCatalog(sender, e);
        else if (e.Key == Key.Escape && Search.IsKeyboardFocused)
            Search.Clear();
        else if (e.Key == Key.Escape && DashSearchBox.IsKeyboardFocused)
            DashSearchBox.Clear();
        else if (e.Key == Key.Escape && SettingsSearchBox.IsKeyboardFocused)
            SettingsSearchBox.Clear();
        else if (e.Key == Key.Down && Search.IsKeyboardFocused && panel.Selected is not null)
        {
            Instances.ScrollIntoView(panel.Selected);
            Instances.UpdateLayout();
            (Instances.ItemContainerGenerator.ContainerFromItem(panel.Selected) as ListBoxItem)?.Focus();
        }
        else
            return;

        e.Handled = true;
    }

    private void ArrangePanel()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(w) || w <= 0) w = UiPreferences.DefaultWidth;
        if (double.IsNaN(h) || h <= 0) h = UiPreferences.DefaultHeight;

        if (w >= 920) sidebarOverride = null;
        if (w >= 1100) rightPanelOverride = null;

        bool collapseSidebar = sidebarOverride ?? (userWantsSidebarCollapsed || w < 920);
        bool showRight = !panel.HideGlobalRightPanel && (rightPanelOverride ?? (userWantsRightPanel && w >= 1100));

        panel.IsSidebarCollapsed = collapseSidebar;
        SidebarColumn.Width = collapseSidebar ? new GridLength(64) : new GridLength(228);

        panel.IsRightPanelVisible = showRight;
        RightContextPanel.Visibility = showRight ? Visibility.Visible : Visibility.Collapsed;
        double rightW = showRight ? (w >= 1440 ? 296 : 272) : 0;
        RightPanelColumn.Width = new GridLength(rightW);
        RightContextStack.Margin = w >= 1440 ? new Thickness(16) : new Thickness(14);

        double centralWidth = Math.Max(320, w - (collapseSidebar ? 64 : 228) - rightW);
        bool compactCentral = centralWidth < 720 || h < 620;

        TopHeaderBar.Padding = compactCentral ? new Thickness(14, 0, 14, 0) : new Thickness(20, 0, 20, 0);
        HeaderAccessBadge.Visibility = !panel.IsDashboardActive && centralWidth < 600 ? Visibility.Collapsed : Visibility.Visible;
        HeaderSubtitle.Visibility = panel.IsDashboardActive || panel.HideGlobalRightPanel || h < 640 || centralWidth < 580 ? Visibility.Collapsed : Visibility.Visible;
        bool compactHeader = centralWidth < 540;
        DashboardNewServerBtn.Content = compactHeader ? "Novo" : "Novo servidor";
        ExtHeaderAddPluginBtn.Content = centralWidth < 680 ? "Adicionar" : "Adicionar plugin";
        ExtHeaderCheckUpdatesBtn.Content = centralWidth < 680 ? "Verificar" : "Verificar atualizações";
        DockPanel.SetDock(HeaderTitle, compactHeader ? Dock.Top : Dock.Left);
        HeaderDemoBadge.Margin = compactHeader ? new Thickness(0, 1, 0, 0) : new Thickness(10, 0, 0, 0);
        HeaderArchiveBtn.Visibility = centralWidth < 540 ? Visibility.Collapsed : Visibility.Visible;
        HeaderRestoreBtn.Visibility = centralWidth < 540 ? Visibility.Collapsed : Visibility.Visible;
        ContentHost.Margin = compactCentral ? new Thickness(12, 10, 12, 10) : new Thickness(18, 16, 18, 16);

        DashboardKpiGrid.Columns = centralWidth < 440 ? 1 : (centralWidth < 720 ? 2 : 4);
        DashOpsKpiGrid.Columns = DashboardKpiGrid.Columns;
        NotificationCenterOverlay.Width = Math.Min(440, Math.Max(280, centralWidth - 16));
        panel.DashboardColumns = centralWidth >= 1220 ? 4 : (centralWidth >= 820 ? 3 : (centralWidth >= 540 ? 2 : 1));
        DashSearchBox.Width = compactCentral ? 190 : 250;

        panel.DetailKpiColumns = centralWidth < 460 ? 1 : (centralWidth < 660 ? 2 : 4);
        panel.DetailOverviewColumns = centralWidth < 760 ? 1 : 2;
        panel.DetailSettingsColumns = centralWidth < 760 ? 1 : 2;
        bool twoColGeneral = centralWidth >= 760;
        SettingsCardsGrid.Columns = twoColGeneral ? 2 : 1;
        SettingsCardGeneral1.Margin = twoColGeneral ? new Thickness(0, 0, 6, 0) : new Thickness(0, 0, 0, 12);
        SettingsCardGeneral2.Margin = twoColGeneral ? new Thickness(6, 0, 0, 0) : new Thickness(0);
        bool stackAboutActions = centralWidth < 600;
        DockPanel.SetDock(SettingsAboutActionsPanel, stackAboutActions ? Dock.Bottom : Dock.Right);
        SettingsAboutActionsPanel.Margin = stackAboutActions ? new Thickness(0, 10, 0, 0) : new Thickness(12, 0, 0, 0);
        UpdateSettingsRightNavLayout(centralWidth);
        double settingsBodyW = Math.Max(260, centralWidth - (settingsRightNavCollapsed ? 54 : 220) - 14);
        SettingsGovernanceControl.ApplyResponsiveLayout(settingsBodyW);

        SearchBox.Height = compactCentral ? 34 : 38;
        InstanceName.FontSize = compactCentral ? 19 : 24;
        UpdateServerDetailGridHeight();

        double hostH = ContentHost.ActualHeight > 0
            ? ContentHost.ActualHeight
            : Math.Max(420, h - TopHeaderBar.Height - ContentHost.Margin.Top - ContentHost.Margin.Bottom - 36);
        GetModuleViewForSection(panel.ActiveSection)?.ApplyResponsiveLayout(centralWidth, hostH);
    }

    private void UpdateServerDetailGridHeight()
    {
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(h) || h <= 0) h = UiPreferences.DefaultHeight;
        double hostH = ContentHost.ActualHeight > 0
            ? ContentHost.ActualHeight
            : Math.Max(420, h - TopHeaderBar.Height - ContentHost.Margin.Top - ContentHost.Margin.Bottom - 36);
        ServerDetailGrid.Height = Math.Max(620, hostH);
    }
}
