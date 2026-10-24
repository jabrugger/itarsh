using Xunit;

namespace Itarsh.Tests;

public sealed class SqliteSearchIndexTests
{
    [Fact]
    public async Task Catalog_EnablesTrigramFts()
    {
        using var catalog = new TempCatalog();

        using var connection = catalog.Factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_meta WHERE key = 'fts5_trigram';";

        Assert.Equal("1", command.ExecuteScalar() as string);

        await Task.CompletedTask;
    }
}
