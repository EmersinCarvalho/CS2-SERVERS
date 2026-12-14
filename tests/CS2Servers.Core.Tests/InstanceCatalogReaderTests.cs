using CS2Servers.Core.Catalog;

namespace CS2Servers.Core.Tests;

public sealed class InstanceCatalogReaderTests : IDisposable
{
    private readonly string directory = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))).FullName;

    private string FilePath => Path.Combine(directory, "escolhido.json");

    public void Dispose()
    {
        File.Delete(FilePath);
        Directory.Delete(directory);
    }

    private async Task<CatalogReadResult> ReadUnchangedAsync(string? json = null)
    {
        if (json is not null)
            await File.WriteAllTextAsync(FilePath, json);

        byte[] before = await File.ReadAllBytesAsync(FilePath);
        var modified = File.GetLastWriteTimeUtc(FilePath);

        var result = await InstanceCatalogReader.ReadAsync(FilePath);

        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(FilePath));
        Assert.Equal([FilePath], Directory.GetFileSystemEntries(directory));
        return result;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task ReadsDemoCatalogInOriginalOrder(int count)
    {
        var sample = Path.Combine(AppContext.BaseDirectory, "catalogs", $"instances-{count}.json");
        File.Copy(sample, FilePath);

        var result = await ReadUnchangedAsync();

        Assert.Equal(count == 0 ? CatalogReadStatus.Empty : CatalogReadStatus.Success, result.Status);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(count, result.Instances.Count);
        for (int i = 0; i < count; i++)
        {
            var instance = result.Instances[i];
            Assert.Equal($"demo-{i + 1:D2}", instance.Id);
            Assert.Equal(27101 + i, instance.Port);
            Assert.Equal(OperationalState.Unknown, instance.State);
        }
        if (count > 0)
        {
            var first = result.Instances[0];
            Assert.Equal("Sala Alfa", first.Name);
            Assert.Equal("Demonstração Alfa", first.Hostname);
            Assert.Equal("de_dust2", first.Map);
            Assert.Equal("competitive", first.GameMode);
        }
    }

    [Fact]
    public async Task MissingFieldsUseV1DefaultsAtOriginalPosition()
    {
        var result = await ReadUnchangedAsync("""
            [null, {"id":"a"}, {"id":"b","config":null},
             {"id":"c","name":"  ","config":{"hostname":"Meu Servidor CS2"}}]
            """);

        Assert.Equal(CatalogReadStatus.Partial, result.Status);
        Assert.Equal(0, Assert.Single(result.Diagnostics).EntryIndex);
        Assert.Equal(3, result.Instances.Count);
        for (int i = 0; i < 3; i++)
        {
            var instance = result.Instances[i];
            Assert.Equal($"Servidor {i + 2}", instance.Name);
            Assert.Equal($"Servidor CS2 {i + 2}", instance.Hostname);
            Assert.Equal("de_mirage", instance.Map);
            Assert.Equal("casual", instance.GameMode);
            Assert.Equal(27016 + i, instance.Port);
            Assert.Equal(12, instance.MaxPlayers);
            Assert.Equal(64, instance.Tickrate);
            Assert.False(instance.StartAutomatically);
            Assert.False(instance.WorkshopForceDownload);
            Assert.Empty(instance.WorkshopAddonIds);
        }
    }

    [Theory]
    [InlineData("\"42, 17,42,, \"")]
    [InlineData("[\"42\", \"17\", \"42\"]")]
    [InlineData("[42, 17, 42]")]
    public async Task MapsLegacyWorkshopAndStorageLimitsWithoutExposingSensitiveFields(string ids)
    {
        var result = await ReadUnchangedAsync($$$"""
            [{"id":"Azul_1-A","name":"  Treino  ","status":"online","config":{
              "map":" de_nuke\n","gameMode":"retakes","port":1,"maxPlayers":64,
              "tickrate":1000,"startAutomatically":true,"workshopForceDownload":true,
              "workshopAddonIds":{{{ids}}},"password":"privado","customOptions":"reservado"
            }}]
            """);

        Assert.Equal(CatalogReadStatus.Success, result.Status);
        var instance = Assert.Single(result.Instances);
        Assert.Equal("Azul_1-A", instance.Id);
        Assert.Equal("Treino", instance.Name);
        Assert.Equal("de_nuke", instance.Map);
        Assert.Equal("retakes", instance.GameMode);
        Assert.Equal(1, instance.Port);
        Assert.Equal(64, instance.MaxPlayers);
        Assert.Equal(1000, instance.Tickrate);
        Assert.True(instance.StartAutomatically);
        Assert.True(instance.WorkshopForceDownload);
        Assert.Equal(["42", "17"], instance.WorkshopAddonIds);
        Assert.Equal(OperationalState.Unknown, instance.State);
        Assert.DoesNotContain("privado", instance.ToString());
        Assert.DoesNotContain("reservado", instance.ToString());
    }

    [Fact]
    public async Task KeepsFirstUsableIdAndReportsOriginalIndexesWithoutRenaming()
    {
        var result = await ReadUnchangedAsync("""
            [{"id":"A","config":{"port":0}},{"id":"A","name":"Primeiro"},
             {"id":" A ","name":"Repetido"},{"id":"a"},{"id":"A"}]
            """);

        Assert.Equal(CatalogReadStatus.Partial, result.Status);
        Assert.Equal(["A", "a"], result.Instances.Select(i => i.Id));
        Assert.Equal("Primeiro", result.Instances[0].Name);
        Assert.Equal([0, 2, 4], result.Diagnostics.Select(d => d.EntryIndex));
        Assert.All(result.Diagnostics.Skip(1), d =>
        {
            Assert.Equal("id", d.Field);
            Assert.Contains("[1]", d.Message);
        });
    }

    [Fact]
    public async Task ReportsAllInvalidFieldsAndKeepsSurroundingEntries()
    {
        var result = await ReadUnchangedAsync("""
            [{"id":"antes"}, {"id":"x","config":{"port":65536,"map":42,"gameMode":"inexistente"}},
             {"id":"y","config":"erro"}, {"id":"depois","config":{"port":65535}}]
            """);

        Assert.Equal(CatalogReadStatus.Partial, result.Status);
        Assert.Equal(["antes", "depois"], result.Instances.Select(i => i.Id));
        Assert.Equal(65535, result.Instances[1].Port);
        Assert.Equal(["config.gameMode", "config.map", "config.port"],
            result.Diagnostics.Where(d => d.EntryIndex == 1).Select(d => d.Field).Order());
        Assert.Contains(result.Diagnostics, d => d.EntryIndex == 2 && d.Field == "config");
    }

    [Theory]
    [InlineData("null", "$")]
    [InlineData("{}", "id")]
    [InlineData("""{"id":"  "}""", "id")]
    [InlineData("""{"id":"a/b"}""", "id")]
    [InlineData("""{"id":123}""", "id")]
    [InlineData("""{"id":"x","name":123}""", "name")]
    [InlineData("""{"id":"x","config":{"port":"27015"}}""", "config.port")]
    [InlineData("""{"id":"x","config":{"port":1.5}}""", "config.port")]
    [InlineData("""{"id":"x","config":{"maxPlayers":65}}""", "config.maxPlayers")]
    [InlineData("""{"id":"x","config":{"tickrate":0}}""", "config.tickrate")]
    [InlineData("""{"id":"x","config":{"map":" "}}""", "config.map")]
    [InlineData("""{"id":"x","config":{"map":"\uD800"}}""", "config.map")]
    [InlineData("""{"id":"x","config":{"startAutomatically":1}}""", "config.startAutomatically")]
    [InlineData("""{"id":"x","config":{"workshopAddonIds":"01,2"}}""", "config.workshopAddonIds")]
    public async Task RejectedListIsDistinctFromEmpty(string entry, string field)
    {
        var result = await ReadUnchangedAsync($"[{entry}]");

        Assert.Equal(CatalogReadStatus.AllEntriesRejected, result.Status);
        Assert.Empty(result.Instances);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal(0, error.EntryIndex);
        Assert.Equal(field, error.Field);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""[{"id":"a"},""")]
    [InlineData("[invalid]")]
    public async Task MalformedJsonIsNotRepaired(string json)
    {
        var result = await ReadUnchangedAsync(json);
        Assert.Equal(CatalogReadStatus.InvalidJson, result.Status);
        Assert.Empty(result.Instances);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"instances":[]}""")]
    public async Task ValidJsonWithWrongRootHasSeparateStatus(string json)
    {
        var result = await ReadUnchangedAsync(json);
        Assert.Equal(CatalogReadStatus.InvalidFormat, result.Status);
        Assert.Empty(result.Instances);
    }

    [Fact]
    public async Task ReorderingAndRenamingDoNotChangeIdentity()
    {
        var first = await ReadUnchangedAsync("""
            [{"id":"alfa","name":"Sala A"},{"id":"beta","name":"Sala B"}]
            """);
        var second = await ReadUnchangedAsync("""
            [{"id":"beta","name":"Sala A"},{"id":"alfa","name":"Sala B"}]
            """);

        Assert.Equal(["alfa", "beta"], first.Instances.Select(i => i.Id));
        Assert.Equal(["beta", "alfa"], second.Instances.Select(i => i.Id));
        Assert.Equal(27015, first.Instances[0].Port);
        Assert.Equal(27016, second.Instances[1].Port);
    }

    [Fact]
    public async Task UsesOnlySelectedPathWithReadOnlySharing()
    {
        string other = Path.Combine(directory, "instances.json");
        try
        {
            await File.WriteAllTextAsync(other, "[]");
            var missing = await InstanceCatalogReader.ReadAsync(FilePath);
            Assert.Equal(CatalogReadStatus.FileNotFound, missing.Status);

            await File.WriteAllTextAsync(FilePath, """[{"id":"local"}]""");
            using var shared = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var result = await InstanceCatalogReader.ReadAsync(FilePath);
            Assert.Equal("local", Assert.Single(result.Instances).Id);
            Assert.Equal("[]", await File.ReadAllTextAsync(other));
        }
        finally
        {
            File.Delete(other);
        }
    }

    [Fact]
    public async Task RequiresAnExplicitPath()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => InstanceCatalogReader.ReadAsync(" "));
        Assert.Empty(Directory.GetFileSystemEntries(directory));
    }

    [Fact]
    public async Task MissingFileOrParentRemainsMissing()
    {
        foreach (var path in new[] { FilePath, Path.Combine(directory, "ausente", "catalogo.json") })
        {
            var result = await InstanceCatalogReader.ReadAsync(path);
            Assert.Equal(CatalogReadStatus.FileNotFound, result.Status);
            Assert.Empty(result.Instances);
            Assert.Empty(Directory.GetFileSystemEntries(directory));
        }
    }

    [Fact]
    public async Task ExclusiveLockProducesReadError()
    {
        await File.WriteAllTextAsync(FilePath, "[]");
        using (File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await InstanceCatalogReader.ReadAsync(FilePath);
            Assert.Equal(CatalogReadStatus.ReadError, result.Status);
            Assert.Empty(result.Instances);
        }
        Assert.Equal("[]", await File.ReadAllTextAsync(FilePath));
    }

    [Fact]
    public async Task CancellationIsNotAReadFailure()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstanceCatalogReader.ReadAsync(FilePath, new CancellationToken(canceled: true)));
        Assert.Empty(Directory.GetFileSystemEntries(directory));
    }
}
