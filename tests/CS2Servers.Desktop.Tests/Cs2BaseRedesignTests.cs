using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Cs2BaseRedesignTests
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

                SynchronizationContext.SetSynchronizationContext(
                    new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));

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

    [Fact]
    public void ProgressParser_LabelsDownloadPhaseExplicitlyAsTransferencia()
    {
        var dl = SteamCmdProgressSnapshot.ParseProgressMessage("SteamCMD a transferir: 42.5%");
        Assert.Equal(Cs2BaseOperationPhase.DownloadingBase, dl.Phase);
        Assert.True(dl.IsDownloadOnly);
        Assert.Equal("Transferência", dl.PhaseLabel);
        Assert.Equal(42.5, dl.Percent);
        Assert.Contains("Transferência", dl.ProgressCaption);
        Assert.Contains("fase", dl.ProgressCaption, StringComparison.OrdinalIgnoreCase);

        var val = SteamCmdProgressSnapshot.ParseProgressMessage("SteamCMD a validar: 88%");
        Assert.Equal(Cs2BaseOperationPhase.ValidatingFiles, val.Phase);
        Assert.False(val.IsDownloadOnly);
        Assert.Equal("Verificação de ficheiros", val.PhaseLabel);
        Assert.Equal(88, val.Percent);

        var prep = SteamCmdProgressSnapshot.ParseProgressMessage("A transferir e preparar SteamCMD…");
        Assert.Equal(Cs2BaseOperationPhase.PreparingSteamCmd, prep.Phase);
        Assert.Null(prep.Percent);
    }

    [Fact]
    public void ConsoleBuffer_GroupsRepetitiveProgressLinesWithoutLosingDiagnostics()
    {
        var buf = new SteamCmdConsoleBuffer(maxEntries: 50);
        var t0 = new DateTimeOffset(2026, 12, 21, 21, 0, 0, TimeSpan.Zero);

        buf.Append("A iniciar operação…", t0);
        buf.Append("SteamCMD a transferir: 10.0%", t0.AddSeconds(2));
        buf.Append("SteamCMD a transferir: 15.5%", t0.AddSeconds(4));
        buf.Append("SteamCMD a transferir: 24.0%", t0.AddSeconds(6));
        buf.Append("SteamCMD a validar: 50.0%", t0.AddSeconds(8));
        buf.Append("Falha: erro 0x6", t0.AddSeconds(10));

        Assert.Equal(4, buf.Entries.Count);
        Assert.Equal(2, buf.TotalCollapsedUpdates);
        Assert.Contains("24%", buf.Entries[1].DisplayText);
        Assert.Contains("3 atualizações agrupadas", buf.Entries[1].DisplayText);
        Assert.Contains("0x6", buf.Entries[3].DisplayText);

        var filtered = buf.Filter("0x6");
        Assert.Single(filtered);
        Assert.Contains("0x6", filtered[0]);

        Assert.Contains("Recolhida", buf.FormatSummary(isExpanded: false));
        Assert.Contains("Expandida", buf.FormatSummary(isExpanded: true));
    }

    [Fact]
    public void PresentationModel_EvaluatesAllSixCoreStatesTruthfully()
    {
        var safeReady = new BasePathSafetyAssessment(@"C:\V2\Lab", BasePathSafetyStatus.ReadyEmpty, false, true, [], "Pronta");
        var safeConfirmed = new BasePathSafetyAssessment(@"C:\V2\Lab", BasePathSafetyStatus.ConfirmedV2, true, true, [], "Confirmada");
        var v1Blocked = new BasePathSafetyAssessment(@"C:\CS2Manager\servidor", BasePathSafetyStatus.BlockedV1Path, false, false, [], "Bloqueada V1");

        // 1. Not started
        var notStarted = Cs2BasePresentationModel.Evaluate(
            safeReady,
            new InstallationInspection(@"C:\V2\Lab", false, false, false, false, null, 200L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, "Instalação ainda não verificada.", false),
            isInspecting: false, isOperating: false, activeProgress: null, isCancelling: false, invalidPathError: null);
        Assert.Equal("Não instalada", notStarted.PrimaryStatusTitle);
        Assert.Equal("A aguardar", notStarted.ExeBadgeLabel);
        Assert.Equal("A aguardar", notStarted.ManifestBadgeLabel);
        Assert.Equal(Cs2BaseStepStatus.Waiting, notStarted.Steps[3].Status);

        // 2. Active downloading
        var downloading = Cs2BasePresentationModel.Evaluate(
            safeConfirmed,
            new InstallationInspection(@"C:\V2\Lab", true, true, false, false, null, 200L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, "Em curso", false),
            isInspecting: false, isOperating: true,
            activeProgress: SteamCmdProgressSnapshot.ParseProgressMessage("SteamCMD a transferir: 37.5%"),
            isCancelling: false, invalidPathError: null);
        Assert.Equal("A transferir base CS2", downloading.PrimaryStatusTitle);
        Assert.True(downloading.ShowActiveOperationPanel);
        Assert.True(downloading.ShowCancelAction);
        Assert.True(downloading.LockPathControls);
        Assert.Equal("Transferência", downloading.ActivePhaseBadge);
        Assert.Equal("A aguardar", downloading.ExeBadgeLabel);
        Assert.Equal("A aguardar", downloading.ManifestBadgeLabel);
        Assert.Equal(Cs2BaseStepStatus.Active, downloading.Steps[1].Status);

        // 3. Cancelled
        var cancelled = Cs2BasePresentationModel.Evaluate(
            safeConfirmed,
            new InstallationInspection(@"C:\V2\Lab", true, true, false, false, null, 200L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, "Cancelada — Operação cancelada.", false),
            isInspecting: false, isOperating: false, activeProgress: null, isCancelling: false, invalidPathError: null);
        Assert.Equal("Operação cancelada", cancelled.PrimaryStatusTitle);
        Assert.Equal("Retomar instalação", cancelled.PrimaryActionLabel);
        Assert.Equal(Cs2BaseStepStatus.Completed, cancelled.Steps[0].Status);
        Assert.Equal(Cs2BaseStepStatus.Cancelled, cancelled.Steps[1].Status);

        // 4. Failed
        var failed = Cs2BasePresentationModel.Evaluate(
            safeConfirmed,
            new InstallationInspection(@"C:\V2\Lab", true, true, true, false, "27215354", 200L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024, "Falha — código 0x6.", false),
            isInspecting: false, isOperating: false, activeProgress: null, isCancelling: false, invalidPathError: null,
            lastObservedPhase: Cs2BaseOperationPhase.ValidatingFiles);
        Assert.Equal("Falha na operação", failed.PrimaryStatusTitle);
        Assert.True(failed.ShowInspectFailureAction);
        Assert.Equal(Cs2BaseStepStatus.Failed, failed.Steps[2].Status);

        // 5. Verified
        var verified = Cs2BasePresentationModel.Evaluate(
            safeConfirmed,
            new InstallationInspection(@"C:\V2\Lab", true, true, true, true, "27215354", 200L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024, "Concluída — Base verificada.", true),
            isInspecting: false, isOperating: false, activeProgress: null, isCancelling: false, invalidPathError: null);
        Assert.Equal("Base verificada", verified.PrimaryStatusTitle);
        Assert.Equal("Confirmado", verified.ExeBadgeLabel);
        Assert.Equal("Confirmado (27215354)", verified.ManifestBadgeLabel);
        Assert.All(verified.Steps, s => Assert.Equal(Cs2BaseStepStatus.Completed, s.Status));

        // 6. Protected V1 path (never verified even if files exist)
        var protectedState = Cs2BasePresentationModel.Evaluate(
            v1Blocked,
            new InstallationInspection(@"C:\CS2Manager\servidor", false, false, true, true, "27215354", 200L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, "Instalação ainda não verificada.", false),
            isInspecting: false, isOperating: false, activeProgress: null, isCancelling: false, invalidPathError: null);
        Assert.Equal("Caminho protegido", protectedState.PrimaryStatusTitle);
        Assert.False(protectedState.PrimaryActionEnabled);
        Assert.Equal("Presente", protectedState.ExeBadgeLabel);
        Assert.All(protectedState.Steps, s => Assert.Equal(Cs2BaseStepStatus.Blocked, s.Status));
    }

    [Fact]
    public void Cs2BaseView_ConsoleStartsCollapsed_FailureExpands_AndExtensionsLinksNavigate()
    {
        RunSta(() =>
        {
            bool openedExtensions = false;
            var view = new Cs2BaseView(() => null, () => { }, onOpenExtensions: () => openedExtensions = true);

            Assert.False(view.IsConsoleExpanded);
            var consolePanel = Assert.IsType<StackPanel>(view.FindName("ConsoleContentPanel"));
            Assert.Equal(Visibility.Collapsed, consolePanel.Visibility);

            var openExtBtn = Assert.IsType<Button>(view.FindName("OpenExtensionsBtn"));
            openExtBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(openedExtensions);

            openedExtensions = false;
            var mmBtn = Assert.IsType<Button>(view.FindName("MetamodLinkBtn"));
            mmBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(openedExtensions);

            var cssBtn = Assert.IsType<Button>(view.FindName("CssLinkBtn"));
            openedExtensions = false;
            cssBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(openedExtensions);

            var safe = new BasePathSafetyAssessment(@"C:\V2\Lab", BasePathSafetyStatus.ConfirmedV2, true, true, [], "Confirmada");
            var failedInfo = new InstallationInspection(@"C:\V2\Lab", true, true, false, false, null, 200L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, "Falha — teste.", false);
            view.ApplyStateForPreview(safe, failedInfo);

            var inspectFailureBtn = Assert.IsType<Button>(view.FindName("InspectFailureBtn"));
            Assert.Equal(Visibility.Visible, inspectFailureBtn.Visibility);
            inspectFailureBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.True(view.IsConsoleExpanded);
            Assert.Equal(Visibility.Visible, consolePanel.Visibility);
        });
    }

    [Fact]
    public void Cs2BaseView_ResponsiveLayout_HidesGlobalRightPanel_AndHandlesNarrowAndExpandedConsole()
    {
        RunSta(() =>
        {
            using var panel = new PanelViewModel();
            Assert.False(panel.HideGlobalRightPanel);
            panel.ActiveSection = NavSection.Cs2Base;
            Assert.True(panel.HideGlobalRightPanel);
            Assert.Equal("Base CS2 e SteamCMD", panel.ActiveSectionTitle);

            var view = new Cs2BaseView(() => null, () => { });
            var stepper = Assert.IsType<System.Windows.Controls.Primitives.UniformGrid>(view.FindName("StepperGrid"));
            var pathStorage = Assert.IsType<System.Windows.Controls.Primitives.UniformGrid>(view.FindName("PathStorageGrid"));
            var detailsExt = Assert.IsType<System.Windows.Controls.Primitives.UniformGrid>(view.FindName("DetailsExtensionsGrid"));

            // 1366x768 @ 100%, 125% (1093x614), 150% (911x512) & 800x600 @ 100%, 125% (640x480), 150% (533x400)
            double[] centralWidths = [1138, 865, 847, 736, 576, 469];
            foreach (double cw in centralWidths)
            {
                view.ApplyResponsiveLayout(cw, 500);
                view.SetConsoleExpanded(cw < 750);
                view.Measure(new Size(cw, 500));
                view.Arrange(new Rect(0, 0, cw, 500));
                view.UpdateLayout();

                Assert.True(view.ActualWidth <= cw + 1, $"Overflow at width {cw}: ActualWidth={view.ActualWidth}");
                if (cw >= 760)
                {
                    Assert.Equal(2, pathStorage.Columns);
                    Assert.Equal(2, detailsExt.Columns);
                }
                else
                {
                    Assert.Equal(1, pathStorage.Columns);
                    Assert.Equal(1, detailsExt.Columns);
                }

                if (cw >= 700)
                    Assert.Equal(4, stepper.Columns);
                else if (cw >= 430)
                    Assert.Equal(2, stepper.Columns);
                else
                    Assert.Equal(1, stepper.Columns);
            }
        });
    }
}
