using System.Text;
using CS2Servers.Core.Catalog;

namespace CS2Servers.Core.Tests;

public sealed class ProfileProtectionTests
{
    [Fact]
    public async Task MigratesLegacyCurrentBackupAndRejectedWithoutExposingSecrets()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ProfileStore(directory);
            var snapshot = await store.ReadAsync();
            ProfileStore.Entries(snapshot).Add(ProfileStore.NewInstance());
            snapshot.Document["instances"]![0]!["config"]!["password"] = "test-secret";
            snapshot.Document["instances"]![0]!["config"]!["customOptions"] = "sv_password \"custom-secret\"";
            snapshot.Document["instances"]![0]!["extraToken"] = "token-secret";
            foreach (string suffix in new[] { "", ".bak", ".rejected-test" })
                await File.WriteAllTextAsync(store.CatalogPath + suffix, snapshot.Document.ToJsonString());
            var read = await store.ReadAsync();
            Assert.Equal("test-secret", read.Document["instances"]![0]!["config"]!["password"]!.GetValue<string>());
            Assert.Equal("sv_password \"custom-secret\"", read.Document["instances"]![0]!["config"]!["customOptions"]!.GetValue<string>());
            Assert.Equal("token-secret", read.Document["instances"]![0]!["extraToken"]!.GetValue<string>());
            foreach (string suffix in new[] { "", ".bak", ".rejected-test" })
            {
                var bytes = await File.ReadAllBytesAsync(store.CatalogPath + suffix);
                Assert.True(ProfileProtection.IsProtected(bytes));
                string raw = Encoding.UTF8.GetString(bytes);
                Assert.DoesNotContain("test-secret", raw);
                Assert.DoesNotContain("custom-secret", raw);
                Assert.DoesNotContain("token-secret", raw);
            }
            await store.SaveAsync(read, read.Document);
            var recovered = await store.RecoverAsync();
            Assert.Equal("test-secret", recovered.Document["instances"]![0]!["config"]!["password"]!.GetValue<string>());
            Assert.Equal("token-secret", recovered.Document["instances"]![0]!["extraToken"]!.GetValue<string>());
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CorruptedProtectedPayloadAndInvalidSecretTypesDoNotExposeValues()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ProfileStore(directory);
            await File.WriteAllBytesAsync(store.CatalogPath, Encoding.ASCII.GetBytes("CS2V2-DPAPI-1\nbad-cipher-payload"));
            var io = await Assert.ThrowsAsync<IOException>(() => store.ReadAsync());
            Assert.DoesNotContain("bad-cipher-payload", io.Message);

            string badCatalog = Path.Combine(directory, "bad-catalog.json");
            await File.WriteAllTextAsync(badCatalog, """[{"id":"s1","config":{"password":123456,"customOptions":987654}}]""");
            var read = await InstanceCatalogReader.ReadAsync(badCatalog);
            Assert.Equal(CatalogReadStatus.AllEntriesRejected, read.Status);
            Assert.All(read.Diagnostics, d =>
            {
                Assert.DoesNotContain("123456", d.Message);
                Assert.DoesNotContain("987654", d.Message);
            });
        }
        finally { Directory.Delete(directory, true); }
    }
}
