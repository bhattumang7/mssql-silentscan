using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictRangeSeekRuleId)]
public sealed class MaxOperandConversionOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private static readonly Collation WindowsCollation = new("Latin1_General_CI_AS");

    private readonly string _databaseName = $"{nameof(MaxOperandConversionOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    public static TheoryData<string, SqlTypeCategory, string> Pairs()
    {
        var columns = new (string Declaration, SqlTypeCategory Category)[]
        {
            ("tinyint", SqlTypeCategory.TinyInt),
            ("smallint", SqlTypeCategory.SmallInt),
            ("int", SqlTypeCategory.Int),
            ("bigint", SqlTypeCategory.BigInt),
            ("bit", SqlTypeCategory.Bit),
            ("decimal(10,2)", SqlTypeCategory.Decimal),
            ("money", SqlTypeCategory.Money),
            ("smallmoney", SqlTypeCategory.SmallMoney),
            ("float", SqlTypeCategory.Float),
            ("real", SqlTypeCategory.Real),
            ("date", SqlTypeCategory.Date),
            ("time", SqlTypeCategory.Time),
            ("datetime", SqlTypeCategory.DateTime),
            ("smalldatetime", SqlTypeCategory.SmallDateTime),
            ("datetime2", SqlTypeCategory.DateTime2),
            ("datetimeoffset", SqlTypeCategory.DateTimeOffset),
            ("uniqueidentifier", SqlTypeCategory.UniqueIdentifier),
            ("varchar(20) COLLATE Latin1_General_CI_AS", SqlTypeCategory.VarChar),
            ("char(20) COLLATE Latin1_General_CI_AS", SqlTypeCategory.Char),
            ("nvarchar(20) COLLATE Latin1_General_CI_AS", SqlTypeCategory.NVarChar),
        };

        var data = new TheoryData<string, SqlTypeCategory, string>();
        foreach (var (declaration, category) in columns)
        {
            data.Add(declaration, category, "varchar(max)");
            data.Add(declaration, category, "nvarchar(max)");
        }

        data.Add("varbinary(20)", SqlTypeCategory.VarBinary, "varbinary(max)");
        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task Classify_MaxOperand_ReportsRangeSeekExactlyWhenTheEngineBuildsARuntimeRange(string declaration, SqlTypeCategory category, string operandType)
    {
        await new ScriptDeployer(Options).DeployAsync(
            $"CREATE TABLE dbo.Probe (Id int NOT NULL PRIMARY KEY, C {declaration} NULL); CREATE INDEX IX_Probe_C ON dbo.Probe(C);",
            _databaseName);

        var plan = await new PlanXmlCapture(Options).CaptureAsync(
            _databaseName, $"DECLARE @v {operandType}; SELECT Id FROM dbo.Probe WITH (FORCESEEK) WHERE C = @v;");
        var engineBuildsRange = plan.Contains("GetRange", StringComparison.Ordinal);

        var column = category switch
        {
            SqlTypeCategory.VarChar or SqlTypeCategory.Char or SqlTypeCategory.NVarChar => new SqlType(category, Length: 20, Collation: WindowsCollation),
            SqlTypeCategory.VarBinary => new SqlType(category, Length: 20),
            SqlTypeCategory.Decimal => new SqlType(category, Precision: 10, Scale: 2),
            _ => new SqlType(category),
        };
        var operandCategory = operandType switch
        {
            "varchar(max)" => SqlTypeCategory.VarChar,
            "nvarchar(max)" => SqlTypeCategory.NVarChar,
            _ => SqlTypeCategory.VarBinary,
        };
        var operand = new SqlType(operandCategory, IsMax: true, Collation: operandCategory == SqlTypeCategory.VarBinary ? null : WindowsCollation);

        var verdict = VerdictClassifier.Classify(column, operand, operatorText: "=");

        Assert.Equal(engineBuildsRange ? Verdict.RangeSeek : Verdict.SeekPreserved, verdict);
    }
}
