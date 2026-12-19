using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class WindowFrameScannerTests
{
    private static IReadOnlyList<WindowFrameFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return WindowFrameScanner.Scan(result);
    }

    [Theory]
    [InlineData("SELECT SUM(Amt) OVER w FROM dbo.Sales WINDOW w AS (ORDER BY D ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW);", false)]
    [InlineData("SELECT SUM(Amt) OVER w FROM dbo.Sales WINDOW w AS (ORDER BY D RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW);", true)]
    [InlineData("SELECT SUM(Amt) OVER w FROM dbo.Sales WINDOW w AS (ORDER BY D);", true)]
    [InlineData("SELECT SUM(Amt) OVER (w ROWS UNBOUNDED PRECEDING) FROM dbo.Sales WINDOW w AS (ORDER BY D);", false)]
    [InlineData("SELECT ROW_NUMBER() OVER w FROM dbo.Sales WINDOW w AS (ORDER BY D);", false)]
    public void NamedWindowDefinition_FiresOnlyWhenAFrameCapableFunctionGetsNoFrame(string sql, bool fires)
    {
        Assert.Equal(fires, Scan(sql).Count == 1);
    }

    [Fact]
    public void ExplicitRowsFrame_NeverFires()
    {
        var findings = Scan("SELECT SUM(Amt) OVER (PARTITION BY GroupId ORDER BY D ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.Sales;");

        Assert.Empty(findings);
    }

    [Fact]
    public void ExplicitRangeFrame_FiresAsExplicitRange()
    {
        var findings = Scan("SELECT SUM(Amt) OVER (PARTITION BY GroupId ORDER BY D RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.Sales;");

        var finding = Assert.Single(findings);
        Assert.Equal(WindowFrameFindingKind.ExplicitRangeFrame, finding.Kind);
        Assert.Equal("RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW", finding.RewritableFragmentText);
    }

    [Fact]
    public void OrderByWithNoFrameClause_FiresAsImplicitDefaultRange()
    {
        var findings = Scan("SELECT SUM(Amt) OVER (PARTITION BY GroupId ORDER BY D) FROM dbo.Sales;");

        var finding = Assert.Single(findings);
        Assert.Equal(WindowFrameFindingKind.ImplicitDefaultRangeFrame, finding.Kind);
    }

    [Fact]
    public void NoOrderByAtAll_NeverFires()
    {

        var findings = Scan("SELECT SUM(Amt) OVER (PARTITION BY GroupId) FROM dbo.Sales;");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("ROW_NUMBER()")]
    [InlineData("RANK()")]
    [InlineData("DENSE_RANK()")]
    [InlineData("NTILE(4)")]
    [InlineData("LAG(Amt)")]
    [InlineData("LEAD(Amt)")]
    [InlineData("PERCENT_RANK()")]
    [InlineData("CUME_DIST()")]
    public void FrameIncapableFunctionWithOrderByNoFrame_NeverFires(string call)
    {
        var findings = Scan($"SELECT {call} OVER (PARTITION BY GroupId ORDER BY D) FROM dbo.Sales;");

        Assert.Empty(findings);
    }

    [Fact]
    public void FirstValueWithOrderByNoFrame_FiresAsImplicitDefaultRange()
    {
        var findings = Scan("SELECT FIRST_VALUE(Amt) OVER (PARTITION BY GroupId ORDER BY D) FROM dbo.Sales;");

        var finding = Assert.Single(findings);
        Assert.Equal(WindowFrameFindingKind.ImplicitDefaultRangeFrame, finding.Kind);
    }
}
