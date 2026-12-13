using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialDynamicCursorRuleId)]
public sealed class DynamicCursorForcedSerialPairedOracleTests : RuleOracle
{
    private const string Base = """
        CREATE TABLE dbo.BigTable (Id INT NOT NULL PRIMARY KEY, Grp INT NOT NULL, Val CHAR(400) NOT NULL);
        GO
        INSERT INTO dbo.BigTable (Id, Grp, Val)
        SELECT TOP (300000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100, REPLICATE('x', 400)
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        """;

    private const string Query = "SELECT b.Id FROM dbo.BigTable AS b JOIN dbo.BigTable AS o ON o.Val = b.Val AND o.Id = b.Id WHERE b.Val LIKE '%q%'";

    private const string Declared = "explicit-dynamic-over-base-tables";

    private const string Statement = "EXEC dbo.P;";

    private static string Procedure(string options, string query) =>
        Base + $"\nCREATE PROCEDURE dbo.P AS BEGIN DECLARE c CURSOR {options} FOR {query}; OPEN c; FETCH NEXT FROM c; CLOSE c; DEALLOCATE c; END\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ForcedSerialFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ForcedSerialFinding)finding) with { DetailText = "missing" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Declared, Procedure("LOCAL DYNAMIC", Query), Statement),
        new("derived-table", Procedure("LOCAL DYNAMIC", "SELECT * FROM (" + Query + ") AS d"), Statement, Declared),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("static-cursor", Procedure("LOCAL STATIC", Query), Statement), Declared, OwnSetup: true),
        new(new("statement-limited-to-one-thread", Procedure("LOCAL DYNAMIC", Query + " OPTION (MAXDOP 1)"), Statement), Declared, OwnSetup: true),
    ];
}
