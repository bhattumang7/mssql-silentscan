using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public abstract class NewRuleSilentShapesEngineAgreementTests : OracleTestFixture
{
    private sealed record Shape(string Name, string Body);

    private static readonly Shape[] Shapes =
    [
        new("SubqueryColumnOnTable", "SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM dbo.U);"),
        new("SubqueryColumnOnView", "SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM dbo.VT);"),
        new("SubqueryColumnOnSynonym", "SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM dbo.SynT);"),
        new("SubqueryColumnOnTempTable", "CREATE TABLE #x (Id INT); SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM #x);"),
        new("SubqueryColumnOnTableVariable", "DECLARE @v TABLE (Id INT); SELECT Id FROM dbo.T WHERE Id IN (SELECT Id FROM @v);"),
        new("SubqueryColumnOnDerivedTable", "SELECT Id FROM dbo.T WHERE Id IN (SELECT X FROM (SELECT Id AS X FROM dbo.U) AS q);"),
        new("SubqueryColumnQualified", "SELECT Id FROM dbo.T WHERE Id IN (SELECT dbo.U.Id FROM dbo.U);"),
        new("InsertTopWithoutOrderBy", "INSERT TOP (3) INTO dbo.U (Id, K, V) SELECT Id, I, I FROM dbo.T;"),
        new("InsertSelectTopOrdered", "INSERT INTO dbo.U (Id, K, V) SELECT TOP (3) Id, I, I FROM dbo.T ORDER BY Id;"),
        new("LagDefaultFitsInteger", "SELECT LAG(I, 1, 0) OVER (ORDER BY Id) FROM dbo.T;"),
        new("LagDefaultFitsScale", "SELECT LAG(M, 1, 1.25) OVER (ORDER BY Id) FROM dbo.T;"),
        new("LagDefaultFitsLength", "SELECT LAG(S, 1, 'abc') OVER (ORDER BY Id) FROM dbo.T;"),
        new("LagDefaultNull", "SELECT LAG(I, 1, NULL) OVER (ORDER BY Id) FROM dbo.T;"),
        new("LagDefaultVariable", "DECLARE @d INT = 1; SELECT LAG(I, 1, @d) OVER (ORDER BY Id) FROM dbo.T;"),
        new("FloorByFloat", "SELECT CAST(FLOOR(CAST(D AS FLOAT)) AS DATETIME) FROM dbo.T;"),
        new("FloorByDate", "SELECT CAST(CAST(D AS DATE) AS DATETIME) FROM dbo.T;"),
        new("FloorOfIntegerColumn", "SELECT CAST(CAST(I AS BIGINT) AS DATETIME) FROM dbo.T;"),
        new("FloorOfDateTime2", "SELECT CAST(CAST(D2 AS DATE) AS DATETIME) FROM dbo.T;"),
        new("ChooseVariableIndex", "DECLARE @i INT = 2; SELECT CHOOSE(@i, 'a', 'b', 'c');"),
        new("ChooseColumnIndex", "SELECT CHOOSE(I % 3 + 1, 'a', 'b', 'c') FROM dbo.T;"),
        new("ChooseRandomChoice", "SELECT CHOOSE(1, CAST(NEWID() AS VARCHAR(36)), 'b') FROM dbo.T;"),
        new("DynamicSetNoCount", "EXEC ('SET NOCOUNT ON; SELECT 1');"),
        new("DynamicSetVariable", "DECLARE @s NVARCHAR(100) = N'SET NOCOUNT ON'; EXEC (@s);"),
        new("DynamicSetContextInfo", "EXEC ('SET CONTEXT_INFO 0x01');"),
        new("DynamicSetXactAbort", "EXEC ('SET XACT_ABORT ON');"),
        new("DynamicSetWithQuery", "EXEC sp_executesql N'SET NOCOUNT ON; SELECT 1';"),
        new("RadiansVariable", "DECLARE @f FLOAT = 90; SELECT RADIANS(@f);"),
        new("RadiansFloatColumn", "SELECT RADIANS(F) FROM dbo.T;"),
        new("RadiansDecimalColumn", "SELECT RADIANS(M) FROM dbo.T;"),
        new("RadiansDecimalLiteral", "SELECT RADIANS(180.0);"),
        new("RadiansCastToFloat", "SELECT RADIANS(CAST(I AS FLOAT)) FROM dbo.T;"),
        new("RadiansZero", "SELECT RADIANS(0);"),
        new("CopiedSingleValueIn", "SELECT Id FROM dbo.T WHERE I IN (1);"),
        new("CopiedDeterministicIn", "SELECT Id FROM dbo.T WHERE I IN (1, 2);"),
        new("CopiedColumnFreeRandom", "SELECT Id FROM dbo.T WHERE ABS(CHECKSUM(NEWID())) % 3 IN (0, 1);"),
        new("CopiedDeterministicBetween", "SELECT Id FROM dbo.T WHERE I BETWEEN 1 AND 5;"),
        new("MergeSameDecimal", "SELECT CASE WHEN I > 0 THEN M ELSE M END FROM dbo.T;"),
        new("MergeSameString", "SELECT COALESCE(S, S) FROM dbo.T;"),
        new("MergeIntegerLiterals", "SELECT IIF(I > 0, 1, 2) FROM dbo.T;"),
        new("MergeDecimalWithInteger", "SELECT CASE WHEN I > 0 THEN M ELSE I END FROM dbo.T;"),
        new("MergeStringWithShortLiteral", "SELECT CASE WHEN I > 0 THEN S ELSE 'x' END FROM dbo.T;"),
        new("AggregateIntegerPlusOne", "SELECT SUM(I) + 1 FROM dbo.T;"),
        new("AggregateDecimalPlusColumn", "SELECT SUM(M) + M FROM dbo.T GROUP BY M;"),
        new("AggregateDecimalPlusAggregate", "SELECT SUM(M) + SUM(M) FROM dbo.T;"),
        new("LikeDateTime2Digits", "SELECT Id FROM dbo.T WHERE D2 LIKE '2024%';"),
        new("LikeDateDigits", "SELECT Id FROM dbo.T WHERE DT LIKE '2024%';"),
        new("LikeVarcharDigits", "SELECT Id FROM dbo.T WHERE S LIKE '2024%';"),
        new("LikeDateTimeMonthName", "SELECT Id FROM dbo.T WHERE D LIKE 'Jan%';"),
        new("LikeDateTimeVariable", "DECLARE @p VARCHAR(10) = '2024%'; SELECT Id FROM dbo.T WHERE D LIKE @p;"),
        new("WritebackSingleTable", "DECLARE @v BIGINT = 0; SELECT @v = @v + I FROM dbo.T;"),
        new("WritebackMaxDopOne", "DECLARE @v BIGINT = 0; SELECT @v = @v + a.I FROM dbo.T AS a JOIN dbo.T AS b ON a.Id = b.Id OPTION (MAXDOP 1);"),
        new("WritebackWithoutSelfRead", "DECLARE @v BIGINT = 0; SELECT @v = a.I FROM dbo.T AS a JOIN dbo.T AS b ON a.Id = b.Id;"),
        new("WritebackReadInWhere", "DECLARE @v BIGINT = 0; SELECT @v = a.I FROM dbo.T AS a JOIN dbo.T AS b ON a.Id = b.Id WHERE a.I > @v;"),
        new("WritebackSetOfSubquery", "DECLARE @v BIGINT = 0; SET @v = @v + (SELECT SUM(a.I) FROM dbo.T AS a JOIN dbo.T AS b ON a.Id = b.Id);"),
        new("LikeVariableThenWildcard", "DECLARE @p VARCHAR(10) = 'a'; SELECT Id FROM dbo.T WHERE S LIKE @p + '%';"),
        new("LikeConcatVariableThenWildcard", "DECLARE @p VARCHAR(10) = 'a'; SELECT Id FROM dbo.T WHERE S LIKE CONCAT(@p, '%');"),
        new("LikeLiteralPrefixThenVariable", "DECLARE @p VARCHAR(10) = 'a'; SELECT Id FROM dbo.T WHERE S LIKE 'ab' + @p;"),
        new("LikeLeadingWildcardBesideKeySeek", "DECLARE @p VARCHAR(10) = 'a'; SELECT Id FROM dbo.T WHERE Id = 5 AND S LIKE '%' + @p;"),
        new("ConvertLiteralStyle", "SELECT Id FROM dbo.T WHERE CONVERT(BIGINT, Id, 0) = 5;"),
        new("ConvertConstantStyle", "SELECT Id FROM dbo.T WHERE CONVERT(DATETIME2(7), D2, 100 + 21) = '2024-01-01';"),
        new("ConvertVariableStyleOnOtherSide", "DECLARE @s INT = 0; SELECT Id FROM dbo.T WHERE Id = CONVERT(INT, '5', @s);"),
        new("ConvertVariableStyleBesideKeySeek", "DECLARE @s INT = 0; SELECT Id FROM dbo.T WHERE Id = 5 AND CONVERT(BIGINT, I, @s) = 5;"),
        new("UpdateFromUniqueDerived", "UPDATE t SET t.V = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.UU) AS s ON t.Id = s.K;"),
        new("UpdateFromTopDerived", "UPDATE t SET t.V = s.V FROM dbo.Tgt AS t JOIN (SELECT TOP (1) K, V FROM dbo.U ORDER BY V) AS s ON t.Id = s.K;"),
        new("UpdateFromGroupedDerived", "UPDATE t SET t.V = s.V FROM dbo.Tgt AS t JOIN (SELECT K, MAX(V) AS V FROM dbo.U GROUP BY K) AS s ON t.Id = s.K;"),
        new("UpdateFromViewDerived", "UPDATE t SET t.V = s.Id FROM dbo.Tgt AS t JOIN (SELECT Id, S FROM dbo.VT) AS s ON t.Id = s.Id;"),
        new("UpdateFromTempTableDerived", "CREATE TABLE #s (K INT, V INT); UPDATE t SET t.V = s.V FROM dbo.Tgt AS t JOIN (SELECT K, V FROM #s) AS s ON t.Id = s.K;"),
        new("UpdateFromJoinedDerived", "UPDATE t SET t.V = s.V FROM dbo.Tgt AS t JOIN (SELECT a.K, a.V FROM dbo.U AS a JOIN dbo.UU AS b ON a.K = b.K) AS s ON t.Id = s.K;"),
        new("UpdateFromDerivedWithColumnList", "UPDATE t SET t.V = s.b FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.U) AS s (a, b) ON t.Id = s.a;"),
        new("UpdateFromDerivedSetReadsKey", "UPDATE t SET t.V = s.K FROM dbo.Tgt AS t JOIN (SELECT K, V FROM dbo.U) AS s ON t.Id = s.K;"),
        new("UpdateFromGroupedCte", "WITH s AS (SELECT K, MAX(V) AS V FROM dbo.U GROUP BY K) UPDATE t SET t.V = s.V FROM dbo.Tgt AS t JOIN s ON t.Id = s.K;"),
        new("IgnoreDupIntoTempTable", "CREATE TABLE #k (K INT); INSERT INTO #k (K) SELECT I FROM dbo.T;"),
        new("IgnoreDupSingleValuesRow", "INSERT INTO dbo.Keyed (K) SELECT v.K FROM (VALUES (1)) AS v (K);"),
        new("IgnoreDupSelectTopOne", "INSERT INTO dbo.Keyed (K) SELECT TOP (1) I FROM dbo.T ORDER BY Id;"),
        new("IgnoreDupThroughView", "INSERT INTO dbo.VKeyed (K) SELECT I FROM dbo.T;"),
        new("IgnoreDupNotExists", "INSERT INTO dbo.Keyed (K) SELECT I FROM dbo.T AS x WHERE NOT EXISTS (SELECT 1 FROM dbo.Keyed AS k WHERE k.K = x.I);"),
        new("IgnoreDupAntiJoin", "INSERT INTO dbo.Keyed (K) SELECT x.I FROM dbo.T AS x LEFT JOIN dbo.Keyed AS k ON k.K = x.I WHERE k.K IS NULL;"),
        new("IgnoreDupWithOutput", "INSERT INTO dbo.Keyed (K) OUTPUT inserted.K SELECT I FROM dbo.T;"),
        new("CteRandomColumnReadOnce", "WITH c AS (SELECT Id, NEWID() AS g FROM dbo.T) SELECT a.g FROM c AS a JOIN c AS b ON a.Id = b.Id;"),
        new("CteRandomColumnSingleReference", "WITH c AS (SELECT Id, NEWID() AS g FROM dbo.T) SELECT a.g, a.g FROM c AS a;"),
        new("CteRandomColumnWithColumnList", "WITH c (x, y) AS (SELECT Id, NEWID() FROM dbo.T) SELECT a.y FROM c AS a JOIN c AS b ON a.y = b.y;"),
        new("CteRandomColumnWithTop", "WITH c AS (SELECT TOP (3) Id, NEWID() AS g FROM dbo.T ORDER BY Id) SELECT a.g FROM c AS a JOIN c AS b ON a.g = b.g;"),
    ];

    public static TheoryData<string> ShapeNames() => [.. Shapes.Select(s => s.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, I INT NOT NULL, D DATETIME NOT NULL, D2 DATETIME2 NOT NULL, DT DATE NOT NULL, M DECIMAL(10,2) NOT NULL, F FLOAT NOT NULL, S VARCHAR(20) NOT NULL, B VARBINARY(100) NOT NULL);
        GO
        CREATE TABLE dbo.U (Id INT NOT NULL, K INT NOT NULL, V INT NOT NULL);
        GO
        CREATE TABLE dbo.UU (K INT NOT NULL, V INT NOT NULL);
        GO
        CREATE UNIQUE INDEX UX_UU ON dbo.UU (K);
        GO
        CREATE TABLE dbo.Tgt (Id INT NOT NULL PRIMARY KEY, V INT NULL);
        GO
        CREATE TABLE dbo.Keyed (K INT NOT NULL);
        GO
        CREATE UNIQUE INDEX UX_Keyed ON dbo.Keyed (K) WITH (IGNORE_DUP_KEY = ON);
        GO
        CREATE VIEW dbo.VT AS SELECT Id, S FROM dbo.T;
        GO
        CREATE VIEW dbo.VKeyed AS SELECT K FROM dbo.Keyed;
        GO
        CREATE SYNONYM dbo.SynT FOR dbo.T;
        GO

        """
        + string.Concat(Shapes.Select(s => $"CREATE PROCEDURE dbo.P_{s.Name} AS BEGIN {s.Body} END\nGO\n"));

    private static bool IsNewRuleFinding(IFinding finding) => finding switch
    {
        ControlFlowRiskFinding f => f.Kind is ControlFlowRiskFindingKind.SubqueryColumnBindsToOuterQuery
            or ControlFlowRiskFindingKind.LikeOnDateTimeDigitPattern or ControlFlowRiskFindingKind.InsertTopIgnoresOrderBy
            or ControlFlowRiskFindingKind.LagLeadDefaultConverted or ControlFlowRiskFindingKind.DateTimeFloorByIntegerCast
            or ControlFlowRiskFindingKind.ChooseNondeterministicIndex or ControlFlowRiskFindingKind.DynamicSetHasNoEffect
            or ControlFlowRiskFindingKind.IntegerRadiansDegrees or ControlFlowRiskFindingKind.NonDeterministicOperandCopied
            or ControlFlowRiskFindingKind.BranchTypeMergeLoss or ControlFlowRiskFindingKind.AggregateDecimalScaleCut,
        ForcedSerialFinding f => f.Kind == ForcedSerialFindingKind.UpdatingWritebackVariable,
        SargabilityFinding f => f.Kind is SargabilityFindingKind.LeadingWildcardLike or SargabilityFindingKind.CastOrConvertOnColumn,
        NonUniqueUpdateSourceFinding => true,
        QueryAntiPatternFinding f => f.Kind == QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop,
        MultiReferencedCteFinding f => f.NonDeterministicColumn is not null,
        _ => false,
    };

    [Theory]
    [MemberData(nameof(ShapeNames))]
    public async Task NewRulesStaySilentWhereTheServerResultIsNotWrongOrSlow(string name)
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings)
            .Where(finding => IsNewRuleFinding(finding) && finding.Location.SourcePath == $"dbo.P_{name}")
            .Select(finding => finding.GetType().Name)
            .ToList();

        Assert.Empty(flagged);
    }
}

public sealed class NewRuleSilentShapesOnDockerTests : NewRuleSilentShapesEngineAgreementTests
{
}

public sealed class NewRuleSilentShapesOnLatestTests : NewRuleSilentShapesEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
