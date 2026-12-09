using System.Text.RegularExpressions;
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

    [GeneratedRegex(@"\bLOCAL\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalScope();

    protected override Perturbation Describe(QueryAntiPatternFinding finding)
    {
        if (finding.CursorName is not { } name || !PlainIdentifier().IsMatch(name))
        {
            return Perturbation.NotApplicable("The finding does not name a cursor the probe can describe.");
        }

        return new Perturbation(
            [],
            Difference.ResultUnchanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => true,
            baselineStatement: statement => DeclaredType().IsMatch(statement) ? Described(DeclaredType().Replace(statement, finding.CursorBecomes ?? "STATIC"), name) : null,
            options: new PerturbationOptions(AppliedStatement: statement => Described(statement, name)));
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
