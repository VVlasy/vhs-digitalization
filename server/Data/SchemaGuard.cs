using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Vhs.Api.Data;

/// <summary>
/// Creates tables that the model defines but the database is missing.
///
/// <c>EnsureCreated</c> is all-or-nothing: it builds the schema when there is no
/// database and does nothing at all once one exists. So adding an entity to the
/// model leaves a deployed instance with a table it will query and never find.
///
/// This closes that gap without adopting migrations, by taking the DDL EF itself
/// generates for the current model and running only the parts for tables that do
/// not exist yet. Being model-driven, it cannot drift from the entity classes the
/// way a hand-written CREATE TABLE would.
///
/// It deliberately only *adds*. Changing or dropping a column is not something to
/// infer — that is the point at which this should be replaced by EF migrations.
/// </summary>
public static partial class SchemaGuard
{
    [GeneratedRegex(@"CREATE\s+(?:UNIQUE\s+)?(?<kind>TABLE|INDEX)\s+(?:IF\s+NOT\s+EXISTS\s+)?""?(?<name>[^""\s(]+)""?(?:.*?\bON\s+""?(?<table>[^""\s(]+)""?)?",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex StatementPattern();

    public static async Task EnsureTablesAsync(VhsDbContext db, ILogger logger, CancellationToken ct = default)
    {
        var existing = await ReadExistingTablesAsync(db, ct);
        var created = new List<string>();

        foreach (var statement in SplitStatements(db.Database.GenerateCreateScript()))
        {
            var match = StatementPattern().Match(statement);
            if (!match.Success) continue;

            var isTable = match.Groups["kind"].Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase);

            // For an index, the table it belongs to decides whether it is needed;
            // creating an index on a table that already existed would throw.
            var target = isTable ? match.Groups["name"].Value : match.Groups["table"].Value;
            if (string.IsNullOrEmpty(target) || existing.Contains(target)) continue;

            await db.Database.ExecuteSqlRawAsync(statement, ct);
            if (isTable) created.Add(target);
        }

        if (created.Count > 0)
            logger.LogInformation(
                "Created missing table(s): {Tables}", string.Join(", ", created));
    }

    private static async Task<HashSet<string>> ReadExistingTablesAsync(
        VhsDbContext db, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) names.Add(reader.GetString(0));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        return names;
    }

    /// <summary>
    /// Splits the generated script into statements. Statement terminators inside
    /// string literals are ignored — table and column comments can contain them.
    /// </summary>
    internal static IEnumerable<string> SplitStatements(string script)
    {
        var current = new StringBuilder();
        var inString = false;

        for (var i = 0; i < script.Length; i++)
        {
            var ch = script[i];

            if (ch == '\'')
            {
                // '' is an escaped quote inside a literal, not the end of one.
                if (inString && i + 1 < script.Length && script[i + 1] == '\'')
                {
                    current.Append("''");
                    i++;
                    continue;
                }
                inString = !inString;
            }

            if (ch == ';' && !inString)
            {
                var statement = current.ToString().Trim();
                if (statement.Length > 0) yield return statement;
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        var tail = current.ToString().Trim();
        if (tail.Length > 0) yield return tail;
    }
}
