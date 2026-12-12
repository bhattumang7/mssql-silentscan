using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class ScannerFalsePositiveRegressionTests
{
    private static (SqlParseResult Result, DatabaseCatalog Catalog) Parse(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return (result, CatalogBuilder.Build([result]));
    }

    [Theory]
    [InlineData(SqlTypeCategory.VarChar, false, true)]
    [InlineData(SqlTypeCategory.VarBinary, false, true)]
    [InlineData(SqlTypeCategory.NVarChar, false, false)]
    [InlineData(SqlTypeCategory.VarChar, true, false)]
    [InlineData(SqlTypeCategory.VarBinary, true, false)]
    public void AnsiPaddingOffColumn_IsReportedOnlyForTypesTheEngineTrims(SqlTypeCategory category, bool isMax, bool fires)
    {
        var catalog = new DatabaseCatalog();
        var type = new SqlType(category, Length: isMax ? null : 20, IsMax: isMax);
        var column = new CatalogColumn("Code", type, IsNullable: true, IsIdentity: false, IsComputed: false, IsPersisted: false, IsAnsiPadded: false);
        catalog.AddOrReplace(new CatalogTable("dbo", "NonPadded", CatalogTableKind.Table, [column], [], SourcePath: "dbo.NonPadded", SourceLine: 1));

        Assert.Equal(fires, AnsiPaddingOffColumnScanner.Scan(catalog).Count > 0);
    }

    [Theory]
    [InlineData("SMALLINT NULL", "SMALLINT NULL", false)]
    [InlineData("TINYINT NULL", "TINYINT NULL", false)]
    [InlineData("INT NOT NULL", "INT NOT NULL", false)]
    [InlineData("INT NULL", "INT NOT NULL", true)]
    [InlineData("INT NOT NULL", "SMALLINT NOT NULL", true)]
    [InlineData("BIGINT NOT NULL", "BIGINT NOT NULL", true)]
    [InlineData("NVARCHAR(20) NOT NULL", "NVARCHAR(20) NOT NULL", true)]
    public void ChecksumComparisonOfColumns_IsReportedOnlyWhereDifferentValuesCanShareAChecksum(string left, string right, bool fires)
    {
        var (result, catalog) = Parse(
            $"CREATE TABLE dbo.T (A {left}, B {right});\nGO\nSELECT 1 FROM dbo.T WHERE CHECKSUM(A) = CHECKSUM(B);");

        Assert.Equal(fires, QueryAntiPatternScanner.Scan(result, catalog)
            .Any(f => f.Kind == QueryAntiPatternFindingKind.ChecksumComparison));
    }

    [Theory]
    [InlineData("SMALLINT", false)]
    [InlineData("INT", true)]
    public void ChecksumComparisonOfVariables_IsReportedOnlyWhereDifferentValuesCanShareAChecksum(string type, bool fires)
    {
        var (result, catalog) = Parse(
            $"CREATE PROCEDURE dbo.P @a {type}, @b {type} AS IF CHECKSUM(@a) = CHECKSUM(@b) SELECT 1;");

        Assert.Equal(fires, QueryAntiPatternScanner.Scan(result, catalog)
            .Any(f => f.Kind == QueryAntiPatternFindingKind.ChecksumComparison));
    }

    [Theory]
    [InlineData("CAST(Flag AS INT) = 1", false)]
    [InlineData("CAST(Qty AS BIT) = 1", true)]
    public void CastOfAColumn_IsReportedOnlyWhereTheEngineLosesTheSeek(string predicate, bool fires)
    {
        var (result, catalog) = Parse(
            $"CREATE TABLE dbo.T (Flag BIT NOT NULL, Qty INT NOT NULL); CREATE INDEX IX_Flag ON dbo.T (Flag); CREATE INDEX IX_Qty ON dbo.T (Qty);\nGO\nSELECT 1 FROM dbo.T WHERE {predicate};");

        var findings = NonSargablePredicateScanner.Scan(result, catalog, LineageResolver.Resolve(catalog, [result]));

        Assert.Equal(fires, findings.Count > 0);
    }

    [Theory]
    [InlineData("0.1", "REAL", "r >= 0.1000000001", false)]
    [InlineData("10.5", "VARCHAR(20)", "r >= 10.51", false)]
    [InlineData("0.1", "DECIMAL(5,2)", "r >= 0.1000000001", true)]
    [InlineData("10", "INT", "r >= 11", true)]
    public void CheckConstraintContradiction_IsReportedOnlyForColumnTypesThatCompareExactly(string bound, string type, string predicate, bool fires)
    {
        var (result, catalog) = Parse(
            $"CREATE TABLE dbo.T (r {type} NOT NULL);\nGO\nCREATE PROCEDURE dbo.P AS SELECT 1 FROM dbo.T WHERE {predicate};");
        catalog.AddCheckConstraint(new CatalogCheckConstraint("CK_T", "dbo.T", IsNotTrusted: false, IsDisabled: false, $"(r <= {bound})"));

        var findings = CheckConstraintPredicateContradictionScanner.Scan(result, catalog);

        Assert.Equal(fires, findings.Any(f => f.Kind == CheckConstraintPredicateContradictionKind.CheckConstraintInterval));
    }

    [Theory]
    [InlineData("'a' = 'A'", false)]
    [InlineData("'a' = 'a '", false)]
    [InlineData("'a' <> 'a'", true)]
    [InlineData("'a' = 'b'", true)]
    public void StringLiteralJoinPredicate_IsReportedOnlyWhereEveryCollationRejectsIt(string literalPredicate, bool fires)
    {
        var (result, _) = Parse(
            $"SELECT 1 FROM dbo.A AS a JOIN dbo.B AS b ON a.Id = b.Id AND {literalPredicate};");

        Assert.Equal(fires, CartesianJoinScanner.Scan(result)
            .Any(f => f.Kind == CartesianJoinKind.AlwaysFalseInnerJoinPredicate));
    }

    [Theory]
    [InlineData("IS NOT DISTINCT FROM", false)]
    [InlineData("IS DISTINCT FROM", true)]
    public void CompositeForeignKeyColumn_CountsAsMatchedWhenEquatedNullSafely(string comparison, bool fires)
    {
        var (result, catalog) = Parse(
            $"""
            CREATE TABLE dbo.Orders (OrderId INT NOT NULL, Revision INT NOT NULL, CONSTRAINT PK_Orders PRIMARY KEY (OrderId, Revision));
            CREATE TABLE dbo.Lines (OrderId INT NOT NULL, Revision INT NOT NULL);
            GO
            SELECT 1 FROM dbo.Lines AS l JOIN dbo.Orders AS o ON l.OrderId = o.OrderId AND l.Revision {comparison} o.Revision;
            """);
        catalog.AddForeignKey(new ForeignKeyRelationship("FK_Lines", "dbo.Lines", "OrderId", "dbo.Orders", "OrderId"));
        catalog.AddForeignKey(new ForeignKeyRelationship("FK_Lines", "dbo.Lines", "Revision", "dbo.Orders", "Revision"));

        var findings = PartialCompositeForeignKeyJoinScanner.Scan(
            result, catalog, PartialCompositeForeignKeyJoinScanner.BuildCompositeForeignKeys(catalog));

        Assert.Equal(fires, findings.Count > 0);
    }

    [Theory]
    [InlineData("UPDATE dbo.Items SET Payload = 1 WHERE Grp = 5;", false)]
    [InlineData("UPDATE i SET i.Payload = 1 FROM dbo.Items AS i WHERE i.Grp = 5;", false)]
    [InlineData("UPDATE dbo.Items SET Payload += 1 WHERE Grp = 5;", true)]
    [InlineData("UPDATE dbo.Items SET Payload = Payload + 1 WHERE Grp = 5;", true)]
    [InlineData("SELECT Payload FROM dbo.Items WHERE Grp = 5;", true)]
    public void KeyLookup_IsReportedOnlyWhereAnUncoveredColumnIsRead(string statement, bool fires)
    {
        var (result, catalog) = Parse(
            $"CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Grp INT NOT NULL, Payload INT NOT NULL); CREATE INDEX IX_Grp ON dbo.Items (Grp);\nGO\n{statement}");

        Assert.Equal(fires, IndexCoverageScanner.Scan(result, catalog).Count > 0);
    }

    [Theory]
    [InlineData("UPDATE c SET Payload = 2 FROM c;", false)]
    [InlineData("DELETE c FROM c;", false)]
    [InlineData("UPDATE c SET Payload = 2 FROM c INNER JOIN c AS d ON c.Id = d.Id;", true)]
    [InlineData("SELECT * FROM c INNER JOIN c AS d ON c.Id = d.Id;", true)]
    public void CteTargetOfAModification_IsNotCountedAsASecondReference(string statement, bool fires)
    {
        var (result, _) = Parse(
            $"WITH c AS (SELECT TOP (10) Id, Payload FROM dbo.Items ORDER BY Id) {statement}");

        Assert.Equal(fires, MultiReferencedCteScanner.Scan(result).Count > 0);
    }

    [Fact]
    public void RegexpReplaceWithAReplacementPastCap_ProducesAMaxResultAndIsNotReported()
    {
        var (result, _) = Parse($"SELECT REGEXP_REPLACE('a', 'a', '{new string('z', 9000)}');");

        Assert.Empty(BoundedStringBuiltinTruncationScanner.Scan(result));
    }

    [Theory]
    [InlineData("SELECT SPACE(99999999999999999999);")]
    [InlineData("SELECT REPLICATE('a', 99999999999999999999);")]
    [InlineData("SELECT STUFF('abc', 99999999999999999999, 1, 'x');")]
    public void BoundedStringBuiltinWithHugeNumericLiteral_DoesNotOverflow(string sql)
    {
        var (result, _) = Parse(sql);

        var findings = BoundedStringBuiltinTruncationScanner.Scan(result);
        Assert.NotNull(findings);
    }

    [Theory]
    [InlineData("SELECT DATEADD(SECOND, -9223372036854775808, CAST('2020-01-01' AS DATETIME2(3)));")]
    [InlineData("SELECT DATEADD(SECOND, 10000000000, CAST('2020-01-01' AS DATETIME2(3)));")]
    public void DateAddWithExtremeAmount_DoesNotOverflow(string sql)
    {
        var (result, catalog) = Parse(sql);
        var lineage = LineageResolver.Resolve(catalog, [result]);

        var findings = TypedPredicateExtractor.Extract(result, catalog, lineage).WriteLossFindings;
        Assert.Empty(findings);
    }

    [Fact]
    public void PowerWithExponentCastToInt_DoesNotReportTruncation()
    {
        var (result, catalog) = Parse(
            "CREATE TABLE dbo.T (X INT NOT NULL);\nGO\nSELECT POWER(X, CAST(1.5 AS INT)) FROM dbo.T;");
        var lineage = LineageResolver.Resolve(catalog, [result]);

        var findings = TypedPredicateExtractor.Extract(result, catalog, lineage).WriteLossFindings;
        Assert.Empty(findings);
    }
}
