using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Desktop.Services;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage138StabilityTests
{
    [Fact]
    public void SanitizeDiagnosticText_RedactsCredentialsAndSecrets()
    {
        string raw = "Failure running cmd with rcon_password \"SuperSecret123!\" and sv_setsteamaccount \"TOKEN_ABC\" and {\"rconPassword\":\"SecretJson\"}";
        string safe = App.SanitizeDiagnosticText(raw);

        Assert.DoesNotContain("SuperSecret123!", safe);
        Assert.DoesNotContain("TOKEN_ABC", safe);
        Assert.DoesNotContain("SecretJson", safe);
    }

    [Fact]
    public void InstallationSelectedRoot_CachesAndRefreshesOnInvalidation()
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
    public void CardStatusBrushes_AreFrozenForUiReuse()
    {
        var task = new AutomationTaskDefinition(
            Id: "t1",
            Name: "Ping",
            Kind: AutomationKind.RconCommand,
            IsEnabled: true,
            ScheduleMode: ScheduleMode.Interval,
            TimeOfDay: null,
            DaysOfWeek: [],
            IntervalMinutes: 5,
            TargetScope: AutomationTargetScope.SpecificInstances,
            TargetInstanceIds: ["lab-01"],
            MissedPolicy: MissedTaskPolicy.Ignore,
            AllowAutomaticInstall: false,
            WarnBeforeRestartSeconds: 0,
            DelayIfPlayersConnected: false,
            Payload: "css_lab_ping",
            LastRunUtc: null,
            NextRunUtc: null,
            LastStatus: AutomationExecutionStatus.Succeeded,
            LastMessage: null);

        var row = new Views.AutomationsView.TaskRowItem(task, isRunning: false, canRunNow: true);
        Assert.True(row.StateColor.IsFrozen);

        var entry = new BackupCatalogEntry(
            Id: "b1",
            FilePath: @"C:\temp\b1.zip",
            Name: "Test",
            Description: "",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            Mode: BackupMode.Full,
            Portability: BackupPortabilityMode.LocalProtected,
            Components: BackupComponents.Instances,
            InstanceIds: ["lab-01"],
            ArchiveSizeBytes: 1024,
            IsProtected: true,
            IsRecoveryPoint: false,
            RecoveryTrigger: null,
            IntegrityState: BackupIntegrityState.Verified,
            LastVerifiedUtc: DateTimeOffset.UtcNow,
            LastVerificationMessage: "OK");

        var card = new Views.BackupsView.BackupCardItem(entry);
        Assert.True(card.IntegrityBrush.IsFrozen);
    }
}
