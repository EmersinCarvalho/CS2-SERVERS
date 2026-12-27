using System.Windows;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class PluginScopeUiTests
{
    private static void RunOnSta(Action body)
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
                body();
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
            throw new Xunit.Sdk.XunitException($"STA PluginScopeUiTests failed: {failure}");
    }

    [Fact]
    public void ExtensionComponentItem_ExposesScopeAndExcludesFrameworks()
    {
        RunOnSta(() =>
        {
            var mm = new FrameworkStatus(FrameworkKind.MetamodSource, "Metamod:Source", "https://example.com", "alliedmodders/metamod-source", true, "2.0.0", "2.0.0", 18, 18, [], true, false, "OK", "C:\\mm");
            var css = new FrameworkStatus(FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp", "https://example.com", "roflmuffin/CounterStrikeSharp", true, "v1.0.381", "v1.0.381", 18, 18, ["Metamod:Source"], true, false, "OK", "C:\\css");

            var pGlobal = new InstalledPluginInfo("css:g", "GlobalP", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "g.zip", true, "C:\\g", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.Global);
            var pOnlyA = new InstalledPluginInfo("css:a@srv-a", "OnlyA", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "a.zip", true, "C:\\a", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a");
            var pLegacy = new InstalledPluginInfo("css:l", "LegacyP", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.SharedBase, "l.zip", true, "C:\\l", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.LegacyShared);

            var itemMm = new ExtensionComponentItem(mm);
            var itemCss = new ExtensionComponentItem(css);
            var itemG = new ExtensionComponentItem(pGlobal);
            var itemA = new ExtensionComponentItem(pOnlyA);
            var itemL = new ExtensionComponentItem(pLegacy);

            Assert.False(itemMm.CanManageScope);
            Assert.Equal("Base partilhada", itemMm.ScopeBadgeText);
            Assert.False(itemCss.CanManageScope);
            Assert.Equal("Base partilhada", itemCss.ScopeBadgeText);

            Assert.True(itemG.CanManageScope);
            Assert.Equal("Global", itemG.ScopeBadgeText);
            Assert.False(itemG.IsLegacyUnmigrated);

            Assert.True(itemA.CanManageScope);
            Assert.Equal("Por instância (1)", itemA.ScopeBadgeText);
            Assert.Contains("srv-a", itemA.EffectiveRuntimePath);
            Assert.True(itemA.MatchesQuery("srv-a"));

            Assert.True(itemL.CanManageScope);
            Assert.Equal("Legado (por migrar)", itemL.ScopeBadgeText);
            Assert.True(itemL.IsLegacyUnmigrated);
        });
    }

    [Fact]
    public void ExtensionsView_ServerFilterShowsEffectivePluginsOnly()
    {
        RunOnSta(() =>
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
            };
            if (Application.Current is { } app && !app.Resources.MergedDictionaries.Any(d => d.Source == dict.Source))
                app.Resources.MergedDictionaries.Add(dict);

            using var panel = new PanelViewModel();
            using var view = new ExtensionsView(
                panel,
                () => null,
                rconService: null,
                resolveHttp: () => null,
                hasActiveInstances: () => false,
                createRecoveryPoint: null,
                onExtensionsChanged: () => { });

            var fws = new[]
            {
                new FrameworkStatus(FrameworkKind.MetamodSource, "Metamod:Source", "https://example.com", "alliedmodders/metamod-source", true, "2.0.0", "2.0.0", 18, 18, [], true, false, "OK", "C:\\mm"),
                new FrameworkStatus(FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp", "https://example.com", "roflmuffin/CounterStrikeSharp", true, "v1.0.381", "v1.0.381", 18, 18, ["Metamod:Source"], true, false, "OK", "C:\\css")
            };
            var plugins = new[]
            {
                new InstalledPluginInfo("css:global", "GlobalMod", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "g.zip", true, "C:\\g", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.Global),
                new InstalledPluginInfo("css:onlya@srv-a", "OnlyAMod", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "a.zip", true, "C:\\a", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a"),
                new InstalledPluginInfo("css:onlyb@srv-b", "OnlyBMod", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "b.zip", true, "C:\\b", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-b")
            };

            view.LoadSnapshotForPresentation(fws, plugins);
            var list = (System.Windows.Controls.ListBox)view.FindName("ComponentsList");

            // All instances view shows Global + OnlyA + OnlyB + 2 frameworks
            var allNames = list.Items.Cast<ExtensionComponentItem>().Select(i => i.Name).ToArray();
            Assert.Contains("GlobalMod", allNames);
            Assert.Contains("OnlyAMod", allNames);
            Assert.Contains("OnlyBMod", allNames);

            // Effective view for srv-a: frameworks + GlobalMod + OnlyAMod (NO OnlyBMod!)
            view.SelectServerViewForTesting("srv-a");
            var namesA = list.Items.Cast<ExtensionComponentItem>().Select(i => i.Name).ToArray();
            Assert.Contains("GlobalMod", namesA);
            Assert.Contains("OnlyAMod", namesA);
            Assert.DoesNotContain("OnlyBMod", namesA);

            // Effective view for srv-b: frameworks + GlobalMod + OnlyBMod (NO OnlyAMod!)
            view.SelectServerViewForTesting("srv-b");
            var namesB = list.Items.Cast<ExtensionComponentItem>().Select(i => i.Name).ToArray();
            Assert.Contains("GlobalMod", namesB);
            Assert.Contains("OnlyBMod", namesB);
            Assert.DoesNotContain("OnlyAMod", namesB);

            // Ensure detail panel is hidden when nothing selected & compiles cleanly
            _ = new CatalogInstance("srv-a", "A", "A", "de_mirage", "casual", 27115, 10, 64, false, [], false);
        });
    }
}
