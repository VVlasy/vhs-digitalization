using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vhs.Api.Data;
using Vhs.Api.Domain;

namespace Vhs.Api.Tests;

public class SchemaGuardTests
{
    [Fact]
    public void Statements_split_on_terminators()
    {
        var parts = SchemaGuard.SplitStatements("CREATE TABLE a (x int);\nCREATE TABLE b (y int);").ToList();

        Assert.Equal(2, parts.Count);
        Assert.StartsWith("CREATE TABLE a", parts[0]);
        Assert.StartsWith("CREATE TABLE b", parts[1]);
    }

    [Fact]
    public void A_semicolon_inside_a_string_literal_does_not_split()
    {
        // A default value or comment containing ';' would otherwise be chopped in
        // half and produce two invalid statements.
        var parts = SchemaGuard.SplitStatements("INSERT INTO t VALUES ('a;b');\nCREATE TABLE c (x int);").ToList();

        Assert.Equal(2, parts.Count);
        Assert.Contains("'a;b'", parts[0]);
    }

    [Fact]
    public void An_escaped_quote_stays_inside_the_literal()
    {
        var parts = SchemaGuard.SplitStatements("INSERT INTO t VALUES ('it''s; fine');").ToList();
        Assert.Single(parts);
    }

    [Fact]
    public async Task A_table_added_to_the_model_later_is_created_on_an_existing_database()
    {
        // The exact failure this exists for: a database created before Settings
        // existed must gain the table rather than 500 on first use.
        var file = Path.Combine(Path.GetTempPath(), $"vhs-schema-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<VhsDbContext>()
            .UseSqlite($"Data Source={file}")
            .Options;

        try
        {
            await using (var db = new VhsDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                // Simulate the older schema.
                await db.Database.ExecuteSqlRawAsync("DROP TABLE \"Settings\";");
            }

            await using (var db = new VhsDbContext(options))
            {
                await SchemaGuard.EnsureTablesAsync(db, NullLogger<VhsDbContext>.Instance);

                db.Settings.Add(new Setting { Key = "k", Value = "v" });
                await db.SaveChangesAsync();

                Assert.Equal("v", (await db.Settings.SingleAsync()).Value);
            }
        }
        finally
        {
            SqliteConnectionCleanup();
            TryDelete(file);
        }
    }

    [Fact]
    public async Task Running_against_an_up_to_date_database_changes_nothing()
    {
        var file = Path.Combine(Path.GetTempPath(), $"vhs-schema-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<VhsDbContext>()
            .UseSqlite($"Data Source={file}")
            .Options;

        try
        {
            await using var db = new VhsDbContext(options);
            await db.Database.EnsureCreatedAsync();

            db.Tapes.Add(new Tape { Label = "keep me" });
            await db.SaveChangesAsync();

            // Must be safe to run on every startup: no duplicate-table error, and
            // nothing already in the database disturbed.
            await SchemaGuard.EnsureTablesAsync(db, NullLogger<VhsDbContext>.Instance);
            await SchemaGuard.EnsureTablesAsync(db, NullLogger<VhsDbContext>.Instance);

            Assert.Equal("keep me", (await db.Tapes.SingleAsync()).Label);
        }
        finally
        {
            SqliteConnectionCleanup();
            TryDelete(file);
        }
    }

    private static void SqliteConnectionCleanup() =>
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* temp file */ }
    }
}
