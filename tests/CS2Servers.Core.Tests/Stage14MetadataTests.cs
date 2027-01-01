using CS2Servers.Core;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Tests;

public sealed class Stage14MetadataTests
{
    [Fact]
    public void AppMetadata_ExposesV2VersionAndProductIdentity()
    {
        Assert.Equal("CS2 Servers V2", AppMetadata.ProductName);
        Assert.Equal("2.2.14", AppMetadata.Version);
        Assert.Equal("2.2.14", BackupService.ManagerVersion);
        Assert.Equal("Windows x64", AppMetadata.Platform);
    }

    [Fact]
    public void GetProfileDirectory_AcceptsSafeAbsoluteOverrideAndRejectsRelativeOrUnc()
    {
        string temp = Path.Combine(Path.GetTempPath(), "cs2-meta-test-" + Guid.NewGuid().ToString("N"));
        string? prev = Environment.GetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", temp);
            Assert.Equal(Path.GetFullPath(temp), AppMetadata.GetProfileDirectory());

            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", "relative/path");
            Assert.Equal(AppMetadata.GetDefaultProfileDirectory(), AppMetadata.GetProfileDirectory());

            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", @"\\server\share\v2");
            Assert.Equal(AppMetadata.GetDefaultProfileDirectory(), AppMetadata.GetProfileDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", prev);
        }
    }

    [Fact]
    public void FirstRunDetection_RespectsCleanEmptyStateAndCompletionMarker()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cs2-firstrun-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(AppMetadata.ShouldShowFirstRun(dir, activeInstanceCount: 0, isBaseVerified: false));
            Assert.False(AppMetadata.ShouldShowFirstRun(dir, activeInstanceCount: 1, isBaseVerified: false));
            Assert.False(AppMetadata.ShouldShowFirstRun(dir, activeInstanceCount: 0, isBaseVerified: true));

            AppMetadata.MarkFirstRunCompleted(dir);
            Assert.False(AppMetadata.ShouldShowFirstRun(dir, activeInstanceCount: 0, isBaseVerified: false));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
