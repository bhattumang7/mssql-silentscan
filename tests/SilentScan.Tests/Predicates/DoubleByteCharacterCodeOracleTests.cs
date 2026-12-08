using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class DoubleByteCharacterCodeOracleTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    [Theory]
    [InlineData("Chinese_PRC_CI_AS")]
    [InlineData("Chinese_Taiwan_Stroke_CI_AS")]
    [InlineData("Japanese_CI_AS")]
    [InlineData("Korean_Wansung_CI_AS")]
    public async Task EveryCodeTheScannerReportsReturnsNullOnTheEngine(string collation)
    {
        var codes = Enumerable.Range(128, 128).ToList();
        var module = "CREATE PROCEDURE dbo.P AS BEGIN\n"
            + string.Concat(codes.Select(code => $"SELECT CHAR({code});\n"))
            + "END";
        var report = await EngineAuthoritativeScan.ScanAsync(module, collation);
        var reportedLines = report.FindingsByRuleId.Values.SelectMany(f => f).OfType<WriteLossFinding>()
            .Where(f => f.Kind == WriteLossKind.CharacterCodeNull)
            .Select(f => f.Location.Line)
            .ToHashSet();
        var reported = codes.Where((_, index) => reportedLines.Contains(index + 2)).ToList();
        Assert.Contains(0x81, reported);

        var database = await BlankDatabasePool.Shared.RentAsync(Options, collation, null);
        try
        {
            await using var connection = new SqlConnection(Options.BuildConnectionString(database));
            await connection.OpenAsync();
            var returnsText = new List<int>();
            foreach (var code in reported)
            {
                await using var command = new SqlCommand(string.Create(CultureInfo.InvariantCulture, $"SELECT CHAR({code});"), connection);
                if (await command.ExecuteScalarAsync() is not DBNull)
                {
                    returnsText.Add(code);
                }
            }

            Assert.Empty(returnsText);
        }
        finally
        {
            await BlankDatabasePool.Shared.ReturnAsync(database);
        }
    }
}
