using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class Base64EncodeLengthEngineAgreementTests : OracleTestFixture
{
    private const int VarcharCap = 8000;

    private static readonly int[] Lengths = [3000, 6000, 6001, 7000, 8000];

    private static readonly Lazy<Task<List<WriteLossFinding>>> Findings = new(FindingsAsync);

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => "SELECT 1;\nGO\n";

    public static TheoryData<int> BinaryLengths() => [.. Lengths];

    private static string ProcedureDdl(int length) =>
        $"CREATE PROCEDURE dbo.P_{length} @B VARBINARY({length}) AS BEGIN DECLARE @V VARCHAR({VarcharCap}) = BASE64_ENCODE(@B); SELECT @V; END\nGO\n";

    private static async Task<List<WriteLossFinding>> FindingsAsync()
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(string.Concat(Lengths.Select(ProcedureDdl)), SqlServerOptions.LocalDockerLatest, 170);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<WriteLossFinding>()];
    }

    [Theory]
    [MemberData(nameof(BinaryLengths))]
    public async Task ScannerReportsTheAssignmentExactlyWhereTheEngineCutsTheEncodedText(int length)
    {
        var assigned = await ScalarAsync<int>(
            $"DECLARE @b VARBINARY({length}) = CAST(REPLICATE(CAST('a' AS VARCHAR(MAX)), {length}) AS VARBINARY({length})); "
            + $"DECLARE @v VARCHAR({VarcharCap}) = BASE64_ENCODE(@b); SELECT LEN(@v);");
        var encoded = await ScalarAsync<int>(
            $"DECLARE @b VARBINARY({length}) = CAST(REPLICATE(CAST('a' AS VARCHAR(MAX)), {length}) AS VARBINARY({length})); "
            + "SELECT LEN(CAST(BASE64_ENCODE(@b) AS VARCHAR(MAX)));");
        var findings = await Findings.Value;
        var flagged = findings.Any(f => f.SourcePath == $"dbo.P_{length}");

        Assert.True(encoded > assigned == flagged, string.Join(";", findings.Select(f => $"{f.SourcePath}/{f.Kind}")));
    }
}
