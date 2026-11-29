using SilentScan.Tests.Support;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class ControlFlowAndStatementSemanticsEngineFactOracleTests : OracleTestFixture
{
    [Theory]
    [InlineData("c = 'a' AND c = 'a '", "Latin1_General_CS_AS", 1)]
    [InlineData("c = 'a' AND c = 'a '", "Latin1_General_100_BIN2", 1)]
    [InlineData("c = N'a' AND c = N'\uFF41'", "Latin1_General_CS_AS", 1)]
    [InlineData("c = N'a' AND c = N'\uFF41'", "Latin1_General_100_BIN2", 0)]
    [InlineData("c = 'a' AND c NOT LIKE 'a'", "Latin1_General_100_BIN2", 1)]
    public async Task TwoLiteralPredicates_CanBothHoldUnlessTheLiteralsDifferBinarilyBeyondPadding(string predicate, string collation, int rows)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM (SELECT CAST('a' AS NCHAR(3)) COLLATE {collation} AS c) AS t WHERE {predicate};";

        Assert.Equal(rows, (int)(await command.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData("Latin1_General_CS_AS", false)]
    [InlineData("Latin1_General_100_CS_AS", false)]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", false)]
    [InlineData("Welsh_100_CS_AS", true)]
    public async Task DistinctPrintableAsciiStrings_CompareEqualOnlyOutsideTheLatinGeneralCaseSensitiveCollations(string collation, bool someAreEqual)
    {
        var collapsed = await ScalarAsync<int>(
            $"""
            WITH c AS (SELECT TOP (95) CHAR(31 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) AS ch FROM sys.all_objects),
            s AS (SELECT CAST(RTRIM(ch) AS VARCHAR(2)) COLLATE Latin1_General_100_BIN2 AS v FROM c
                  UNION SELECT CAST(RTRIM(a.ch + b.ch) AS VARCHAR(2)) COLLATE Latin1_General_100_BIN2 FROM c AS a CROSS JOIN c AS b)
            SELECT COUNT(*) - COUNT(DISTINCT v COLLATE {collation}) FROM s;
            """);

        Assert.Equal(someAreEqual, collapsed > 0);
    }

    [Theory]
    [InlineData("VARCHAR(20)", "SQL_Latin1_General_CP1_CI_AS", "")]
    [InlineData("VARCHAR(20)", "Latin1_General_CI_AS", "")]
    [InlineData("VARCHAR(20)", "SQL_Latin1_General_CP1_CS_AS", "")]
    [InlineData("VARCHAR(20)", "Latin1_General_BIN2", "")]
    [InlineData("CHAR(20)", "Latin1_General_CI_AS", "")]
    [InlineData("VARCHAR(20)", "Latin1_General_100_CI_AI_SC_UTF8", "")]
    [InlineData("NVARCHAR(20)", "Latin1_General_CI_AS", "N")]
    public async Task AValueEqualToAnAsciiLiteralAlsoMatchesItAsALikePatternWhereTheScannerAssumesSo(string type, string collation, string prefix)
    {
        var escaping = await ScalarAsync<int>(
            $"""
            WITH n AS (SELECT TOP (256) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects),
            ch AS (SELECT CAST(CHAR(i) AS VARCHAR(4)) AS c FROM n),
            lits AS (SELECT l FROM (VALUES ('ab'), ('ss'), ('ae'), ('aa'), ('a'), ('co-op')) AS v(l)),
            vals AS (
                SELECT l, CAST(x AS {type}) COLLATE {collation} AS x
                FROM lits CROSS JOIN ch AS a
                CROSS APPLY (VALUES (a.c), (a.c + l), (l + a.c), (l + ' '), (STUFF(l, 2, 0, a.c)), (a.c + a.c)) AS v(x))
            SELECT COUNT(*) FROM vals WHERE x = {prefix}'a' AND x NOT LIKE {prefix}'a'
                OR x = {prefix}'aa' AND x NOT LIKE {prefix}'aa'
                OR x = l AND x NOT LIKE l;
            """);
        var column = new SilentScan.Core.TypeInference.SqlType(
            type.StartsWith('N') ? SilentScan.Core.TypeInference.SqlTypeCategory.NVarChar : SilentScan.Core.TypeInference.SqlTypeCategory.VarChar,
            Collation: new SilentScan.Core.TypeInference.Collation(collation));

        Assert.Equal(column.LikeAgreesWithAsciiEquality, escaping == 0);
    }

    [Fact]
    public async Task AnUnqualifiedColumnBindsToTheInnerRowsetBeforeTheOuterOne()
    {
        var matches = await ScalarAsync<int>(
            """SELECT COUNT(*) FROM (VALUES (1)) AS a (code) WHERE 99 IN (SELECT code FROM OPENJSON(N'[{"code":99}]') WITH (code INT));""");

        Assert.Equal(1, matches);
    }

    protected override string Ddl => """
        CREATE TABLE dbo.N (Id INT, V INT NULL);
        INSERT INTO dbo.N VALUES (1, NULL), (2, 5);
        GO
        CREATE TABLE dbo.A1 (Id INT IDENTITY(1,1), V INT);
        CREATE TABLE dbo.Aud (Id INT IDENTITY(1000,1), Note INT);
        GO
        CREATE TRIGGER dbo.trg_A1 ON dbo.A1 AFTER INSERT AS INSERT INTO dbo.Aud (Note) VALUES (1);
        GO
        CREATE PROCEDURE dbo.GlobalCursor AS BEGIN DECLARE c CURSOR FOR SELECT 1; OPEN c; END;
        GO
        CREATE PROCEDURE dbo.LocalCursor AS BEGIN DECLARE c CURSOR LOCAL FOR SELECT 1; OPEN c; END;
        GO
        CREATE TABLE dbo.X (a INT);
        CREATE TABLE dbo.Y (b INT);
        INSERT INTO dbo.X VALUES (1), (2), (3);
        INSERT INTO dbo.Y VALUES (1), (2), (3), (4);
        GO
        GO
        CREATE TABLE dbo.W (Id INT, V INT);
        INSERT INTO dbo.W VALUES (1, 0), (2, 0), (3, 0);
        GO
        CREATE TABLE dbo.H (K INT, V INT);
        INSERT INTO dbo.H VALUES (1, 1), (1, 2), (2, 3);
        GO
        CREATE TABLE dbo.O (X INT, Y INT);
        INSERT INTO dbo.O VALUES (1, 9), (2, 8);
        GO
        CREATE TABLE dbo.Dk (AId INT NOT NULL, Kind INT NOT NULL);
        CREATE UNIQUE INDEX UX_Dk ON dbo.Dk(AId, Kind);
        INSERT INTO dbo.Dk VALUES (1, 1), (1, 2);
        GO
        CREATE TABLE dbo.Pa (Id INT NOT NULL, Grp INT NOT NULL);
        CREATE TABLE dbo.Pb (PaId INT NOT NULL, Tag INT NOT NULL);
        INSERT INTO dbo.Pa VALUES (1, 1), (2, 1);
        INSERT INTO dbo.Pb VALUES (1, 7), (1, 8), (2, 7);
        CREATE TABLE dbo.Pu (PaId INT NOT NULL, Tag INT NOT NULL);
        CREATE UNIQUE INDEX UX_Pu ON dbo.Pu(PaId);
        INSERT INTO dbo.Pu VALUES (1, 7), (2, 7);
        GO
        """;

    [Fact]
    [Trait("Rule", FindingRuleIds.DeprecatedSyntaxEqualsNullComparisonRuleId)]
    [Trait("Rule", FindingRuleIds.DeprecatedSyntaxNotEqualsNullComparisonRuleId)]
    public async Task EqualsAndNotEqualsNull_MatchNoRows_WhileIsNullMatches()
    {
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.N WHERE V = NULL;"));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.N WHERE V <> NULL;"));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.N WHERE V IS NULL;"));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.N WHERE V IS NOT NULL;"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ControlFlowRiskCaseExpressionMissingElseRuleId)]
    public async Task SimpleCaseWithNoMatchAndNoElse_ReturnsNull_ElseControlDoesNot()
    {
        Assert.Null(await ScalarAsync<string>("SELECT CASE 5 WHEN 1 THEN 'a' WHEN 2 THEN 'b' END;"));
        Assert.Equal("z", await ScalarAsync<string>("SELECT CASE 5 WHEN 1 THEN 'a' WHEN 2 THEN 'b' ELSE 'z' END;"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ControlFlowRiskCaseExpressionMissingElseRuleId)]
    public async Task SimpleCaseCoveringEveryDatepartValue_NeverReturnsNull_PartialCoverageDoes()
    {
        const string days = "WITH d AS (SELECT TOP (14) DATEADD(DAY, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), '2024-01-01') AS v FROM sys.all_objects) ";
        const string covered = "CASE DATEPART(dw, v) WHEN 1 THEN 'a' WHEN 2 THEN 'a' WHEN 3 THEN 'a' WHEN 4 THEN 'a' WHEN 5 THEN 'a' WHEN 6 THEN 'a' WHEN 7 THEN 'a' END";
        const string partial = "CASE DATEPART(dw, v) WHEN 1 THEN 'a' WHEN 2 THEN 'a' WHEN 3 THEN 'a' WHEN 4 THEN 'a' WHEN 5 THEN 'a' WHEN 6 THEN 'a' END";

        for (var first = 1; first <= 7; first++)
        {
            var prefix = $"SET DATEFIRST {first}; " + days;
            Assert.Equal(0, await ScalarAsync<int>(prefix + $"SELECT SUM(CASE WHEN {covered} IS NULL THEN 1 ELSE 0 END) FROM d;"));
            Assert.Equal(2, await ScalarAsync<int>(prefix + $"SELECT SUM(CASE WHEN {partial} IS NULL THEN 1 ELSE 0 END) FROM d;"));
        }
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ControlFlowRiskNonDeterministicCaseInputRuleId)]
    public async Task SimpleCaseOverNewid_IsReEvaluatedPerWhen_DeterministicControlNeverYieldsNull()
    {
        const string rows = "WITH n AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) r FROM sys.all_objects a CROSS JOIN sys.all_objects b) ";
        var nondeterministic = await ScalarAsync<int>(rows + "SELECT SUM(CASE WHEN x IS NULL THEN 1 ELSE 0 END) FROM (SELECT CASE ABS(CHECKSUM(NEWID())) % 3 WHEN 0 THEN 'a' WHEN 1 THEN 'b' WHEN 2 THEN 'c' END AS x FROM n) q;");
        var deterministic = await ScalarAsync<int>(rows + "SELECT SUM(CASE WHEN x IS NULL THEN 1 ELSE 0 END) FROM (SELECT CASE r % 3 WHEN 0 THEN 'a' WHEN 1 THEN 'b' WHEN 2 THEN 'c' END AS x FROM n) q;");

        Assert.True(nondeterministic > 0);
        Assert.Equal(0, deterministic);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ControlFlowRiskNonDeterministicCaseInputRuleId)]
    public async Task SimpleCaseOverSeededRand_ReSeedsPerWhen_SoItMatchesLikeADeterministicInput_WhileUnseededRandDoesNot()
    {
        Assert.Equal("matched", await ScalarAsync<string>("DECLARE @v FLOAT = RAND(5); SELECT CASE RAND(5) WHEN @v THEN 'matched' ELSE 'no' END;"));
        Assert.Equal("equal", await ScalarAsync<string>("SELECT CASE WHEN RAND(5) = RAND(5) THEN 'equal' ELSE 'differ' END;"));
        Assert.Equal("differ", await ScalarAsync<string>("SELECT CASE WHEN RAND() = RAND() THEN 'equal' ELSE 'differ' END;"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationReplicateResultTruncatedRuleId)]
    public async Task ReplicatePastTheCap_KeepsOnlyWholeCopies_AndAMaxTypedSourceKeepsEverything()
    {
        Assert.Equal(8000, await ScalarAsync<int>("SELECT LEN(REPLICATE('abcdefghij', 900));"));
        Assert.Equal(7998, await ScalarAsync<int>("SELECT LEN(REPLICATE('abc', 4000));"));
        Assert.Equal(3999, await ScalarAsync<int>("SELECT LEN(REPLICATE(N'abc', 4000));"));
        Assert.Equal(12000, await ScalarAsync<int>("SELECT LEN(REPLICATE(CAST('abc' AS VARCHAR(MAX)), 4000));"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ControlFlowRiskLegacyIdentityIntrinsicRuleId)]
    public async Task AtAtIdentityReturnsTriggerScopeValue_ScopeIdentityReturnsOwnScopeValue()
    {
        var rows = await RowsAsync("INSERT INTO dbo.A1 (V) VALUES (1); SELECT CAST(@@IDENTITY AS INT), CAST(SCOPE_IDENTITY() AS INT);");

        Assert.Equal(1000, rows[0][0]);
        Assert.Equal(1, rows[0][1]);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.CartesianJoinCommaJoinRuleId)]
    [Trait("Rule", FindingRuleIds.CartesianJoinExplicitCrossJoinRuleId)]
    public async Task CommaAndCrossJoinWithoutPredicate_ProduceFullProduct_PredicateControlDoesNot()
    {
        Assert.Equal(12, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.X, dbo.Y;"));
        Assert.Equal(12, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.X CROSS JOIN dbo.Y;"));
        Assert.Equal(3, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.X x JOIN dbo.Y y ON x.a = y.b;"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.CartesianJoinJoinPredicateEmptyWithWhereClauseRuleId)]
    public async Task JoinWhoseWhereClauseContradictsItsOn_ReturnsNothing_CompatibleWhereControlReturnsRows()
    {
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.X x JOIN dbo.Y y ON x.a = y.b WHERE x.a = 1 AND y.b = 2;"));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.X x JOIN dbo.Y y ON x.a = y.b WHERE x.a = 1 AND y.b = 1;"));
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.QueryAntiPatternDistinctMaskingJoinFanoutRuleId)]
    public async Task JoinOnNonUniqueColumnFansOutAndDistinctHidesIt_UniqueControlDoesNotFanOut()
    {
        var fanned = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Pa a JOIN dbo.Pb b ON b.PaId = a.Id;");
        var distinct = await ScalarAsync<int>("SELECT COUNT(*) FROM (SELECT DISTINCT a.Id FROM dbo.Pa a JOIN dbo.Pb b ON b.PaId = a.Id) q;");
        var uniqueJoin = await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Pa a JOIN dbo.Pu u ON u.PaId = a.Id;");

        Assert.Equal(3, fanned);
        Assert.Equal(2, distinct);
        Assert.Equal(2, uniqueJoin);
    }

    [Fact]
    [Trait("Rule", FindingRuleIds.ControlFlowRiskCaseExpressionMissingElseRuleId)]
    public async Task SimpleCaseWithoutElse_NeverYieldsNullOverTheWhereRestrictedOrBitDomain_ButDoesOverAnUnrestrictedOne()
    {
        const string rows = "(VALUES (1, CAST(0 AS BIT)), (2, CAST(1 AS BIT)), (3, CAST(1 AS BIT))) AS t(d, f)";

        Assert.Equal(0, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM {rows} WHERE d IN (1, 2) AND CASE d WHEN 1 THEN 'a' WHEN 2 THEN 'b' END IS NULL;"));
        Assert.Equal(1, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM {rows} WHERE CASE d WHEN 1 THEN 'a' WHEN 2 THEN 'b' END IS NULL;"));
        Assert.Equal(0, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM {rows} WHERE CASE f | f WHEN 0 THEN 'a' WHEN 1 THEN 'b' END IS NULL;"));
        Assert.Equal(2, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM {rows} WHERE CASE f | f WHEN 0 THEN 'a' END IS NULL;"));
    }

    [Fact]
    public async Task JoinOnPartOfAUniqueKey_FansOutUnlessTheWhereClausePinsTheRemainingKeyColumn()
    {
        Assert.Equal(2, await ScalarAsync<int>("SELECT COUNT(*) FROM (VALUES (1)) AS a(Id) JOIN dbo.Dk AS d ON a.Id = d.AId;"));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM (VALUES (1)) AS a(Id) JOIN dbo.Dk AS d ON a.Id = d.AId WHERE d.Kind = 1;"));
    }
}
