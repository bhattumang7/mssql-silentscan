using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class EditDistanceCappedComparisonScannerTests
{
    private static IReadOnlyList<EditDistanceCappedComparisonFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return EditDistanceCappedComparisonScanner.Scan(result);
    }

    [Theory]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('abcdef', 'uvwxyz', 2) > 2;", 2, ">", 2)]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('abcdef', 'uvwxyz', 2) >= 3;", 2, ">=", 3)]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('abcdef', 'uvwxyz', 2) = 5;", 2, "=", 5)]
    [InlineData("SELECT 1 WHERE 3 <= EDIT_DISTANCE('abcdef', 'uvwxyz', 2);", 2, ">=", 3)]
    [InlineData("SELECT 1 WHERE 2 < (EDIT_DISTANCE('abcdef', 'uvwxyz', 2));", 2, ">", 2)]
    [InlineData("SELECT 1 WHERE 9 = EDIT_DISTANCE('abcdef', 'uvwxyz', 4);", 4, "=", 9)]
    public void ComparisonAboveTheCap_Fires(string sql, long cap, string comparison, long comparand)
    {
        var finding = Assert.Single(Scan(sql));
        Assert.Equal(cap, finding.MaxDistance);
        Assert.Equal(comparison, finding.Operator);
        Assert.Equal(comparand, finding.Comparand);
    }

    [Theory]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 2) >= 2;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 2) = 2;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 2) > 1;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 2) < 5;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 2) <> 5;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b') > 2;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 0) > 2;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE('a', 'b', -1) > 2;")]
    [InlineData("DECLARE @k int = 2; SELECT 1 WHERE EDIT_DISTANCE('a', 'b', @k) > 2;")]
    [InlineData("DECLARE @j int = 5; SELECT 1 WHERE EDIT_DISTANCE('a', 'b', 2) > @j;")]
    [InlineData("SELECT 1 WHERE EDIT_DISTANCE_SIMILARITY('a', 'b', 2) > 2;")]
    [InlineData("SELECT 1 WHERE LEN('a') > 2;")]
    public void ComparisonThatCanBeTrue_NeverFires(string sql)
    {
        Assert.Empty(Scan(sql));
    }
}
