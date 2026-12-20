namespace SilentScan.Core.Reporting;

public sealed record RuleFamily(string Slug, string Title, string Blurb, IReadOnlyList<string> Groups)
{
    public bool Contains(string ruleId) => Groups.Contains(RuleFamilies.Group(ruleId), StringComparer.Ordinal);
}

public static class RuleFamilies
{
    public static IReadOnlyList<RuleFamily> All { get; } =
    [
        new("conversions", "Conversions & silent write loss",
            "Which side of a comparison gets converted and whether the seek survives, plus assignments and built-ins that truncate, round, or drop a fraction or an offset with no error.",
            ["verdict", "write-loss", "session-date", "date-builtin", "string-builtin", "json-builtin"]),
        new("sargability", "Sargability & index shape",
            "Function-wrapped columns, leading-wildcard LIKE, column arithmetic, composite-index predicates that leave the leading key open, and seeks that turn into key lookups.",
            ["tier1", "index-shape", "index", "hint", "temp-table"]),
        new("wrong-results", "Silently wrong results",
            "Queries that run without an error and return the wrong rows or values: NOT IN over a nullable subquery, a subquery column bound to the outer query, = NULL, an outer join collapsed by its own predicate.",
            ["correctness", "join", "view", "deprecated-syntax", "predicate"]),
        new("predicates", "Predicates & parameters",
            "Catch-all parameters, local variables and reassigned parameters the estimate cannot see, float equality, under-length parameters, and filtered indexes a parameter can never use.",
            ["predicates"]),
        new("plan-shape", "Plan shape & parallelism",
            "Scalar UDFs that block inlining, table-valued functions used as row-count fences, forced-serial constructs, literals forced parameterization cannot replace, and CTEs re-run per reference.",
            ["scalar-udf", "tvf-fence", "forced-serial", "forced-parameterization", "lineage", "window-frame", "perf", "performance"]),
        new("control-flow", "Control flow & transactions",
            "A TRUNCATE whose failure a CATCH swallows, an OUTPUT parameter left unassigned on some path, @@ROWCOUNT read after it was reset, and implicit transactions left open.",
            ["control-flow"]),
        new("dynamic-sql", "Dynamic SQL",
            "Dynamic SQL proven constant is analyzed like static SQL; these rules cover values concatenated into the text and result columns that convert on their way into a table.",
            ["dynamic-sql"]),
        new("catalog", "Catalog, indexes & settings",
            "Untrusted foreign keys and CHECK constraints, duplicate and subsumed indexes, unindexed foreign keys, and database or SET options that change results or plans.",
            ["catalog", "index-design", "database", "set-option", "statistics"]),
        new("query-patterns", "Query anti-patterns",
            "Row-by-row DML in a loop, MERGE without HOLDLOCK, DISTINCT masking a join fan-out, TOP without ORDER BY, and table variables estimated at one row.",
            ["query", "dml"]),
        new("cross-module", "Triggers & cross-module calls",
            "Triggers that collapse a multi-row inserted set into one value, and arguments that lose data crossing a procedure, function or sp_executesql boundary.",
            ["trigger", "call-graph"]),
    ];

    public static string Group(string ruleId)
    {
        var parts = RuleDocSite.BaseRuleId(ruleId).Split('/');
        return parts.Length >= 2 ? parts[1] : ruleId;
    }

    public static RuleFamily Of(string ruleId) =>
        All.FirstOrDefault(family => family.Contains(ruleId))
        ?? throw new InvalidOperationException($"Rule '{ruleId}' belongs to no rule family; add its group '{Group(ruleId)}' to {nameof(RuleFamilies)}.");
}
