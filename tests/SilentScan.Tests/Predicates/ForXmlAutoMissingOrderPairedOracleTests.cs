using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForXmlAutoMissingOrderRuleId)]
public sealed class ForXmlAutoMissingOrderPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL, Name VARCHAR(20) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, Name) VALUES (1, 'delta'), (2, 'bravo'), (3, 'echo'), (4, 'alpha'), (5, 'charlie');
        GO
        """;

    private const string Unordered = "for-xml-auto-without-order";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForXmlAutoMissingOrderFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((ForXmlAutoMissingOrderFinding)finding) with { ColumnName = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Unordered, Setup, "SELECT (SELECT Name FROM dbo.T FOR XML AUTO) AS XmlText;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("for-xml-auto-with-order", Setup, "SELECT (SELECT Name FROM dbo.T ORDER BY Name FOR XML AUTO) AS XmlText;"), Unordered),
    ];
}
