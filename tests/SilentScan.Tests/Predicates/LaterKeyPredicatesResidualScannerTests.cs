using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class LaterKeyPredicatesResidualScannerTests
{
    private const string Table =
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, V VARCHAR(20) NOT NULL, N NVARCHAR(20) NOT NULL, M DATE NOT NULL, Pad CHAR(10) NOT NULL);\nGO\nCREATE TABLE dbo.O (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL);";

    private const string MixedIndex = "CREATE INDEX IX ON dbo.T (A ASC, B DESC, C ASC);";

    private const string AscendingIndex = "CREATE INDEX IX ON dbo.T (A, B, C);";

    private const string NullableTable =
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL, C INT NULL, V VARCHAR(20) NULL, Pad CHAR(10) NOT NULL);";

    private static IReadOnlyList<LaterKeyPredicatesResidualFinding> Scan(string indexDdl, string query) => Scan(Table, indexDdl, query);

    private static IReadOnlyList<LaterKeyPredicatesResidualFinding> Scan(string table, string indexDdl, string query)
    {
        var result = SqlScriptParser.ParseText("test.sql", $"{table}\nGO\n{indexDdl}\nGO\n{query}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return LaterKeyPredicatesResidualScanner.Scan(result, catalog);
    }

    [Fact]
    public void ListOfValuesBeforeAnOppositeDirectionColumn_ReportsTheLaterColumnAsResidual()
    {
        var finding = Assert.Single(Scan(MixedIndex, "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"));

        Assert.Equal(LaterKeyPredicatesResidualCause.OppositeDirectionAfterPointList, finding.Cause);
        Assert.Equal("dbo.T", finding.TableQualifiedName);
        Assert.Equal("IX", finding.IndexName);
        Assert.Equal("A", finding.CauseColumnName);
        Assert.Equal(["B"], finding.ResidualColumnNames);
        Assert.Equal([false, true, false], finding.IndexKeyColumnIsDescending);
    }

    [Fact]
    public void OrOfEqualitiesOnOneColumn_IsTreatedAsAListOfValues()
    {
        var finding = Assert.Single(Scan(MixedIndex, "SELECT Id FROM dbo.T WHERE (A = 1 OR A = 2) AND B = 5;"));

        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Fact]
    public void DirectionChangeAfterEqualityAndList_ReportsOnlyTheColumnsTheSeekLosesBecauseOfDirection()
    {
        var finding = Assert.Single(Scan("CREATE INDEX IX ON dbo.T (A ASC, B ASC, C DESC, D ASC);", "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B = 5 AND C = 7 AND D = 3;"));

        Assert.Equal("A", finding.CauseColumnName);
        Assert.Equal(["C", "D"], finding.ResidualColumnNames);
    }

    [Fact]
    public void ListOnTheOppositeDirectionColumn_ReportsTheColumnAfterIt()
    {
        var finding = Assert.Single(Scan(MixedIndex, "SELECT Id FROM dbo.T WHERE A = 1 AND B IN (5, 6) AND C = 7;"));

        Assert.Equal("B", finding.CauseColumnName);
        Assert.Equal(["C"], finding.ResidualColumnNames);
    }

    [Fact]
    public void ListOfVariables_CountsEveryVariableEvenWhenTheValuesMayRepeat()
    {
        var finding = Assert.Single(Scan(MixedIndex, "DECLARE @a INT = 1, @b INT = 1;\nSELECT Id FROM dbo.T WHERE A IN (@a, @b) AND B > 5;"));

        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Fact]
    public void ListOfVariablesUnderRecompile_IsLeftSilentBecauseTheValuesMayCollapse()
    {
        Assert.Empty(Scan(MixedIndex, "DECLARE @a INT = 1, @b INT = 1;\nSELECT Id FROM dbo.T WHERE A IN (@a, @b) AND B > 5 OPTION (RECOMPILE);"));
    }

    [Theory]
    [InlineData("A = 1 AND B > 5")]
    [InlineData("A IN (1) AND B > 5")]
    [InlineData("A IN (1, 1) AND B > 5")]
    [InlineData("A IN (1, 1, 1) AND B > 5")]
    [InlineData("A IN (1, 2)")]
    [InlineData("A IN (1, 2) AND C = 7")]
    [InlineData("A IN (1, 2) AND B IS NULL")]
    [InlineData("A IN (1, 2) AND B <> 5")]
    [InlineData("A NOT IN (1, 2) AND B > 5")]
    [InlineData("A IN (1, 2, NULL) AND B > 5")]
    [InlineData("A IN (SELECT 1) AND B > 5")]
    [InlineData("A IN (1, 2) AND ABS(B) > 5")]
    [InlineData("A IN (1, 2) AND B > 5 AND B < 9 AND B <> 7")]
    public void ShapesThatKeepTheSeekOrLeaveNothingToLose_AreSilentOnTheMixedIndex(string where)
    {
        Assert.Empty(Scan(MixedIndex, $"SELECT Id FROM dbo.T WHERE {where};"));
    }

    [Fact]
    public void AllAscendingIndex_KeepsTheSeekThroughTheList()
    {
        Assert.Empty(Scan(AscendingIndex, "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public void AllDescendingIndex_KeepsTheSeekThroughTheList()
    {
        Assert.Empty(Scan("CREATE INDEX IX ON dbo.T (A DESC, B DESC, C DESC);", "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public void EqualityAfterRangeColumn_ReportsTheEquality()
    {
        var finding = Assert.Single(Scan(AscendingIndex, "SELECT Id FROM dbo.T WHERE A > 90 AND B = 5;"));

        Assert.Equal(LaterKeyPredicatesResidualCause.PredicateAfterRangeColumn, finding.Cause);
        Assert.Equal("A", finding.CauseColumnName);
        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Fact]
    public void BetweenAndListAfterRange_AreReported()
    {
        var finding = Assert.Single(Scan("CREATE INDEX IX ON dbo.T (A, B, C, D);", "SELECT Id FROM dbo.T WHERE A = 1 AND B BETWEEN 3 AND 9 AND C IN (4, 5) AND D = 6;"));

        Assert.Equal("B", finding.CauseColumnName);
        Assert.Equal(["C", "D"], finding.ResidualColumnNames);
    }

    [Fact]
    public void EqualityAfterRangeSeparatedByAColumnWithoutAPredicate_IsReportedToo()
    {
        var finding = Assert.Single(Scan(AscendingIndex, "SELECT Id FROM dbo.T WHERE A > 90 AND C = 5;"));

        Assert.Equal("A", finding.CauseColumnName);
        Assert.Equal(["C"], finding.ResidualColumnNames);
    }

    [Fact]
    public void RangeWrittenWithTheColumnOnTheRight_IsStillARange()
    {
        var finding = Assert.Single(Scan(AscendingIndex, "SELECT Id FROM dbo.T WHERE 90 < A AND 5 = B;"));

        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Theory]
    [InlineData("A = 1 AND B > 5")]
    [InlineData("A > 90")]
    [InlineData("A = 1 AND C = 5")]
    [InlineData("A > 90 AND B > 5")]
    [InlineData("A > 90 AND B <> 5")]
    [InlineData("A > 90 AND ABS(B) = 5")]
    [InlineData("A > 90 AND B = C")]
    [InlineData("A > 90 AND (B = 5 OR C = 6)")]
    public void ShapesWithoutAnEqualityAfterTheRange_AreSilentOnTheAscendingIndex(string where)
    {
        Assert.Empty(Scan(AscendingIndex, $"SELECT Id FROM dbo.T WHERE {where};"));
    }

    [Fact]
    public void IndexThatDoesNotHoldEveryColumnTheStatementReads_IsSilent()
    {
        Assert.Empty(Scan(AscendingIndex, "SELECT Id, Pad FROM dbo.T WHERE A > 90 AND B = 5;"));
        Assert.Empty(Scan(AscendingIndex, "SELECT * FROM dbo.T WHERE A > 90 AND B = 5;"));
    }

    [Fact]
    public void IncludedColumn_KeepsTheIndexCoveringTheStatement()
    {
        var finding = Assert.Single(Scan("CREATE INDEX IX ON dbo.T (A, B, C) INCLUDE (Pad);", "SELECT Id, Pad FROM dbo.T WHERE A > 90 AND B = 5;"));

        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Fact]
    public void AnotherIndexThatSeeksAsManyColumns_SilencesTheFinding()
    {
        Assert.Empty(Scan(MixedIndex + "\nGO\nCREATE INDEX IX_Ascending ON dbo.T (A, B, C);", "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"));
        Assert.Empty(Scan(AscendingIndex + "\nGO\nCREATE INDEX IX_Reordered ON dbo.T (B, A);", "SELECT Id FROM dbo.T WHERE A > 90 AND B = 5;"));
    }

    [Fact]
    public void AnotherIndexThatSeeksFewerColumns_DoesNotSilenceTheFinding()
    {
        var finding = Assert.Single(Scan(MixedIndex + "\nGO\nCREATE INDEX IX_Single ON dbo.T (A);", "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5;"), f => f.IndexName == "IX");

        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Fact]
    public void UniqueIndexMatchedOnEveryKeyColumnByEquality_SilencesTheFinding()
    {
        Assert.Empty(Scan(MixedIndex + "\nGO\nCREATE UNIQUE INDEX IX_Unique ON dbo.T (C, D);", "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5 AND C = 1 AND D = 2;"));
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.T WITH (INDEX (IX)) WHERE A IN (1, 2) AND B > 5;")]
    [InlineData("SELECT Id FROM dbo.T WITH (FORCESEEK) WHERE A IN (1, 2) AND B > 5;")]
    [InlineData("SELECT Id FROM dbo.T WITH (FORCESCAN) WHERE A IN (1, 2) AND B > 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5 OPTION (TABLE HINT (T, INDEX (IX)));")]
    public void HintsThatChooseTheAccessPath_LeaveTheStatementSilent(string statement)
    {
        Assert.Empty(Scan(MixedIndex, statement));
    }

    [Fact]
    public void IsNullOnANullableColumn_IsAnEqualityThatExtendsThePrefixToTheRange()
    {
        var finding = Assert.Single(Scan(NullableTable, AscendingIndex, "SELECT Id FROM dbo.T WHERE A IS NULL AND B > 5 AND C = 1;"));

        Assert.Equal(LaterKeyPredicatesResidualCause.PredicateAfterRangeColumn, finding.Cause);
        Assert.Equal("B", finding.CauseColumnName);
        Assert.Equal(["C"], finding.ResidualColumnNames);
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.T WHERE A IS NULL AND B = 5 AND C = 1;")]
    [InlineData("SELECT Id FROM dbo.T WHERE A IS NULL AND B IS NULL;")]
    public void IsNullEqualityOnEveryLeadingKeyColumn_LeavesNothingResidual(string query)
    {
        Assert.Empty(Scan(NullableTable, AscendingIndex, query));
    }

    [Fact]
    public void IsNullOnAColumnThatCannotBeNull_IsNotClassified()
    {
        Assert.Empty(Scan(AscendingIndex, "SELECT Id FROM dbo.T WHERE A IS NULL AND B > 5 AND C = 1;"));
    }

    [Fact]
    public void IsNotNullOnANullableColumn_IsARangeThatLeavesTheNextColumnResidual()
    {
        var finding = Assert.Single(Scan(NullableTable, AscendingIndex, "SELECT Id FROM dbo.T WHERE A IS NOT NULL AND B = 5;"));

        Assert.Equal(LaterKeyPredicatesResidualCause.PredicateAfterRangeColumn, finding.Cause);
        Assert.Equal("A", finding.CauseColumnName);
        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE 'abc' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE 'abc%' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE 'abc[x-z]%' AND A = 5;")]
    public void LikeWithALiteralPrefix_IsARangeThatLeavesTheNextColumnResidual(string query)
    {
        var finding = Assert.Single(Scan("CREATE INDEX IX ON dbo.T (V, A);", query));

        Assert.Equal(LaterKeyPredicatesResidualCause.PredicateAfterRangeColumn, finding.Cause);
        Assert.Equal("V", finding.CauseColumnName);
        Assert.Equal(["A"], finding.ResidualColumnNames);
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE '%abc' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE '_bc' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE '[ab]c' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V NOT LIKE 'abc' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE 'abc' ESCAPE '\\' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE V LIKE N'abc' AND A = 5;")]
    [InlineData("SELECT Id FROM dbo.T WHERE A LIKE 'abc' AND V = 'x';")]
    public void LikeWithoutARangeOrOutsideTheModel_IsNotClassified(string query)
    {
        Assert.Empty(Scan("CREATE INDEX IX ON dbo.T (V, A);", query));
    }

    [Fact]
    public void InlineHintOnAnotherTable_DoesNotSilenceTheTable()
    {
        Assert.Single(Scan(AscendingIndex, "SELECT T.Id FROM dbo.T JOIN dbo.O WITH (FORCESCAN) ON O.K = T.Id WHERE T.A > 90 AND T.B = 5;"));
    }

    [Fact]
    public void NoLockHint_DoesNotChangeTheAccessPath()
    {
        Assert.Single(Scan(MixedIndex, "SELECT Id FROM dbo.T WITH (NOLOCK) WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public void TableJoinedToItself_IsLeftSilentBecauseThePredicatesCannotBeAttributedToOneReference()
    {
        Assert.Empty(Scan(MixedIndex, "SELECT x.Id FROM dbo.T x JOIN dbo.T y ON y.Id = x.Id WHERE x.A IN (1, 2) AND x.B > 5;"));
    }

    [Fact]
    public void ColumnComparedWithAnotherColumn_EndsTheAnalysisForThatColumn()
    {
        Assert.Empty(Scan(MixedIndex, "SELECT x.Id FROM dbo.T x JOIN dbo.O o ON o.K = x.B WHERE x.A IN (1, 2);"));
        Assert.Empty(Scan(AscendingIndex, "SELECT Id FROM dbo.T WHERE A > 90 AND B = C;"));
    }

    [Fact]
    public void PredicateOnTheNullSuppliedSideOfAnOuterJoin_IsNotReadAsASeekPredicate()
    {
        Assert.Empty(Scan(MixedIndex, "SELECT o.Id FROM dbo.O o LEFT JOIN dbo.T t ON t.Id = o.K AND t.A IN (1, 2) AND t.B > 5;"));
    }

    [Fact]
    public void PredicateInAnInnerJoinCondition_IsReadLikeAWherePredicate()
    {
        var finding = Assert.Single(Scan(MixedIndex, "SELECT t.Id FROM dbo.O o JOIN dbo.T t ON t.Id = o.K AND t.A IN (1, 2) AND t.B > 5;"));

        Assert.Equal(["B"], finding.ResidualColumnNames);
    }

    [Fact]
    public void PrimaryKeyMatchedByEquality_SilencesTheFinding()
    {
        Assert.Empty(Scan(MixedIndex, "SELECT Id FROM dbo.T WHERE Id = 5 AND A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public void DeleteAndUpdate_AreAnalysedLikeASelect()
    {
        Assert.Single(Scan(MixedIndex, "DELETE FROM dbo.T WHERE A IN (1, 2) AND B > 5;"));
        Assert.Single(Scan(MixedIndex, "UPDATE dbo.T SET B = 1 WHERE A IN (1, 2) AND B > 5;"));
    }

    [Fact]
    public void ListsThatMultiplyBeyondTheCap_AreLeftSilent()
    {
        var nine = string.Join(", ", Enumerable.Range(1, 9));
        var eight = string.Join(", ", Enumerable.Range(1, 8));

        Assert.Empty(Scan("CREATE INDEX IX ON dbo.T (A, B, C);", $"SELECT Id FROM dbo.T WHERE A IN ({nine}) AND B IN ({eight}) AND C = 1;"));
    }

    [Fact]
    public void ListsThatMultiplyToTheCap_AreAcceptedSoADirectionChangeAfterThemStillReports()
    {
        var eight = string.Join(", ", Enumerable.Range(1, 8));

        var finding = Assert.Single(Scan("CREATE INDEX IX ON dbo.T (A, B, C DESC);", $"SELECT Id FROM dbo.T WHERE A IN ({eight}) AND B IN ({eight}) AND C = 1;"));
        Assert.Equal(["C"], finding.ResidualColumnNames);
    }

    [Theory]
    [InlineData("CREATE INDEX IX ON dbo.T (V ASC, B DESC, A ASC);", "V IN (N'a', N'b') AND B > 5")]
    [InlineData("CREATE INDEX IX ON dbo.T (A ASC, B DESC, C ASC);", "A IN (1.5, 2.5) AND B > 5")]
    [InlineData("CREATE INDEX IX ON dbo.T (A ASC, B DESC, C ASC);", "A IN (1, 2) AND B > 5.5")]
    [InlineData("CREATE INDEX IX ON dbo.T (A ASC, B DESC, C ASC);", "A IN (1, 2) AND B > @wide")]
    [InlineData("CREATE INDEX IX ON dbo.T (A ASC, B DESC, C ASC);", "A IN (1, @unknown) AND B > 5")]
    [InlineData("CREATE INDEX IX ON dbo.T (V ASC, B DESC, A ASC);", "V IN (1, 2) AND B > 5")]
    public void OperandsThatConvertTheColumn_AreNotReadAsSeekPredicates(string indexDdl, string where)
    {
        Assert.Empty(Scan(indexDdl, $"DECLARE @wide DECIMAL(10, 2) = 1;\nSELECT Id FROM dbo.T WHERE {where};"));
    }

    [Fact]
    public void StringLiteralsAgainstStringAndDateColumns_KeepTheColumnUnconverted()
    {
        var finding = Assert.Single(Scan("CREATE INDEX IX ON dbo.T (V ASC, M DESC, A ASC);", "SELECT Id FROM dbo.T WHERE V IN ('a', 'b') AND M >= '2024-01-01';"));

        Assert.Equal(["M"], finding.ResidualColumnNames);
    }

    [Fact]
    public void ListOfLiteralsThatDifferOnlyByCase_IsLeftSilentBecauseTheCollationMayMergeThem()
    {
        Assert.Empty(Scan("CREATE INDEX IX ON dbo.T (V ASC, M DESC, A ASC);", "SELECT Id FROM dbo.T WHERE V IN ('a', 'A') AND M >= '2024-01-01';"));
    }

    [Fact]
    public void UnsatisfiableWhere_IsLeftSilent()
    {
        Assert.Empty(Scan(MixedIndex, "SELECT Id FROM dbo.T WHERE A IN (1, 2) AND B > 5 AND 1 = 0;"));
    }

    [Fact]
    public void InsideAProcedure_ParametersTypedLikeTheColumnAreSeekPredicates()
    {
        var findings = Scan(MixedIndex, "CREATE PROCEDURE dbo.P @a1 INT, @a2 INT, @b INT AS SELECT Id FROM dbo.T WHERE A IN (@a1, @a2) AND B > @b;");

        Assert.Equal(["B"], Assert.Single(findings).ResidualColumnNames);
    }

    [Fact]
    public void DeclaredDirections_ComeFromTheDdl_ForEveryIndexForm()
    {
        const string Ddl = """
            CREATE TABLE dbo.D (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, CONSTRAINT PK_D PRIMARY KEY (A DESC, B), CONSTRAINT UQ_D UNIQUE (C DESC), INDEX IX_Inline (B DESC, A));
            CREATE INDEX IX_Created ON dbo.D (C, B DESC, A ASC);
            """;
        var parsed = SqlScriptParser.ParseText("test.sql", Ddl);
        var table = CatalogBuilder.Build([parsed]).Find("dbo.D")!;

        Assert.Equal([true, false], table.Indexes.Single(i => i.Name == "PK_D").KeyColumnIsDescending);
        Assert.Equal([true], table.Indexes.Single(i => i.Name == "UQ_D").KeyColumnIsDescending);
        Assert.Equal([true, false], table.Indexes.Single(i => i.Name == "IX_Inline").KeyColumnIsDescending);
        Assert.Equal([false, true, false], table.Indexes.Single(i => i.Name == "IX_Created").KeyColumnIsDescending);
    }

    [Fact]
    public void CollationMismatchedInList_IsLeftSilentBecauseColumnMustRecollate()
    {
        const string TableDdl = "CREATE TABLE dbo.TC (Id INT NOT NULL PRIMARY KEY, V VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, B INT NOT NULL);";
        const string IndexDdl = "CREATE INDEX IX ON dbo.TC (V ASC, B DESC);";
        const string Query = "SELECT Id FROM dbo.TC WHERE V IN ('a' COLLATE Latin1_General_100_CI_AS, 'b' COLLATE Latin1_General_100_CI_AS) AND B > 5;";

        Assert.Empty(Scan(TableDdl, IndexDdl, Query));
    }
}
