using System.Windows;
using System.Windows.Controls;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage166DManagerUpdateUiTests
{
    private static void RunSta(Action action)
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
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static SelfUpdateStatusDto CreateStatus(
        SelfUpdateOperationState opState = SelfUpdateOperationState.Idle,
        SignatureStatus sigStatus = SignatureStatus.Valid,
        bool prodAuthenticated = false,
        string? availableVersion = null,
        bool canRollback = false,
        string? rollbackTarget = null,
        string? lastError = null,
        IReadOnlyList<string>? quarantined = null,
        IReadOnlyList<SelfUpdateHistoryEntryDto>? history = null) =>
        new(
            InstalledVersion: "2.1.0",
            InstallationDirectory: @"C:\Lab\App",
            AvailableVersion: availableVersion,
            Channel: UpdateChannel.Stable,
            OfficialOriginLabel: prodAuthenticated ? "https://github.com/org/cs2-servers/releases" : "Canal oficial de produção não configurado",
            IsProductionChannelAuthenticated: prodAuthenticated,
            Policy: SelfUpdatePolicy.CheckAndNotify,
            CheckIntervalHours: 6,
            SignatureStatus: sigStatus,
            OperationState: opState,
            PhaseMessage: $"Fase: {opState}",
            ReleaseNotes: availableVersion is null ? null : $"Notas da versão {availableVersion}",
            RequiresServerStop: false,
            LastCheckUtc: DateTimeOffset.UtcNow.AddMinutes(-15),
            NextCheckUtc: DateTimeOffset.UtcNow.AddHours(6),
            LastError: lastError,
            QuarantinedVersions: quarantined ?? [],
            CanRollback: canRollback,
            RollbackTargetVersion: rollbackTarget,
            History: history ?? [],
            LatestManifest: null);

    [Fact]
    public void ManagerUpdateView_RendersAllOperationalAndSignatureStates_AndBlocksAutomaticWithoutAuthenticatedChannel()
    {
        RunSta(() =>
        {
            var view = new ManagerUpdateView();

            var unauthAvailable = CreateStatus(
                opState: SelfUpdateOperationState.Available,
                sigStatus: SignatureStatus.ChannelNotConfigured,
                prodAuthenticated: false,
                availableVersion: "2.2.0");
            view.ApplyState(unauthAvailable, isWorkerConnected: true);

            Assert.Equal("Canal não configurado", ((TextBlock)view.FindName("SignatureBadgeText")).Text);
            Assert.Equal("Atualização disponível", ((TextBlock)view.FindName("OperationStateBadgeText")).Text);
            Assert.False(((ComboBoxItem)view.FindName("AutomaticPolicyItem")).IsEnabled);
            Assert.Equal(Visibility.Visible, ((TextBlock)view.FindName("ChannelPolicyNoticeText")).Visibility);
            // ChannelNotConfigured must prevent Download/Apply even if AvailableVersion is populated.
            Assert.False(((Button)view.FindName("DownloadBtn")).IsEnabled);
            Assert.False(((Button)view.FindName("ApplyBtn")).IsEnabled);

            var validPrepared = CreateStatus(
                opState: SelfUpdateOperationState.Prepared,
                sigStatus: SignatureStatus.Valid,
                prodAuthenticated: true,
                availableVersion: "2.2.0",
                canRollback: true,
                rollbackTarget: "2.0.0",
                history:
                [
                    new SelfUpdateHistoryEntryDto("2.1.0", "2.0.0", SelfUpdateOperationState.Completed, SignatureStatus.Valid, "Aplicada com sucesso", DateTimeOffset.UtcNow.AddDays(-1))
                ]);
            view.ApplyState(validPrepared, isWorkerConnected: true);

            Assert.Equal("Assinatura válida", ((TextBlock)view.FindName("SignatureBadgeText")).Text);
            Assert.Equal("Preparada", ((TextBlock)view.FindName("OperationStateBadgeText")).Text);
            Assert.True(((ComboBoxItem)view.FindName("AutomaticPolicyItem")).IsEnabled);
            Assert.Equal(Visibility.Collapsed, ((TextBlock)view.FindName("ChannelPolicyNoticeText")).Visibility);
            Assert.True(((Button)view.FindName("ApplyBtn")).IsEnabled);
            Assert.True(((Button)view.FindName("RollbackBtn")).IsEnabled);
            Assert.Equal(Visibility.Collapsed, ((TextBlock)view.FindName("HistoryEmptyText")).Visibility);

            var quarantinedAndRecovery = CreateStatus(
                opState: SelfUpdateOperationState.RecoveryRequired,
                sigStatus: SignatureStatus.UntrustedKey,
                prodAuthenticated: false,
                availableVersion: "2.2.1",
                lastError: "Worker não respondeu após arranque.",
                quarantined: ["2.2.1"]);
            view.ApplyState(quarantinedAndRecovery, isWorkerConnected: true);

            Assert.Equal("Chave não confiável", ((TextBlock)view.FindName("SignatureBadgeText")).Text);
            Assert.Equal("Recuperação pendente", ((TextBlock)view.FindName("OperationStateBadgeText")).Text);
            Assert.Equal(Visibility.Visible, ((Border)view.FindName("ErrorBanner")).Visibility);
            Assert.Equal(Visibility.Visible, ((Border)view.FindName("QuarantineBanner")).Visibility);
            Assert.True(((Button)view.FindName("ClearQuarantineBtn")).IsEnabled);
            Assert.False(((Button)view.FindName("DownloadBtn")).IsEnabled);
            Assert.False(((Button)view.FindName("ApplyBtn")).IsEnabled);

            var rolledBackInvalid = CreateStatus(
                opState: SelfUpdateOperationState.RolledBack,
                sigStatus: SignatureStatus.InvalidSignature,
                availableVersion: "2.2.2");
            view.ApplyState(rolledBackInvalid, isWorkerConnected: true);
            Assert.Equal("Assinatura inválida", ((TextBlock)view.FindName("SignatureBadgeText")).Text);
            Assert.Equal("Revertida", ((TextBlock)view.FindName("OperationStateBadgeText")).Text);
        });
    }

    [Fact]
    public void ManagerUpdateView_ResponsiveLayoutAndActionEvents_WorkAt800x600And1366x768()
    {
        RunSta(() =>
        {
            var view = new ManagerUpdateView();
            bool checkedNow = false;
            bool downloaded = false;
            string? appliedVer = null;
            bool cancelled = false;
            string? rolledBackTo = null;
            bool clearedQuarantine = false;
            SelfUpdateSettingsDto? savedSettings = null;

            view.CheckNowRequested += () => { checkedNow = true; return Task.CompletedTask; };
            view.DownloadRequested += () => { downloaded = true; return Task.CompletedTask; };
            view.ApplyRequested += v => { appliedVer = v; return Task.CompletedTask; };
            view.CancelRequested += () => { cancelled = true; return Task.CompletedTask; };
            view.RollbackRequested += v => { rolledBackTo = v; return Task.CompletedTask; };
            view.ClearQuarantineRequested += () => { clearedQuarantine = true; return Task.CompletedTask; };
            view.SettingsSaveRequested += s => { savedSettings = s; return Task.CompletedTask; };

            view.ApplyState(CreateStatus(
                opState: SelfUpdateOperationState.Available,
                sigStatus: SignatureStatus.Valid,
                prodAuthenticated: true,
                availableVersion: "2.2.0",
                canRollback: true,
                rollbackTarget: "2.0.0",
                quarantined: ["2.1.9"]), isWorkerConnected: true);

            // Narrow width (800x600 window interior < 680px): stacks ConfigCard and DetailsCard vertically
            view.Width = 520;
            view.Measure(new Size(520, 600));
            view.Arrange(new Rect(0, 0, 520, 600));
            view.UpdateLayout();
            var detailsCard = (Border)view.FindName("DetailsCard");
            Assert.Equal(1, Grid.GetRow(detailsCard));
            Assert.True(view.DesiredSize.Width <= 520.5);

            // Wide width (1366x768): two columns side by side
            view.Width = 1040;
            view.Measure(new Size(1040, 768));
            view.Arrange(new Rect(0, 0, 1040, 768));
            view.UpdateLayout();
            Assert.Equal(0, Grid.GetRow(detailsCard));
            Assert.Equal(2, Grid.GetColumn(detailsCard));

            ((Button)view.FindName("CheckNowBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)view.FindName("DownloadBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)view.FindName("ApplyBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)view.FindName("CancelBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)view.FindName("RollbackBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)view.FindName("ClearQuarantineBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((ComboBox)view.FindName("IntervalCombo")).SelectedIndex = 0; // 1h

            Assert.True(checkedNow);
            Assert.True(downloaded);
            Assert.Equal("2.2.0", appliedVer);
            Assert.True(cancelled);
            Assert.Equal("2.0.0", rolledBackTo);
            Assert.True(clearedQuarantine);
            Assert.NotNull(savedSettings);
            Assert.Equal(1, savedSettings!.CheckIntervalHours);
        });
    }

    [Fact]
    public void PanelViewModel_ApplySelfUpdateStatus_UpdatesSummaryAndResetsOnDisconnect()
    {
        var panel = new PanelViewModel();
        int notifications = 0;
        panel.SelfUpdateStatusUpdated += () => notifications++;

        panel.ApplySelfUpdateStatus(CreateStatus(
            opState: SelfUpdateOperationState.Available,
            sigStatus: SignatureStatus.Valid,
            availableVersion: "2.2.0"));

        Assert.Equal("v2.2.0 disponível", panel.ManagerUpdateSummaryText);
        Assert.NotNull(panel.LatestSelfUpdateStatus);
        Assert.Equal(1, notifications);

        panel.ApplyWorkerDisconnected("Ligação perdida");
        Assert.Null(panel.LatestSelfUpdateStatus);
        Assert.Equal("Worker desligado", panel.ManagerUpdateSummaryText);
        Assert.Equal(2, notifications);
    }
}
