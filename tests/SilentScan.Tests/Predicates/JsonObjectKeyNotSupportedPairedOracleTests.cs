using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.JsonObjectKeyNotSupportedRuleId)]
public sealed class JsonObjectKeyNotSupportedPairedOracleTests : RuleOracle
{
    private const string CharKey = "char-column-key";

    private const string Keys = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, C CHAR(3) NOT NULL, N NCHAR(3) NOT NULL, V VARCHAR(3) NOT NULL, M MONEY NOT NULL, G UNIQUEIDENTIFIER NOT NULL, B VARBINARY(3) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, C, N, V, M, G, B) VALUES (1, 'abc', N'abc', 'abc', 5, '6F9619FF-8B86-D011-B42D-00C04FC964FF', 0x0102);
        GO
        """;

    private const string VarcharKeys = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, C VARCHAR(3) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, C) VALUES (1, 'abc');
        GO
        """;

    private const string NvarcharKeys = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, C NVARCHAR(3) NOT NULL);
        GO
        INSERT INTO dbo.T (Id, C) VALUES (1, N'abc');
        GO
        """;

    protected override int? MinimumCompatibilityLevel => 170;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((JsonObjectKeyNotSupportedFinding)finding) with { CallTextWithoutReturning = ((JsonObjectKeyNotSupportedFinding)finding).CallText },
        finding => ((JsonObjectKeyNotSupportedFinding)finding) with { CallText = "JSON_OBJECT(Id: 1 RETURNING json)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(CharKey, Keys, "SELECT CAST(JSON_OBJECT(C: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;"),
        new("nchar-column-key", Keys, "SELECT CAST(JSON_OBJECT(N: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", CharKey),
        new("money-column-key", Keys, "SELECT CAST(JSON_OBJECT(M: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", CharKey),
        new("uniqueidentifier-column-key", Keys, "SELECT CAST(JSON_OBJECT(G: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", CharKey),
        new("varbinary-column-key", Keys, "SELECT CAST(JSON_OBJECT(B: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;", CharKey),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("varchar-column-key", VarcharKeys, "SELECT CAST(JSON_OBJECT(C: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;"), CharKey, OwnSetup: true),
        new(new("nvarchar-column-key", NvarcharKeys, "SELECT CAST(JSON_OBJECT(C: Id RETURNING json) AS NVARCHAR(MAX)) AS J FROM dbo.T;"), CharKey, OwnSetup: true),
    ];
}
