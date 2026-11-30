using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class FloatOrderDependentAggregateScannerTests
{
    private static IReadOnlyList<FloatOrderDependentAggregateFinding> Scan(string sql, string extraDdl = "")
    {
        var ddl =
            "CREATE TABLE dbo.Measurements (Id INT NOT NULL PRIMARY KEY, Amount FLOAT NOT NULL, Rate REAL NOT NULL, Quantity INT NOT NULL);" +
            (extraDdl.Length > 0 ? $"\nGO\n{extraDdl}" : string.Empty);
        var result = SqlScriptParser.ParseText("test.sql", $"{ddl}\nGO\n{sql}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([result]);
        return FloatOrderDependentAggregateScanner.Scan(result, catalog);
    }

    [Fact]
    public void SumOfFloatColumn_Fires()
    {
        var findings = Scan("SELECT SUM(Amount) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Measurements", finding.TableQualifiedName);
        Assert.Equal("Amount", finding.ColumnName);
        Assert.Equal("SUM", finding.AggregateFunctionName);
    }

    [Theory]
    [InlineData("SUM")]
    [InlineData("AVG")]
    [InlineData("STDEV")]
    public void AggregateOverAQueryPinnedToOneRowByPrimaryKey_NeverFires(string aggregateFunction)
    {
        Assert.Empty(Scan($"SELECT {aggregateFunction}(Amount) FROM dbo.Measurements WHERE Id = 1;"));
    }

    [Fact]
    public void ProductOfFloatColumn_Fires()
    {
        var finding = Assert.Single(Scan("SELECT PRODUCT(Amount) FROM dbo.Measurements;"));

        Assert.Equal("Amount", finding.ColumnName);
        Assert.Equal("PRODUCT", finding.AggregateFunctionName);
    }

    [Fact]
    public void ProductOfIntegerColumn_NeverFires()
    {
        Assert.Empty(Scan("SELECT PRODUCT(Quantity) FROM dbo.Measurements;"));
    }

    [Fact]
    public void AvgOfRealColumn_Fires()
    {
        var findings = Scan("SELECT AVG(Rate) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("Rate", finding.ColumnName);
        Assert.Equal("AVG", finding.AggregateFunctionName);
    }

    [Theory]
    [InlineData("VAR")]
    [InlineData("VARP")]
    [InlineData("STDEV")]
    [InlineData("STDEVP")]
    public void OtherOrderDependentAggregatesOfFloatColumn_Fire(string aggregateFunction)
    {
        var findings = Scan($"SELECT {aggregateFunction}(Amount) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal(aggregateFunction, finding.AggregateFunctionName);
    }

    [Theory]
    [InlineData("VAR")]
    [InlineData("VARP")]
    [InlineData("STDEV")]
    [InlineData("STDEVP")]
    public void OtherOrderDependentAggregatesOfIntegerColumn_StillFire(string aggregateFunction)
    {
        var findings = Scan($"SELECT {aggregateFunction}(Quantity) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal(aggregateFunction, finding.AggregateFunctionName);
        Assert.Equal("Quantity", finding.ColumnName);
    }

    [Theory]
    [InlineData("SUM")]
    [InlineData("AVG")]
    public void SumAndAvgOfIntegerColumn_StillGatedToFloatOrReal(string aggregateFunction)
    {
        var findings = Scan($"SELECT {aggregateFunction}(Quantity) FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("MIN")]
    [InlineData("MAX")]
    [InlineData("COUNT")]
    public void OrderIndependentAggregatesOfFloatColumn_NeverFire(string aggregateFunction)
    {
        var findings = Scan($"SELECT {aggregateFunction}(Amount) FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfIntegerColumn_NeverFires()
    {
        var findings = Scan("SELECT SUM(Quantity) FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfFloatColumn_InHavingClause_Fires()
    {
        var findings = Scan(
            "SELECT Id FROM dbo.Measurements GROUP BY Id HAVING SUM(Amount) > 1.0;");

        var finding = Assert.Single(findings);
        Assert.Equal("SUM", finding.AggregateFunctionName);
    }

    [Fact]
    public void SumOfFloatColumn_QualifiedByAlias_Fires()
    {
        var findings = Scan("SELECT SUM(m.Amount) FROM dbo.Measurements m;");

        Assert.Single(findings);
    }

    [Fact]
    public void SumOfFloatColumn_WindowedOverClause_NotAnalyzed()
    {
        var findings = Scan("SELECT SUM(Amount) OVER (PARTITION BY Id) FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfFloatColumn_ThroughView_NotAnalyzed()
    {
        var findings = Scan(
            "SELECT SUM(Amount) FROM dbo.MeasurementsView;",
            extraDdl: "CREATE VIEW dbo.MeasurementsView AS SELECT Amount FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfArithmeticExpressionOverFloatColumn_Fires()
    {
        var findings = Scan("SELECT SUM(Amount * 2) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Measurements", finding.TableQualifiedName);
        Assert.Equal("Amount", finding.ColumnName);
        Assert.Equal("SUM", finding.AggregateFunctionName);
    }

    [Fact]
    public void SumOfArithmeticExpressionCombiningTwoFloatColumns_ReportsExpressionText()
    {
        var findings = Scan("SELECT SUM(Amount + Rate) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("?", finding.TableQualifiedName);
        Assert.Contains("Amount", finding.ColumnName, StringComparison.Ordinal);
        Assert.Contains("Rate", finding.ColumnName, StringComparison.Ordinal);
    }

    [Fact]
    public void SumOfIntegerColumnCastToFloat_Fires()
    {
        var findings = Scan("SELECT SUM(CAST(Quantity AS FLOAT)) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Measurements", finding.TableQualifiedName);
        Assert.Equal("Quantity", finding.ColumnName);
    }

    [Fact]
    public void SumOfIntegerColumnPlusFloatLiteralConstant_Fires()
    {
        var findings = Scan("SELECT SUM(Quantity + 1.5e0) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Measurements", finding.TableQualifiedName);
        Assert.Equal("Quantity", finding.ColumnName);
    }

    [Fact]
    public void SumOfIntegerColumnPlusIntegerLiteral_NeverFires()
    {
        var findings = Scan("SELECT SUM(Quantity + 1) FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfIntegerColumnCastToDecimal_NeverFires()
    {
        var findings = Scan("SELECT SUM(CAST(Amount AS DECIMAL(18, 4))) FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfFloatLiteralConstantsWithNoColumnOperand_Fires()
    {
        var findings = Scan("SELECT SUM(1.5e0 + 2.5e0) FROM dbo.Measurements;");

        var finding = Assert.Single(findings);
        Assert.Equal("?", finding.TableQualifiedName);
    }

    [Fact]
    public void SumOfArithmeticExpressionOverFloatColumn_ThroughView_NotAnalyzed()
    {
        var findings = Scan(
            "SELECT SUM(Amount * 2) FROM dbo.MeasurementsView;",
            extraDdl: "CREATE VIEW dbo.MeasurementsView AS SELECT Amount FROM dbo.Measurements;");

        Assert.Empty(findings);
    }

    [Fact]
    public void SumOfFloatColumn_InsideSubquery_ResolvesWithSubqueryOwnScope()
    {
        var findings = Scan(
            "SELECT * FROM dbo.Measurements WHERE Id IN (SELECT TOP 1 Id FROM dbo.Measurements HAVING SUM(Amount) > 0);");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Measurements", finding.TableQualifiedName);
    }

    [Fact]
    public void SumOfOuterAliasFloatColumn_ReferencedInsideCorrelatedScalarSubquery_Fires()
    {
        var findings = Scan(
            "SELECT m.Id, (SELECT SUM(m.Amount) FROM dbo.Measurements x WHERE x.Id = m.Id) FROM dbo.Measurements m;");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Measurements", finding.TableQualifiedName);
        Assert.Equal("Amount", finding.ColumnName);
    }
}
