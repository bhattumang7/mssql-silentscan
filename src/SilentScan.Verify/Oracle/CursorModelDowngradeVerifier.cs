using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed partial class CursorModelDowngradeVerifier : RuleVerifier<QueryAntiPatternFinding>
{
    public override string RuleId => FindingRuleIds.QueryAntiPatternCursorModelDowngradedRuleId;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex PlainIdentifier();

    [GeneratedRegex(@"\b(KEYSET|DYNAMIC)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DeclaredType();

    [GeneratedRegex(@"^\s*(?:INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FiresATrigger();

    [GeneratedRegex(@"\bLOCAL\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalScope();

    protected override Perturbation Describe(QueryAntiPatternFinding finding)
    {
        if (finding.CursorName is not { } name || !PlainIdentifier().IsMatch(name))
        {
            return Perturbation.NotApplicable("The finding does not name a cursor the probe can describe.");
        }

        string? written = null;
        var declaredInTrigger = false;
        return new Perturbation(
            [],
            Difference.ResultUnchanged,
            (connection, transaction, cancellationToken) => RewriteTriggerAsync(
                connection, transaction, finding.SourcePath,
                definition =>
                {
                    written = definition;
                    var described = DescribedInModule(definition, name);
                    declaredInTrigger = !string.Equals(described, definition, StringComparison.Ordinal);
                    return DescribedInModule(DeclaredType().Replace(definition, finding.CursorBecomes ?? "STATIC"), name);
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => RewriteTriggerAsync(
                connection, transaction, finding.SourcePath, definition => DescribedInModule(written ?? definition, name), cancellationToken),
            static _ => true,
            baselineStatement: statement => DeclaredType().IsMatch(statement)
                ? Described(DeclaredType().Replace(statement, finding.CursorBecomes ?? "STATIC"), name)
                : declaredInTrigger && FiresATrigger().IsMatch(statement) ? statement + "\n" : null,
            options: new PerturbationOptions(AppliedStatement: statement => DeclaredType().IsMatch(statement) ? Described(statement, name) : statement));
    }

    private static async Task<int> RewriteTriggerAsync(
        SqlConnection connection, SqlTransaction transaction, string modulePath, Func<string, string> rewrite, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT COUNT(*) FROM sys.triggers WHERE object_id = OBJECT_ID(@name);", connection, transaction);
        command.Parameters.AddWithValue("@name", modulePath);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) == 0
            ? 0
            : await ModuleRecompiler.RecompileAsync(connection, transaction, modulePath, string.Empty, rewrite, cancellationToken);
    }

    private static string DescribedInModule(string definition, string name)
    {
        var declaration = VerifierRegex.Create(@"\bDECLARE\s+" + name + @"\s+CURSOR\b[^;]*;", RegexOptions.IgnoreCase);
        return declaration.Replace(definition, match => Described(match.Value, name), 1);
    }

    private static string Described(string statement, string name)
    {
        var scope = LocalScope().IsMatch(statement) ? "local" : "global";
        return $"{statement.TrimEnd().TrimEnd(';')}; OPEN {name}; DECLARE @r CURSOR; "
            + $"EXEC sp_describe_cursor @cursor_return = @r OUTPUT, @cursor_source = N'{scope}', @cursor_identity = N'{name}'; "
            + "DECLARE @s1 SYSNAME, @s2 SYSNAME, @t1 TINYINT, @t2 SMALLINT, @model TINYINT, @concurrency TINYINT, @scrollable TINYINT, @o TINYINT, @n1 DECIMAL(10,0), @t3 SMALLINT, @t4 SMALLINT, @n2 DECIMAL(10,0), @t5 TINYINT, @h INT; "
            + "FETCH NEXT FROM @r INTO @s1, @s2, @t1, @t2, @model, @concurrency, @scrollable, @o, @n1, @t3, @t4, @n2, @t5, @h; "
            + $"SELECT @model, @concurrency, @scrollable; CLOSE {name}; DEALLOCATE {name};";
    }
}
