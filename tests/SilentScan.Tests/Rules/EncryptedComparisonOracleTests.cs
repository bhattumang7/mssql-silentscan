using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class EncryptedComparisonOracleTests : IAsyncLifetime
{
    private const int OperandClash = 402;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(EncryptedComparisonOracleTests)}_{Guid.NewGuid():N}";

    private sealed class Environment : IComparisonEnvironment
    {
        public bool UsesAlternateCollationRule => false;

        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;
    }

    private sealed record Shape(string Declaration, byte Xvt, ushort Length, byte Precision = 0, byte Scale = 0, bool Text = false);

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        const string path = "CurrentUser/My/0000000000000000000000000000000000000000";
        var pathBytes = Encoding.Unicode.GetBytes(path);
        var value = new List<byte> { 1, (byte)pathBytes.Length, (byte)(pathBytes.Length >> 8), 0, 1 };
        value.AddRange(pathBytes);
        value.AddRange(Enumerable.Repeat((byte)0x11, 256));
        var hex = Convert.ToHexString(value.ToArray());
        const string algorithm = "COLUMN_ENCRYPTION_KEY = cek, ENCRYPTION_TYPE = DETERMINISTIC, ALGORITHM = 'AEAD_AES_256_CBC_HMAC_SHA_256'";
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        foreach (var statement in new[]
        {
            $"CREATE COLUMN MASTER KEY cmk WITH (KEY_STORE_PROVIDER_NAME = 'MSSQL_CERTIFICATE_STORE', KEY_PATH = '{path}')",
            $"CREATE COLUMN ENCRYPTION KEY cek WITH VALUES (COLUMN_MASTER_KEY = cmk, ALGORITHM = 'RSA_OAEP', ENCRYPTED_VALUE = 0x{hex})",
            $"CREATE TABLE t (Id int PRIMARY KEY, cv varchar(20) COLLATE Latin1_General_BIN2 ENCRYPTED WITH ({algorithm}), ci int ENCRYPTED WITH ({algorithm}), cn nvarchar(20) COLLATE Latin1_General_BIN2 ENCRYPTED WITH ({algorithm}), rv varchar(20) COLLATE Latin1_General_BIN2 ENCRYPTED WITH ({algorithm.Replace("DETERMINISTIC", "RANDOMIZED", StringComparison.Ordinal)}))",
        })
        {
            await using var command = new SqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static TypeInfo Plain(Shape shape, int collation) =>
        new(shape.Xvt, 0, shape.Length, shape.Precision, shape.Scale, shape.Text ? collation : 0);

    private static TypeInfo AsEncrypted(Shape shape, int collation) =>
        new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, shape.Text ? collation : 0)
        {
            UnencryptedXvt = shape.Xvt,
            EncryptionWord1C = shape.Length,
            EncryptionByte1E = shape.Precision,
            EncryptionByte1F = shape.Scale,
            EncryptionByte1A = 0x10,
            EncryptionWord18 = 1,
        };

    [Fact]
    public async Task Check_AgreesWithTheEngineWhenTheOperandIsTypedLikeTheEncryptedColumn()
    {
        Assert.True(CollationWords.TryGet("Latin1_General_BIN2", out var binary));
        var columns = new[]
        {
            ("cv", new Shape("varchar(20)", TdsTypeCode.VarChar, 20, Text: true), binary),
            ("ci", new Shape("int", TdsTypeCode.SqlInt, 4), 0),
            ("cn", new Shape("nvarchar(20)", TdsTypeCode.NVarChar, 40, Text: true), binary),
        };
        var variables = new[]
        {
            new Shape("varchar(20)", TdsTypeCode.VarChar, 20, Text: true),
            new Shape("varchar(5)", TdsTypeCode.VarChar, 5, Text: true),
            new Shape("varchar(100)", TdsTypeCode.VarChar, 100, Text: true),
            new Shape("char(20)", TdsTypeCode.SqlChar, 20, Text: true),
            new Shape("varchar(max)", TdsTypeCode.VarChar, 0xffff, Text: true),
            new Shape("nvarchar(20)", TdsTypeCode.NVarChar, 40, Text: true),
            new Shape("int", TdsTypeCode.SqlInt, 4),
            new Shape("bigint", TdsTypeCode.BigInt, 8),
            new Shape("smallint", TdsTypeCode.SmallInt, 2),
            new Shape("tinyint", TdsTypeCode.TinyInt, 1),
            new Shape("varbinary(20)", TdsTypeCode.VarBinary, 20),
            new Shape("sql_variant", TdsTypeCode.SqlVariant, 8016),
            new Shape("decimal(10,2)", TdsTypeCode.SqlDecimal, 9, 10, 2),
        };
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        foreach (var (name, column, columnCollation) in columns)
        {
            foreach (var variable in variables)
            {
                var sql = $"BEGIN TRY EXEC sp_executesql N'DECLARE @v {variable.Declaration}; SELECT Id FROM t WHERE {name} = @v;'; SELECT 0; END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH";
                await using var command = new SqlCommand(sql, connection);
                var engine = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                var left = new ComparisonOperand(AsEncrypted(column, columnCollation), true, 2, true);
                var right = new ComparisonOperand(AsEncrypted(variable, binary), false, 0, false);
                var tool = ComparisonOperandCheck.Check(left, right, true, new Environment());
                var toolClash = tool.Outcome == ComparisonCheckOutcome.IncompatibleTypes;
                if (toolClash != (engine == OperandClash))
                {
                    mismatches.Add($"{column.Declaration} column vs {variable.Declaration}: engine {engine}, tool {tool.Outcome}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(System.Environment.NewLine, mismatches));
    }

    [Fact]
    public async Task CompareOperands_AgreesWithTheEngineForEveryOperatorOnADeterministicAndARandomizedColumn()
    {
        var operators = new (string Sql, int Kind, bool NullOperand)[]
        {
            ("= @v", EncryptionDeduction.Equal, false),
            ("<> @v", EncryptionDeduction.NotEqual, false),
            ("< @v", EncryptionDeduction.Less, false),
            (">= @v", EncryptionDeduction.GreaterOrEqual, false),
            ("IS NULL", EncryptionDeduction.IsNull, true),
            ("IS NOT NULL", EncryptionDeduction.IsNotNull, true),
        };
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        foreach (var (column, kind) in new[] { ("cv", EncryptionMetadata.DeterministicKind), ("rv", EncryptionMetadata.RandomizedKind) })
        {
            foreach (var (sql, comparison, nullOperand) in operators)
            {
                var statement = $"BEGIN TRY EXEC sp_executesql N'DECLARE @v varchar(20); SELECT Id FROM t WHERE {column} {sql};'; SELECT 0; END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH";
                await using var command = new SqlCommand(statement, connection);
                var engine = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                var metadata = new EncryptionMetadata(7, 3, 0x1234, kind, 2, 1, 0, kind);
                var strongest = EncryptionDeduction.ForCompare(comparison, false, nullOperand, false, true);
                var tool = EncryptionDeduction.CompareOperands(metadata, EncryptionMetadata.Variable, strongest);
                if (tool != engine)
                {
                    mismatches.Add($"{column} {sql}: engine {engine}, tool {tool}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(System.Environment.NewLine, mismatches));
    }

    private static EncryptedComparison Comparison(string column, string variable, int kind = EncryptionDeduction.Equal)
    {
        Assert.True(CollationWords.TryGet("Latin1_General_BIN2", out var binary));
        var columnShape = column switch
        {
            "cv" => new Shape("varchar(20)", TdsTypeCode.VarChar, 20, Text: true),
            "ci" => new Shape("int", TdsTypeCode.SqlInt, 4),
            _ => new Shape("nvarchar(20)", TdsTypeCode.NVarChar, 40, Text: true),
        };
        var variableShape = variable switch
        {
            "varchar(20)" => new Shape(variable, TdsTypeCode.VarChar, 20, Text: true),
            "nvarchar(20)" => new Shape(variable, TdsTypeCode.NVarChar, 40, Text: true),
            _ => new Shape("int", TdsTypeCode.SqlInt, 4),
        };
        var encrypted = AsEncrypted(columnShape, binary) with { EncryptionByte1A = 0x10 };
        return new EncryptedComparison(encrypted with { EncryptionWord18 = 1, Qword8 = 7, Word2 = 3 }, Plain(variableShape, binary), kind, false);
    }

    [Fact]
    public async Task Check_ReportsTheSameErrorsAsTheEngineAcrossStatementsOfOneBatch()
    {
        var cases = new (string Sql, EncryptedComparison[][] Statements)[]
        {
            ("DECLARE @v nvarchar(20); SELECT Id FROM t WHERE cv = @v; SELECT Id FROM t WHERE ci = @v;", [[Comparison("cv", "nvarchar(20)")], [Comparison("ci", "nvarchar(20)")]]),
            ("DECLARE @v nvarchar(20); SELECT Id FROM t WHERE cv = @v AND cn = @v;", [[Comparison("cv", "nvarchar(20)"), Comparison("cn", "nvarchar(20)")]]),
            ("DECLARE @v nvarchar(20), @w varchar(20); SELECT Id FROM t WHERE cv = @v; SELECT Id FROM t WHERE cv < @w;", [[Comparison("cv", "nvarchar(20)")], [Comparison("cv", "varchar(20)", EncryptionDeduction.Less)]]),
            ("DECLARE @w varchar(20); SELECT Id FROM t WHERE cv = @w; SELECT Id FROM t WHERE cv = @w;", [[Comparison("cv", "varchar(20)")], [Comparison("cv", "varchar(20)")]]),
            ("DECLARE @v nvarchar(20); SELECT Id FROM t WHERE cn = @v; SELECT Id FROM t WHERE ci = @v;", [[Comparison("cn", "nvarchar(20)")], [Comparison("ci", "nvarchar(20)")]]),
        };
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        foreach (var (sql, statements) in cases)
        {
            var engine = new List<int>();
            try
            {
                await using var command = new SqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException exception)
            {
                engine.AddRange(exception.Errors.Cast<SqlError>().Select(e => e.Number));
            }

            var tool = EncryptedComparisonBatch.Check(statements, new Environment()).Select(e => e.Number).ToList();
            if (!engine.SequenceEqual(tool))
            {
                mismatches.Add($"{sql}: engine [{string.Join(",", engine)}], tool [{string.Join(",", tool)}]");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(System.Environment.NewLine, mismatches));
    }
}
