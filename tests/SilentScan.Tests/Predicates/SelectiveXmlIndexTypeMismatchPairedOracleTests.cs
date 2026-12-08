using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SelectiveXmlIndexTypeMismatchRuleId)]
public sealed class SelectiveXmlIndexTypeMismatchPairedOracleTests : RuleOracle
{
    private const string StringType = "string-type-differs";

    private const string Setup = """
        CREATE TABLE dbo.X (Id INT NOT NULL PRIMARY KEY, Doc XML NOT NULL);
        GO
        CREATE SELECTIVE XML INDEX SXI_X ON dbo.X (Doc) FOR (pn = '/r/n' AS SQL INT, ps = '/r/s' AS SQL NVARCHAR(50), pd = '/r/d' AS SQL DECIMAL(10,2));
        GO
        """;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "Id" },
        finding => ((SargabilityFinding)finding) with { Detail = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(StringType, Setup, "SELECT Id FROM dbo.X WHERE Doc.value('(/r/s)[1]', 'varchar(50)') = 'a';"),
        new("string-asked-of-a-number", Setup, "SELECT Id FROM dbo.X WHERE Doc.value('(/r/n)[1]', 'nvarchar(10)') = N'1';"),
        new("decimal-precision-differs", Setup, "SELECT Id FROM dbo.X WHERE Doc.value('(/r/d)[1]', 'decimal(12,2)') = 1;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent("same-string-type-with-another-length", "s", "nvarchar(20)", "nvarchar(50)"),
        Silent("integer-widths-differ", "n", "bigint", "int"),
    ];

    private static SilentCase Silent(string name, string path, string requested, string indexed)
    {
        var predicate = $"Doc.value('(/r/{path})[1]', '{requested}') = '1'";
        return new SilentCase(
            new OracleCase(name, Setup, $"SELECT Id FROM dbo.X WHERE {predicate};"),
            StringType,
            finding => ((SargabilityFinding)finding) with { PredicateFragmentText = predicate, Detail = $"'{requested}' -> '{indexed}'" });
    }
}
