using System.IO;
using System.Windows;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage154ModulesTests
{
    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    try { _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; }
                    catch (InvalidOperationException) { }
                }

                bool hasDesignSystem = Application.Current!.Resources.MergedDictionaries
                    .Any(d => d.Source?.OriginalString.Contains("DesignSystem.xaml", StringComparison.OrdinalIgnoreCase) == true);
                if (!hasDesignSystem)
                {
                    Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                    });
                }

                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Xunit.Sdk.XunitException($"STA Stage154 test failed: {failure}");
    }

    [Fact]
    public void PanelViewModel_TracksEmbeddedModuleSectionsAndSettingsMetadata()
    {
        using var vm = new PanelViewModel();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var expectedSections = new (NavSection Section, Func<bool> Flag, Func<string?> Tag, string Title)[]
        {
            (NavSection.Cs2Base, () => vm.IsCs2BaseActive, () => vm.Cs2BaseNavTag, "Base CS2 e SteamCMD"),
            (NavSection.MapsWorkshop, () => vm.IsMapsWorkshopActive, () => vm.MapsWorkshopNavTag, "Mapas e Steam Workshop"),
            (NavSection.Extensions, () => vm.IsExtensionsActive, () => vm.ExtensionsNavTag, "Plugins e Extensões"),
            (NavSection.Automations, () => vm.IsAutomationsActive, () => vm.AutomationsNavTag, "Automatizações e Agendador"),
            (NavSection.Backups, () => vm.IsBackupsActive, () => vm.BackupsNavTag, "Backups e Recuperação"),
            (NavSection.Settings, () => vm.IsSettingsActive, () => vm.SettingsNavTag, "Configurações")
        };

        foreach (var item in expectedSections)
        {
            vm.ActiveSection = item.Section;
            Assert.True(item.Flag(), $"Expected active flag for {item.Section}");
            Assert.Equal("Active", item.Tag());
            Assert.Equal(item.Title, vm.ActiveSectionTitle);
            Assert.False(string.IsNullOrWhiteSpace(vm.ActiveSectionSubtitle));
        }

        Assert.Contains(nameof(PanelViewModel.IsBackupsActive), changed);
        Assert.Contains(nameof(PanelViewModel.BackupsNavTag), changed);
        Assert.False(string.IsNullOrWhiteSpace(vm.AppVersionDisplayText));
        Assert.False(string.IsNullOrWhiteSpace(vm.ProfileDirectoryText));
    }

    [Fact]
    public void UiPreferences_ClampToBounds_PreservesModuleSectionsAndNormalizesServerDetail()
    {
        var workArea = new Rect(0, 0, 1600, 900);

        foreach (var section in new[]
        {
            NavSection.Cs2Base,
            NavSection.MapsWorkshop,
            NavSection.Extensions,
            NavSection.Automations,
            NavSection.Backups,
            NavSection.Settings
        })
        {
            var prefs = UiPreferences.Default with { ActiveSection = section };
            var clamped = UiPreferences.ClampToBounds(prefs, workArea);
            Assert.Equal(section, clamped.ActiveSection);
        }

        var detailPrefs = UiPreferences.Default with { ActiveSection = NavSection.ServerDetail };
        var normalized = UiPreferences.ClampToBounds(detailPrefs, workArea);
        Assert.Equal(NavSection.Servers, normalized.ActiveSection);
    }

    [Fact]
    public void InstallationPathStore_CachesAndInvalidatesSelectedRoot()
    {
        InstallationPathStore.InvalidateSelectedRootCache();
        string first = InstallationPathStore.SelectedRoot;
        string second = InstallationPathStore.SelectedRoot;
        Assert.Equal(first, second);
        Assert.False(string.IsNullOrWhiteSpace(first));

        InstallationPathStore.InvalidateSelectedRootCache();
        string third = InstallationPathStore.SelectedRoot;
        Assert.Equal(first, third);
    }

    [Fact]
    public void EmbeddedViews_InstantiateNavigateResizeAndDisposeCleanlyOnSta()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "CS2Servers_154_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(Path.Combine(tempRoot, "backups"));

        try
        {
            RunOnSta(() =>
            {
                using var panel = new PanelViewModel();
                var install = Installation.TryCreate(tempRoot, out _);
                var lifecycle = new InstanceLifecycleManager(() => install);
                var rotationStore = new MapRotationStore(tempRoot);
                var workshopService = new SteamWorkshopService();
                var artworkService = new MapArtworkService();
                var autoStore = new AutomationStore(tempRoot);
                using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
                var scheduler = new AutomationSchedulerService(
                    autoStore,
                    autoRecovery,
                    lifecycle,
                    () => install,
                    () => [],
                    () => true);
                var backupService = new BackupService(tempRoot, () => install, lifecycle, () => true);

                IModuleView[] views =
                [
                    new Cs2BaseView(() => null, () => { }),
                    new MapsWorkshopView(
                        panel,
                        () => install,
                        rotationStore,
                        null,
                        workshopService,
                        artworkService,
                        (_, _) => Task.CompletedTask,
                        () => new HashSet<string>(StringComparer.Ordinal)),
                    new ExtensionsView(
                        panel,
                        () => install,
                        null,
                        () => null,
                        () => false,
                        null,
                        () => { }),
                    new AutomationsView(
                        scheduler,
                        autoRecovery,
                        lifecycle,
                        () => [("lab-01", "Lab 01")],
                        () => true,
                        () => { }),
                    new BackupsView(
                        backupService,
                        scheduler,
                        () => [("lab-01", "Lab 01")],
                        () => true,
                        () => Task.CompletedTask,
                        () => { })
                ];

                foreach (var view in views)
                {
                    Assert.False(view.HasActiveOperation);
                    view.OnNavigatedTo();
                    view.ApplyResponsiveLayout(540, 480);
                    view.ApplyResponsiveLayout(1400, 900);
                    view.OnNavigatedFrom();
                    view.Dispose();
                }
            });
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ModernizedDialogs_InstantiateWithDesignSystemOnSta()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "CS2Servers_154_Dialogs_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            RunOnSta(() =>
            {
                var install = Installation.TryCreate(tempRoot, out _);
                string sampleCfg = Path.Combine(tempRoot, "sample.cfg");
                File.WriteAllText(sampleCfg, "sv_cheats 0\n");

                var backupService = new BackupService(tempRoot, () => install, null, () => true);

                Window[] windows =
                [
                    new AboutWindow(),
                    new FirstRunWindow(),
                    new DiagnosticsWindow(),
                    new PluginConfigEditorWindow(
                        install!,
                        new PluginConfigService(),
                        [new PluginConfigFileInfo(sampleCfg, "sample.cfg", PluginConfigFormat.Cfg, false)],
                        hasActiveInstances: false),
                    new AutomationTaskDialog(null, [("lab-01", "Lab 01")]),
                    new CreateBackupDialog(null, [("lab-01", "Lab 01")], tempRoot),
                    new RestoreBackupDialog(null, backupService, Path.Combine(tempRoot, "missing.zip")),
                    new InstanceEditor(ProfileStore.NewInstance(), editing: false, _ => Task.CompletedTask)
                ];

                foreach (var w in windows)
                {
                    Assert.NotNull(w.Content);
                    w.Measure(new Size(800, 600));
                    w.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
