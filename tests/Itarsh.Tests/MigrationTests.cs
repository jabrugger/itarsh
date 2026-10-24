using System.Reflection;
using Itarsh.Core.Search;
using Itarsh.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Itarsh.Tests;

public sealed class MigrationTests
{
    [Fact]
    public async Task MigrationFromVersion1_PreservesRowsAndSearchesThem()
    {
        var directory = Path.Combine(Path.GetTempPath(), "itarsh-tests", Guid.NewGuid().ToString("N"));
        var library = Path.Combine(directory, "biblioteca");
        Directory.CreateDirectory(library);

        var factory = new SqliteConnectionFactory(SqliteCatalogOptions.ForFile(Path.Combine(directory, "catalog.db")));

        try
        {
            using (var connection = factory.Open())
            {
                Execute(connection, ReadResource("Itarsh.Infrastructure.Migrations.001_core.sql"));

                Execute(connection, """
                    CREATE TABLE schema_migrations (
                        version INTEGER NOT NULL PRIMARY KEY,
                        applied_utc TEXT NOT NULL
                    );
                    INSERT INTO schema_migrations (version, applied_utc)
                    VALUES (1, '2026-10-01T00:00:00.0000000+00:00');
                    """);

                using (var root = connection.CreateCommand())
                {
                    root.CommandText = """
                        INSERT INTO roots (id, path, path_folded, is_available, created_utc)
                        VALUES ($id, $path, $folded, 1, $created);
                        """;
                    Add(root, "$id", Guid.NewGuid().ToString("D"));
                    Add(root, "$path", library);
                    Add(root, "$folded", "biblioteca");
                    Add(root, "$created", "2026-10-01T00:00:00.0000000+00:00");
                    root.ExecuteNonQuery();
                }

                using (var file = connection.CreateCommand())
                {
                    file.CommandText = """
                        INSERT INTO files (
                            id, root_id, relative_path, relative_path_folded, name, name_folded,
                            extension, size_bytes, created_utc, modified_utc, observed_utc,
                            content_version, identity, state)
                        SELECT $id, id, $relative, $relative_folded, 'Informe.PDF', 'informe.pdf',
                               'pdf', 123, $created, $modified, $created, 3, NULL, 'present'
                          FROM roots;
                        """;
                    Add(file, "$id", Guid.NewGuid().ToString("D"));
                    Add(file, "$relative", "Informe.PDF");
                    Add(file, "$relative_folded", "informe.pdf");
                    Add(file, "$created", "2026-10-01T00:00:00.0000000+00:00");
                    Add(file, "$modified", "2026-10-02T00:00:00.0000000+00:00");
                    file.ExecuteNonQuery();
                }
            }

            var store = new SqliteCatalogStore(factory);
            await store.EnsureCreatedAsync();
            var search = new SqliteSearchService(factory);

            var page = await search.SearchAsync(new SearchQuery { Text = "informe" });
            var hit = Assert.Single(page.Hits);
            Assert.Equal("Informe.PDF", hit.Entry.RelativePath);
            Assert.Equal(3, hit.Entry.ContentVersion);

            var existingRoot = Assert.Single(await store.GetRootsAsync());
            var repeated = await store.AddRootAsync(library.ToUpperInvariant());
            Assert.Equal(existingRoot.Id, repeated.Id);

            using var check = factory.Open();
            using var key = check.CreateCommand();
            key.CommandText = "SELECT relative_path_key FROM files;";
            Assert.Equal("INFORME.PDF", key.ExecuteScalar() as string);
        }
        finally
        {
            factory.Dispose();

            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string ReadResource(string name)
    {
        var assembly = Assembly.GetAssembly(typeof(SqliteMigrator))!;
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"No se encontró {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Add(SqliteCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
