using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.NotInNullableSubqueryRuleId)]
public sealed class NotInNullableSubqueryCheckConstraintEngineAgreementTests : OracleTestFixture
{
    private sealed record CheckCase(string Name, string Definition, string Mode, bool NullArmInPlan, string ExtraColumn = "");

    private static readonly CheckCase[] Cases =
    [
        new("NotNullAndRange", "RefId IS NOT NULL AND RefId > 0", "", false),
        new("NotNullOnly", "RefId IS NOT NULL", "", false),
        new("NotIsNull", "NOT (RefId IS NULL)", "", false),
        new("DoubleParenthesized", "((RefId IS NOT NULL))", "", false),
        new("NestedConjunction", "RefId IS NOT NULL AND (RefId > 0 OR RefId < 0)", "", false),
        new("NotNullOrFalseConstant", "RefId IS NOT NULL OR 1 = 0", "", false),
        new("NotNullOrSeveralFalseConstants", "RefId IS NOT NULL OR 0 = 1 OR 2 = 3", "", false),
        new("NotNullOrFalseStringConstant", "RefId IS NOT NULL OR 'a' = 'b'", "", false),
        new("NotNullOrFalseConstantAndRange", "(RefId IS NOT NULL OR 1 = 0) AND RefId > 0", "", false),
        new("NotOfNullTestOrFalseConstant", "NOT (RefId IS NULL OR 1 = 0)", "", false),
        new("NotNullOrTrueConstant", "RefId IS NOT NULL OR 1 = 1", "", true),
        new("NotNullOrSelfInequality", "RefId IS NOT NULL OR RefId <> RefId", "", true),
        new("NotNullOrFalseConstantOrRange", "RefId IS NOT NULL OR 1 = 0 OR RefId > 0", "", true),
        new("RangeOnly", "RefId > 0", "", true),
        new("NotNullInDisjunction", "RefId IS NOT NULL OR RefId > 0", "", true),
        new("TwoColumnCheck", "RefId IS NOT NULL AND Other > 0", "", true, ", Other INT NULL"),
        new("IsNullWrapper", "ISNULL(RefId, 0) >= 0", "", true),
        new("InList", "RefId IN (1, 2)", "", true),
        new("NotForReplication", "RefId IS NOT NULL", "NOT FOR REPLICATION", true),
        new("NotTrusted", "RefId IS NOT NULL", "NOCHECK", true),
        new("Disabled", "RefId IS NOT NULL", "DISABLED", true),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Parent (Id INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.Parent (Id) SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns;\nGO\n"
        + string.Concat(Cases.Select(TableDdl));

    private static string TableDdl(CheckCase c)
    {
        var table = $"dbo.T_{c.Name}";
        var create = c.Mode switch
        {
            "NOT FOR REPLICATION" => $"CREATE TABLE {table} (RefId INT NULL{c.ExtraColumn}, CONSTRAINT CK_{c.Name} CHECK NOT FOR REPLICATION ({c.Definition}));\n",
            "NOCHECK" => $"CREATE TABLE {table} (RefId INT NULL{c.ExtraColumn});\nGO\nALTER TABLE {table} WITH NOCHECK ADD CONSTRAINT CK_{c.Name} CHECK ({c.Definition});\n",
            "DISABLED" => $"CREATE TABLE {table} (RefId INT NULL{c.ExtraColumn}, CONSTRAINT CK_{c.Name} CHECK ({c.Definition}));\nGO\nALTER TABLE {table} NOCHECK CONSTRAINT CK_{c.Name};\n",
            _ => $"CREATE TABLE {table} (RefId INT NULL{c.ExtraColumn}, CONSTRAINT CK_{c.Name} CHECK ({c.Definition}));\n",
        };

        return create + $"GO\nCREATE PROCEDURE dbo.P_{c.Name} AS SELECT Id FROM dbo.Parent WHERE Id NOT IN (SELECT RefId FROM {table});\nGO\n";
    }

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<NotInNullableSubqueryFinding>().Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsNotInExactlyWhereTheEngineKeepsTheNullArm(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, $"SELECT Id FROM dbo.Parent WHERE Id NOT IN (SELECT RefId FROM dbo.T_{name});");
        var nullArmInPlan = plan.ToString().Contains("IS NULL", StringComparison.Ordinal);
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.NullArmInPlan, nullArmInPlan);
        Assert.Equal(match.NullArmInPlan, flagged);
    }
}
