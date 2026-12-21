using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class AssignmentTypeCheckOracleTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private sealed class Environment : IAssignmentEnvironment
    {
        public bool ConsultsEncryptionChange => false;

        public bool HasBindEnvironment => false;

        public bool HasExpression => false;

        public bool ExpressionNamesSimpleColumn => false;

        public bool UsesCorrectDateTimeConversion => true;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => false;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CanCollateNonNChar(int collationWord) => true;

        public bool IsCodePageSupported(int codePage) => true;

        public bool IsLegacyLobTargetEligible(TypeInfo target) => true;

        public bool CollectionsEqual(TypeInfo first, TypeInfo second) => true;

        public bool CharacterCollationsDiffer(TypeInfo first, TypeInfo second) => false;
    }

    private static IReadOnlyList<(string Declaration, TypeInfo Type)> Types(string collation)
    {
        Assert.True(CollationWords.TryGet(collation, out var word));
        TypeInfo Fixed(byte xvt, ushort length = 0, byte precision = 0, byte scale = 0) => new(xvt, 0, length, precision, scale, 0);
        TypeInfo Text(byte xvt, ushort length) => new(xvt, 0, length, 0, 0, word);
        return
        [
            ("tinyint", Fixed(TdsTypeCode.TinyInt, 1)),
            ("smallint", Fixed(TdsTypeCode.SmallInt, 2)),
            ("int", Fixed(TdsTypeCode.SqlInt, 4)),
            ("bigint", Fixed(TdsTypeCode.BigInt, 8)),
            ("bit", Fixed(TdsTypeCode.Bit, 1)),
            ("decimal(10,2)", Fixed(TdsTypeCode.SqlDecimal, 9, 10, 2)),
            ("numeric(18,6)", Fixed(TdsTypeCode.Numeric, 9, 18, 6)),
            ("money", Fixed(TdsTypeCode.Money, 8)),
            ("smallmoney", Fixed(TdsTypeCode.SmallMoney, 4)),
            ("real", Fixed(TdsTypeCode.Real, 4)),
            ("float", Fixed(TdsTypeCode.SqlFloat, 8)),
            ("date", Fixed(TdsTypeCode.Date, 3)),
            ("time(3)", Fixed(TdsTypeCode.Time, 5, 0, 3)),
            ("datetime", Fixed(TdsTypeCode.DateTime, 8)),
            ("smalldatetime", Fixed(TdsTypeCode.SmallDateTime, 4)),
            ("datetime2(3)", Fixed(TdsTypeCode.DateTime2, 8, 0, 3)),
            ("datetimeoffset(3)", Fixed(TdsTypeCode.DateTimeOffset, 10, 0, 3)),
            ("uniqueidentifier", Fixed(TdsTypeCode.UniqueIdentifier, 16)),
            ($"char(10)", Text(TdsTypeCode.SqlChar, 10)),
            ($"varchar(10)", Text(TdsTypeCode.VarChar, 10)),
            ($"nchar(10)", Text(TdsTypeCode.NChar, 20)),
            ($"nvarchar(10)", Text(TdsTypeCode.NVarChar, 20)),
            ("binary(8)", Fixed(TdsTypeCode.Binary, 8)),
            ("varbinary(8)", Fixed(TdsTypeCode.VarBinary, 8)),
        ];
    }

    [Fact]
    public async Task Check_AgreesWithAColumnAssignedThroughAVariableOnTheEngineForEveryTypePair()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(database: null));
        await connection.OpenAsync();
        await using var collationCommand = new SqlCommand("SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))", connection);
        var types = Types((string)(await collationCommand.ExecuteScalarAsync())!);
        var mismatches = new List<string>();
        foreach (var (columnDeclaration, column) in types)
        {
            foreach (var (variableDeclaration, variable) in types)
            {
                var sql = $"BEGIN TRY EXEC sp_executesql N'CREATE TABLE #t(c {columnDeclaration} NULL); DECLARE @v {variableDeclaration}; UPDATE #t SET @v = c = c;'; SELECT 0; END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH";
                await using var command = new SqlCommand(sql, connection);
                var engine = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                var tool = AssignmentTypeCheck.Check(column, variable, new Environment()).ErrorNumber;
                if (tool != engine)
                {
                    mismatches.Add($"column {columnDeclaration}, variable {variableDeclaration}: engine {engine}, tool {tool}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} differences:{System.Environment.NewLine}{string.Join(System.Environment.NewLine, mismatches.Take(60))}");
    }
}
