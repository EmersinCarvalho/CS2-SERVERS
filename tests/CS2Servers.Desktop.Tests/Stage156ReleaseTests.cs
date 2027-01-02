using System.IO;
using System.Windows;
using CS2Servers.Core;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage156ReleaseTests
{
    [Fact]
    public void VersionMetadata_ReportsStableReleaseWithoutPreviewSuffix()
    {
        Assert.Equal("CS2 Servers V2", AppMetadata.ProductName);
        Assert.Equal("2.2.16", AppMetadata.Version);
        Assert.DoesNotContain("preview", AppMetadata.Version, StringComparison.OrdinalIgnoreCase);

        using var vm = new PanelViewModel();
        Assert.Contains("v2.2.16", vm.AppVersionDisplayText, StringComparison.Ordinal);
        Assert.DoesNotContain("preview", vm.AppVersionDisplayText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UiPreferencesStore_CreatesDefaultPreferencesOnUpgradeFrom200()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CS2Servers_156_Upgrade_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string prefsPath = Path.Combine(tempDir, "ui-preferences.json");

        try
        {
            var store = new UiPreferencesStore(prefsPath);
            Assert.False(File.Exists(prefsPath));

            var loaded = store.Load();
            Assert.Equal(UiPreferences.Default, loaded);

            store.Save(loaded);
            Assert.True(File.Exists(prefsPath));
            Assert.Equal(loaded, store.Load());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ControlsDictionary_RemovedUnusedInstanceItemAndKeepsCompatibilityAliases()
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

                var dict = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                };

                Assert.False(dict.Contains("InstanceItem"));
                Assert.True(dict.Contains("SuccessButton"));
                Assert.True(dict.Contains("EmptyStateBorder"));
                Assert.True(dict.Contains("Surface"));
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
            throw new Xunit.Sdk.XunitException($"STA Stage156 test failed: {failure}");
    }
}
