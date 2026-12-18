using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.JsonReturningFloatRoundedRuleId)]
public sealed class JsonReturningFloatRoundedPairedOracleTests : RuleOracle
{
    private const string FloatColumn = "float-column";

    private const string Floats = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, F FLOAT NOT NULL, R REAL NOT NULL, J JSON NOT NULL, V VECTOR(2) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, F, R, J, V) VALUES (1, 1.123456789012345, 1.1234567, '{"x":1}', '[1e-12, 0.123456789012]'), (2, 0.0000000000123, 0.1, '{"x":2}', '[0.5, 0.25]');
        GO
        """;

    private const string Decimals = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, F DECIMAL(20,12) NOT NULL, R REAL NOT NULL, J NVARCHAR(MAX) NOT NULL, V VECTOR(2) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, F, R, J, V) VALUES (1, 1.123456789012, 1.1234567, '{"x":1}', '[1e-12, 0.123456789012]'), (2, 0.000000000012, 0.1, '{"x":2}', '[0.5, 0.25]');
        GO
        """;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((JsonReturningFloatRoundedFinding)finding) with { CallTextWithoutReturning = ((JsonReturningFloatRoundedFinding)finding).CallText },
        finding => ((JsonReturningFloatRoundedFinding)finding) with { CallText = "JSON_ARRAY(Id RETURNING json)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(FloatColumn, Floats, "SELECT CAST(JSON_ARRAY(F RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;"),
        new("real-column", Floats, "SELECT CAST(JSON_ARRAY(R RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", FloatColumn),
        new("aggregate", Floats, "SELECT CAST(JSON_ARRAYAGG(F RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", FloatColumn),
        new("json-modify-float", Floats, "SELECT CAST(JSON_MODIFY(J, '$.x', F) AS NVARCHAR(MAX)) AS J FROM dbo.T;", FloatColumn),
        new("vector-in-json-array", Floats, "SELECT CAST(JSON_ARRAY(V RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", FloatColumn),
        new("cast-vector-to-json", Floats, "SELECT CAST(CAST(V AS JSON) AS NVARCHAR(MAX)) AS J FROM dbo.T;", FloatColumn),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("decimal-column", Decimals, "SELECT CAST(JSON_ARRAY(F RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;"), FloatColumn, OwnSetup: true),
        new(new("json-modify-nvarchar", Decimals, "SELECT JSON_MODIFY(J, '$.x', CAST(1.123456789012345 AS FLOAT)) AS J FROM dbo.T;", "nvarchar-target"), FloatColumn,
            f => ((JsonReturningFloatRoundedFinding)f) with { FunctionName = "JSON_MODIFY", CallText = "JSON_MODIFY(J, '$.x', CAST(1.123456789012345 AS FLOAT))", CallTextWithoutReturning = "JSON_MODIFY(CAST(J AS NVARCHAR(MAX)), '$.x', CAST(1.123456789012345 AS FLOAT))" },
            OwnSetup: true),
    ];
}
