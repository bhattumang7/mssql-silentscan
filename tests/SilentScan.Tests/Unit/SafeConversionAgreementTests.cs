using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class SafeConversionAgreementTests
{
    private sealed class Environment : ISafeConversionEnvironment
    {
        public bool UsesCorrectDateTimeConversion => true;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);
    }

    private static int Word(string name)
    {
        Assert.True(CollationWords.TryGet(name, out var word));
        return word;
    }

    private static IReadOnlyList<(string Name, SqlType Type, TypeInfo Info)> Types()
    {
        var windows = new Collation("Latin1_General_CI_AS");
        var word = Word("Latin1_General_CI_AS");
        TypeInfo Fixed(byte xvt, ushort length = 0, byte precision = 0, byte scale = 0) => new(xvt, 0, length, precision, scale, 0);
        TypeInfo Text(byte xvt, ushort length) => new(xvt, 0, length, 0, 0, word);
        return
        [
            ("tinyint", new SqlType(SqlTypeCategory.TinyInt), Fixed(TdsTypeCode.TinyInt, 1, 3)),
            ("smallint", new SqlType(SqlTypeCategory.SmallInt), Fixed(TdsTypeCode.SmallInt, 2, 5)),
            ("int", new SqlType(SqlTypeCategory.Int), Fixed(TdsTypeCode.SqlInt, 4, 10)),
            ("bigint", new SqlType(SqlTypeCategory.BigInt), Fixed(TdsTypeCode.BigInt, 8, 19)),
            ("decimal(10,2)", new SqlType(SqlTypeCategory.Decimal, Precision: 10, Scale: 2), Fixed(TdsTypeCode.SqlDecimal, 9, 10, 2)),
            ("decimal(5,0)", new SqlType(SqlTypeCategory.Decimal, Precision: 5, Scale: 0), Fixed(TdsTypeCode.SqlDecimal, 5, 5, 0)),
            ("numeric(18,6)", new SqlType(SqlTypeCategory.Decimal, Precision: 18, Scale: 6), Fixed(TdsTypeCode.Numeric, 9, 18, 6)),
            ("money", new SqlType(SqlTypeCategory.Money), Fixed(TdsTypeCode.Money, 8, 19, 4)),
            ("smallmoney", new SqlType(SqlTypeCategory.SmallMoney), Fixed(TdsTypeCode.SmallMoney, 4, 10, 4)),
            ("real", new SqlType(SqlTypeCategory.Real), Fixed(TdsTypeCode.Real, 4, 24)),
            ("float", new SqlType(SqlTypeCategory.Float), Fixed(TdsTypeCode.SqlFloat, 8, 53)),
            ("date", new SqlType(SqlTypeCategory.Date), Fixed(TdsTypeCode.Date, 3, 10)),
            ("time(3)", new SqlType(SqlTypeCategory.Time, Scale: 3), Fixed(TdsTypeCode.Time, 5, 12, 3)),
            ("time(7)", new SqlType(SqlTypeCategory.Time, Scale: 7), Fixed(TdsTypeCode.Time, 5, 16, 7)),
            ("datetime2(3)", new SqlType(SqlTypeCategory.DateTime2, Scale: 3), Fixed(TdsTypeCode.DateTime2, 8, 23, 3)),
            ("datetime2(7)", new SqlType(SqlTypeCategory.DateTime2, Scale: 7), Fixed(TdsTypeCode.DateTime2, 8, 27, 7)),
            ("char(10)", new SqlType(SqlTypeCategory.Char, Length: 10, Collation: windows), Text(TdsTypeCode.SqlChar, 10)),
            ("varchar(10)", new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: windows), Text(TdsTypeCode.VarChar, 10)),
            ("varchar(40)", new SqlType(SqlTypeCategory.VarChar, Length: 40, Collation: windows), Text(TdsTypeCode.VarChar, 40)),
            ("nchar(10)", new SqlType(SqlTypeCategory.NChar, Length: 10, Collation: windows), Text(TdsTypeCode.NChar, 20)),
            ("nvarchar(10)", new SqlType(SqlTypeCategory.NVarChar, Length: 10, Collation: windows), Text(TdsTypeCode.NVarChar, 20)),
            ("nvarchar(40)", new SqlType(SqlTypeCategory.NVarChar, Length: 40, Collation: windows), Text(TdsTypeCode.NVarChar, 80)),
            ("binary(8)", new SqlType(SqlTypeCategory.Binary, Length: 8), Fixed(TdsTypeCode.Binary, 8)),
            ("varbinary(8)", new SqlType(SqlTypeCategory.VarBinary, Length: 8), Fixed(TdsTypeCode.VarBinary, 8)),
            ("varbinary(16)", new SqlType(SqlTypeCategory.VarBinary, Length: 16), Fixed(TdsTypeCode.VarBinary, 16)),
        ];
    }

    [Fact]
    public void Check_AgreesWithTheConversionModelForEveryPair()
    {
        var types = Types();
        var mismatches = new List<string>();
        foreach (var (fromName, fromType, fromInfo) in types)
        {
            foreach (var (toName, toType, toInfo) in types)
            {
                var from = ConversionType.From(fromType)!.Value;
                var to = ConversionType.From(toType)!.Value;
                var model = ConversionModel.IsSafeConvert(from, to, 170);
                var port = SafeConversion.Check(fromInfo, toInfo, new Environment());
                if (model != port)
                {
                    mismatches.Add($"{fromName} -> {toName}: model {model}, port {port}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(System.Environment.NewLine, mismatches.Take(30)));
    }
}
