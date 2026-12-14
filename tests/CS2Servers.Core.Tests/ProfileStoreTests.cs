using System.Text.Json.Nodes;
using CS2Servers.Core.Catalog;

namespace CS2Servers.Core.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string folder = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    private static JsonObject Add(ProfileSnapshot snapshot, string id, int port)
    {
        var doc = (JsonObject)snapshot.Document.DeepClone();
        var entry = ProfileStore.NewInstance();
        entry["id"] = id; entry["config"]!["port"] = port;
        ((JsonArray)doc["instances"]!).Add(entry);
        return doc;
    }

    [Fact]
    public async Task CreateEditArchiveRestoreReopenAndRecover()
    {
        var store = new ProfileStore(folder);
        var snapshot = await store.ReadAsync();
        snapshot = await store.SaveAsync(snapshot, Add(snapshot, "a", 27015));
        var doc = (JsonObject)snapshot.Document.DeepClone();
        doc["instances"]![0]!["config"]!["unknown"] = "preservar";
        doc["instances"]![0]!["name"] = "Editado";
        snapshot = await store.SaveAsync(snapshot, doc);
        doc = (JsonObject)snapshot.Document.DeepClone();
        doc["instances"]![0]!["archived"] = true;
        snapshot = await store.SaveAsync(snapshot, doc);
        Assert.True((await new ProfileStore(folder).ReadAsync()).Document["instances"]![0]!["archived"]!.GetValue<bool>());
        var conflict = Add(snapshot, "b", 27015);
        snapshot = await store.SaveAsync(snapshot, conflict);
        doc = (JsonObject)snapshot.Document.DeepClone();
        doc["instances"]![0]!["archived"] = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(snapshot, doc));
        doc["instances"]![0]!["config"]!["port"] = 27016;
        snapshot = await store.SaveAsync(snapshot, doc);
        Assert.Equal("preservar", snapshot.Document["instances"]![0]!["config"]!["unknown"]!.GetValue<string>());
        await File.WriteAllTextAsync(store.CatalogPath, "{broken");
        var recovered = await store.RecoverAsync();
        Assert.True(recovered.Document["instances"]![0]!["archived"]!.GetValue<bool>());
        Assert.Equal(2, ProfileStore.Entries(await store.ReadAsync()).Count);
    }

    [Fact]
    public async Task InvalidAndConflictingWritesKeepOriginalAndDetectStaleRevision()
    {
        var store = new ProfileStore(folder);
        var first = await store.ReadAsync();
        var snapshot = await store.SaveAsync(first, Add(first, "one", 27015));
        byte[] before = await File.ReadAllBytesAsync(store.CatalogPath);
        foreach (var doc in new[] { Add(snapshot, "ONE", 27016), Add(snapshot, "two", 27015), Add(snapshot, "bad/id", 0) })
            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(snapshot, doc));
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(first, Add(first, "other", 27018)));
        using (File.Open(store.CatalogPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(snapshot, Add(snapshot, "two", 27016)));
        Assert.Equal(before, await File.ReadAllBytesAsync(store.CatalogPath));
        await File.WriteAllTextAsync(store.CatalogPath + ".interrupted.tmp", "{broken");
        Assert.Single(ProfileStore.Entries(await store.ReadAsync()));
    }

    [Fact]
    public async Task ImportPreservesExternalBytesAndUnknownFields()
    {
        Directory.CreateDirectory(folder);
        var external = Path.Combine(folder, "external.json");
        const string json = """[{"id":"a","custom":42,"config":{"extra":{"enabled":true},"password":"fictional"}}]""";
        await File.WriteAllTextAsync(external, json);
        var entries = await ProfileStore.ImportAsync(external);
        Assert.Equal(json, await File.ReadAllTextAsync(external));
        Assert.Equal(42, entries[0]!["custom"]!.GetValue<int>());
        Assert.True(entries[0]!["config"]!["extra"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(27015, entries[0]!["config"]!["port"]!.GetValue<int>());
    }
}
