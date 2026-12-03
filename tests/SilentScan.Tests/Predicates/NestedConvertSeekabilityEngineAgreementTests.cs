using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
[Trait("Rule", FindingRuleIds.ExpressionDerivedRuleId)]
public sealed class NestedConvertSeekabilityEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record ConvertCase(string Name, string Parameters, string Source, string Predicate, bool Seekable);

    private static readonly ConvertCase[] Cases =
    [
        new("RedundantOuterOnNotNull", "@b BIGINT = 5", "dbo.K", "CAST(CAST(A AS BIGINT) AS BIGINT) = @b", true),
        new("RedundantOuterConvertSyntax", "@b BIGINT = 5", "dbo.K", "CONVERT(BIGINT, CONVERT(BIGINT, A)) = @b", true),
        new("RedundantInnerOnNullable", "@b BIGINT = 5", "dbo.K", "CAST(CAST(An AS INT) AS BIGINT) = @b", true),
        new("InnerKeptOnNotNull", "@b BIGINT = 5", "dbo.K", "CAST(CAST(A AS INT) AS BIGINT) = @b", false),
        new("TwoTypeChanges", "@d DECIMAL(20,0) = 5", "dbo.K", "CAST(CAST(A AS BIGINT) AS DECIMAL(20,0)) = @d", false),
        new("StringWidenAfterRedundantInner", "@n NVARCHAR(20) = N'a'", "dbo.K", "CAST(CAST(Sn AS VARCHAR(20)) AS NVARCHAR(20)) = @n", true),
        new("StringWidenInnerKeptOnNotNull", "@n NVARCHAR(20) = N'a'", "dbo.K", "CAST(CAST(S AS VARCHAR(20)) AS NVARCHAR(20)) = @n", false),
        new("StyledInnerIsKept", "@n NVARCHAR(20) = N'a'", "dbo.K", "CAST(CONVERT(VARCHAR(20), Sn, 0) AS NVARCHAR(20)) = @n", false),
        new("RedundantOuterOverKeptNotNullInner", "@i INT = 5", "dbo.K", "CAST(CAST(A AS INT) AS INT) = @i", true),
        new("RedundantLayersAroundOneConversion", "@b BIGINT = 5", "dbo.K", "CAST(CAST(CAST(An AS INT) AS BIGINT) AS BIGINT) = @b", true),
        new("ThreeTypeChanges", "@f FLOAT = 5", "dbo.K", "CAST(CAST(CAST(A AS BIGINT) AS DECIMAL(20,0)) AS FLOAT) = @f", false),
        new("TryCastInnerOnNullable", "@b BIGINT = 5", "dbo.K", "CAST(TRY_CAST(An AS INT) AS BIGINT) = @b", true),
        new("NarrowedAgainstInt", "@i INT = 5", "dbo.K", "CAST(A AS SMALLINT) = @i", true),
        new("NarrowedAgainstIntLessThan", "@i INT = 5", "dbo.K", "CAST(A AS SMALLINT) < @i", true),
        new("NarrowedAgainstSameType", "@s SMALLINT = 5", "dbo.K", "CAST(A AS SMALLINT) = @s", true),
        new("NarrowedAgainstLowerPrecedence", "@t TINYINT = 5", "dbo.K", "CAST(A AS SMALLINT) = @t", true),
        new("WidenedAgainstInt", "@i INT = 5", "dbo.K", "CAST(A AS BIGINT) = @i", true),
        new("WidenedAgainstDecimal", "@d DECIMAL(10,2) = 5", "dbo.K", "CAST(A AS BIGINT) = @d", true),
        new("DateAgainstDatetime", "@t DATETIME = '2024-01-01'", "dbo.K", "CAST(D AS DATE) = @t", true),
        new("DateAgainstDatetime2", "@t DATETIME2 = '2024-01-01'", "dbo.K", "CAST(D AS DATE) = @t", true),
        new("DateAgainstDate", "@t DATE = '2024-01-01'", "dbo.K", "CAST(D AS DATE) = @t", true),
        new("ViewRedundantOuter", "@b BIGINT = 5", "dbo.VRedundant", "X = @b", true),
        new("ViewInnerKeptOnNotNull", "@b BIGINT = 5", "dbo.VKept", "X = @b", false),
        new("ViewNarrowedAgainstInt", "@i INT = 5", "dbo.VSmall", "X = @i", true),
        new("ViewNarrowedAgainstSameType", "@s SMALLINT = 5", "dbo.VSmall", "X = @s", true),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl => SchemaDdl + string.Concat(Cases.Select(ProcedureDdl));

    private static string SchemaDdl => """
        CREATE TABLE dbo.K (
            Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, An INT NULL,
            S VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, Sn VARCHAR(20) COLLATE Latin1_General_CI_AS NULL,
            D DATETIME NOT NULL);
        GO
        CREATE INDEX IX_A ON dbo.K (A);
        CREATE INDEX IX_An ON dbo.K (An);
        CREATE INDEX IX_S ON dbo.K (S);
        CREATE INDEX IX_Sn ON dbo.K (Sn);
        CREATE INDEX IX_D ON dbo.K (D);
        GO
        CREATE VIEW dbo.VRedundant AS SELECT Id, CAST(CAST(A AS BIGINT) AS BIGINT) AS X FROM dbo.K;
        GO
        CREATE VIEW dbo.VKept AS SELECT Id, CAST(CAST(A AS INT) AS BIGINT) AS X FROM dbo.K;
        GO
        CREATE VIEW dbo.VSmall AS SELECT Id, CAST(A AS SMALLINT) AS X FROM dbo.K;
        GO

        """;

    private static string ProcedureDdl(ConvertCase c) =>
        $"CREATE PROCEDURE dbo.{c.Name} {c.Parameters} AS SELECT Id FROM {c.Source} WITH (FORCESEEK) WHERE {c.Predicate};\nGO\n";

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        var findings = report.FindingsByRuleId.Values.SelectMany(items => items).ToList();
        return
        [
            .. findings.OfType<SargabilityFinding>().Select(f => f.SourcePath),
            .. findings.OfType<ExpressionDerivedFinding>().Select(f => f.SourcePath),
        ];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheConversionExactlyWhereTheEngineCannotSeekThroughIt(string name)
    {
        var convert = Cases.Single(c => c.Name == name);

        var engineError = await SqlErrorNumberAsync($"EXEC dbo.{name};");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.{name}");

        Assert.Equal(convert.Seekable ? null : NoPlanBecauseOfHints, engineError);
        Assert.Equal(!convert.Seekable, flagged);
    }
}
