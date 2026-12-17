using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class DateFirstDependentWeekFunctionScannerTests
{
    private static IReadOnlyList<DateFirstDependentWeekFunctionFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return DateFirstDependentWeekFunctionScanner.Scan(result);
    }

    [Theory]
    [InlineData("SELECT DATEPART(weekday, GETDATE());", "DATEPART", "weekday")]
    [InlineData("SELECT DATEPART(dw, GETDATE());", "DATEPART", "dw")]
    [InlineData("SELECT DATEPART(w, GETDATE());", "DATEPART", "w")]
    [InlineData("SELECT DATETRUNC(week, GETDATE());", "DATETRUNC", "week")]
    [InlineData("SELECT DATETRUNC(wk, GETDATE());", "DATETRUNC", "wk")]
    [InlineData("SELECT DATETRUNC(ww, GETDATE());", "DATETRUNC", "ww")]
    public void FiresOnAWeekFunctionThatReadsDatefirst(string sql, string function, string datePart)
    {
        var finding = Assert.Single(Scan(sql));
        Assert.Equal(function, finding.FunctionName);
        Assert.Equal(datePart, finding.DatePart);
    }

    [Theory]
    [InlineData("SELECT DATEPART(week, GETDATE());")]
    [InlineData("SELECT DATEPART(iso_week, GETDATE());")]
    [InlineData("SELECT DATEPART(month, GETDATE());")]
    [InlineData("SELECT DATENAME(weekday, GETDATE());")]
    [InlineData("SELECT DATEDIFF(week, GETDATE(), GETDATE());")]
    [InlineData("SELECT DATE_BUCKET(week, 1, GETDATE());")]
    [InlineData("SELECT DATETRUNC(month, GETDATE());")]
    [InlineData("SET DATEFIRST 1; SELECT DATEPART(weekday, GETDATE());")]
    [InlineData("SET LANGUAGE British; SELECT DATETRUNC(week, GETDATE());")]
    public void StaysSilentWhereTheValueDoesNotDependOnDatefirstOrTheModulePinsIt(string sql) =>
        Assert.Empty(Scan(sql));

    [Fact]
    public void ReportsACallBeforeTheModulePinsDatefirstAndNotOneAfter()
    {
        var findings = Scan("SELECT DATEPART(weekday, GETDATE()); SET DATEFIRST 1; SELECT DATEPART(weekday, GETDATE());");
        Assert.Single(findings);
    }
}
