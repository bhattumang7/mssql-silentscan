using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictRangeSeekRuleId)]
public sealed class SafeConvertSeekOracleTests : IAsyncLifetime
{
    private const int CompatibilityLevel = 170;

    private const int NoPlanBecauseOfHints = 8622;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private static readonly Collation WindowsCollation = new("Latin1_General_CI_AS");

    private readonly string _databaseName = $"{nameof(SafeConvertSeekOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static IReadOnlyList<(string Declaration, SqlType Type)> Types() =>
    [
        ("tinyint", new SqlType(SqlTypeCategory.TinyInt)),
        ("smallint", new SqlType(SqlTypeCategory.SmallInt)),
        ("int", new SqlType(SqlTypeCategory.Int)),
        ("bigint", new SqlType(SqlTypeCategory.BigInt)),
        ("bit", new SqlType(SqlTypeCategory.Bit)),
        ("decimal(10,2)", new SqlType(SqlTypeCategory.Decimal, Precision: 10, Scale: 2)),
        ("decimal(5,0)", new SqlType(SqlTypeCategory.Decimal, Precision: 5, Scale: 0)),
        ("numeric(18,6)", new SqlType(SqlTypeCategory.Decimal, Precision: 18, Scale: 6)),
        ("money", new SqlType(SqlTypeCategory.Money)),
        ("smallmoney", new SqlType(SqlTypeCategory.SmallMoney)),
        ("real", new SqlType(SqlTypeCategory.Real)),
        ("float", new SqlType(SqlTypeCategory.Float)),
        ("date", new SqlType(SqlTypeCategory.Date)),
        ("time(3)", new SqlType(SqlTypeCategory.Time, Scale: 3)),
        ("time(7)", new SqlType(SqlTypeCategory.Time, Scale: 7)),
        ("datetime", new SqlType(SqlTypeCategory.DateTime)),
        ("smalldatetime", new SqlType(SqlTypeCategory.SmallDateTime)),
        ("datetime2(3)", new SqlType(SqlTypeCategory.DateTime2, Scale: 3)),
        ("datetime2(7)", new SqlType(SqlTypeCategory.DateTime2, Scale: 7)),
        ("datetimeoffset(3)", new SqlType(SqlTypeCategory.DateTimeOffset, Scale: 3)),
        ("datetimeoffset(7)", new SqlType(SqlTypeCategory.DateTimeOffset, Scale: 7)),
        ("uniqueidentifier", new SqlType(SqlTypeCategory.UniqueIdentifier)),
        ("char(10) COLLATE Latin1_General_CI_AS", new SqlType(SqlTypeCategory.Char, Length: 10, Collation: WindowsCollation)),
        ("varchar(10) COLLATE Latin1_General_CI_AS", new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: WindowsCollation)),
        ("varchar(40) COLLATE Latin1_General_CI_AS", new SqlType(SqlTypeCategory.VarChar, Length: 40, Collation: WindowsCollation)),
        ("nchar(10) COLLATE Latin1_General_CI_AS", new SqlType(SqlTypeCategory.NChar, Length: 10, Collation: WindowsCollation)),
        ("nvarchar(10) COLLATE Latin1_General_CI_AS", new SqlType(SqlTypeCategory.NVarChar, Length: 10, Collation: WindowsCollation)),
        ("nvarchar(40) COLLATE Latin1_General_CI_AS", new SqlType(SqlTypeCategory.NVarChar, Length: 40, Collation: WindowsCollation)),
        ("binary(8)", new SqlType(SqlTypeCategory.Binary, Length: 8)),
        ("varbinary(8)", new SqlType(SqlTypeCategory.VarBinary, Length: 8)),
        ("varbinary(16)", new SqlType(SqlTypeCategory.VarBinary, Length: 16)),
    ];

    [Fact]
    public async Task Classify_FixedLengthOperands_AgreesWithThePlanForEveryTypePair()
    {
        var types = Types();
        var ddl = new StringBuilder();
        for (var i = 0; i < types.Count; i++)
        {
            ddl.Append(System.Globalization.CultureInfo.InvariantCulture, $"CREATE TABLE dbo.Probe{i} (Id int NOT NULL PRIMARY KEY, C {types[i].Declaration} NULL); CREATE INDEX IX_Probe{i}_C ON dbo.Probe{i}(C);\n");
        }

        await new ScriptDeployer(Options).DeployAsync(ddl.ToString(), _databaseName);
        var capture = new PlanXmlCapture(Options);
        var mismatches = new List<string>();
        for (var column = 0; column < types.Count; column++)
        {
            for (var operand = 0; operand < types.Count; operand++)
            {
                var engine = await EngineVerdictAsync(capture, column, types[operand].Declaration);
                var tool = VerdictClassifier.Classify(types[column].Type, types[operand].Type, operatorText: "=", compatibilityLevel: CompatibilityLevel);
                if (engine != tool)
                {
                    mismatches.Add($"{types[column].Declaration} = @v {types[operand].Declaration}: engine {engine}, tool {tool}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    private async Task<Verdict> EngineVerdictAsync(PlanXmlCapture capture, int column, string operandDeclaration)
    {
        try
        {
            var plan = await capture.CaptureAsync(
                _databaseName, $"DECLARE @v {operandDeclaration.Replace(" COLLATE Latin1_General_CI_AS", string.Empty, StringComparison.Ordinal)}; SELECT Id FROM dbo.Probe{column} WITH (FORCESEEK) WHERE C = @v;");
            return plan.Contains("GetRange", StringComparison.Ordinal) ? Verdict.RangeSeek : Verdict.SeekPreserved;
        }
        catch (SqlException ex) when (ex.Number == NoPlanBecauseOfHints)
        {
            return Verdict.ScanForced;
        }
        catch (SqlException)
        {
            return Verdict.OperandClash;
        }
    }
}
