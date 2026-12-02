using JoinCase = SilentScan.Tests.Predicates.PartialCompositeForeignKeyWrappedPairEngineAgreementTests.JoinCase;

namespace SilentScan.Tests.Predicates;

public sealed class PartialCompositeForeignKeyKeyFamilyFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        string.Concat(PartialCompositeForeignKeyKeyFamilyEngineAgreementTests.Families.Select(f => f.Ddl))
        + string.Concat(PartialCompositeForeignKeyKeyFamilyEngineAgreementTests.Families.Select(f => f.Case).Select(c =>
            $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.ModuleStatement} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyKeyFamilyEngineAgreementTests(PartialCompositeForeignKeyKeyFamilyFixture fixture) : IClassFixture<PartialCompositeForeignKeyKeyFamilyFixture>
{
    internal sealed record Family(string Name, string KeyType, string OperandType, string FirstKey, string SecondKey, string FirstOperand, string SecondOperand, bool FansOut)
    {
        public string Ddl => $"""
            CREATE TABLE dbo.Ref{Name} (a INT NOT NULL, b {KeyType} NOT NULL, CONSTRAINT PK_Ref{Name} PRIMARY KEY (a, b));
            GO
            CREATE TABLE dbo.Ch{Name} (id INT NOT NULL PRIMARY KEY, a INT NOT NULL, b {KeyType} NOT NULL, v {OperandType} NOT NULL,
                CONSTRAINT FK_Ch{Name} FOREIGN KEY (a, b) REFERENCES dbo.Ref{Name} (a, b));
            GO
            INSERT INTO dbo.Ref{Name} (a, b) VALUES (1, {FirstKey}), (1, {SecondKey});
            INSERT INTO dbo.Ch{Name} (id, a, b, v) VALUES (1, 1, {FirstKey}, {FirstOperand}), (2, 1, {SecondKey}, {SecondOperand});
            GO

            """;

        public JoinCase Case => new(
            Name, $"dbo.Ch{Name} c JOIN dbo.Ref{Name} p ON c.a = p.a AND ISNULL(c.v, c.v) = p.b", null, "c.id", FansOut, FansOut, FansOut ? "b" : null);
    }

    private static Family Silent(string name, string keyType, string operandType, string first, string second) =>
        new(name, keyType, operandType, first, second, first, second, false);

    internal static readonly Family[] Families =
    [
        Silent("SmallintKeyBigintOperand", "SMALLINT", "BIGINT", "1", "2"),
        Silent("BigintKeySmallintOperand", "BIGINT", "SMALLINT", "1", "2"),
        Silent("IntKeyDecimalOperand", "INT", "DECIMAL(18,6)", "1", "2"),
        Silent("DecimalKeyIntOperand", "DECIMAL(10,2)", "INT", "1", "2"),
        Silent("DecimalKeyWiderDecimalOperand", "DECIMAL(10,2)", "DECIMAL(18,6)", "1.01", "1.02"),
        Silent("DecimalKeyNarrowerDecimalOperand", "DECIMAL(18,6)", "DECIMAL(10,2)", "1.01", "1.02"),
        Silent("FloatKeyRealOperand", "FLOAT", "REAL", "1.5", "2.5"),
        Silent("RealKeyFloatOperand", "REAL", "FLOAT", "1.5", "2.5"),
        Silent("FloatKeyBigintOperand", "FLOAT", "BIGINT", "1", "2"),
        Silent("RealKeyIntOperand", "REAL", "INT", "16777216", "2"),
        Silent("FloatKeyDecimalOperand", "FLOAT", "DECIMAL(10,2)", "1.01", "1.02"),
        Silent("DatetimeoffsetKeyDatetime2Operand", "DATETIMEOFFSET(7)", "DATETIME2(0)", "'2020-01-01T00:00:00'", "'2020-01-01T00:00:01'"),
        Silent("Datetime2KeyDateOperand", "DATETIME2(7)", "DATE", "'2020-01-01'", "'2020-01-02'"),
        Silent("DateKeyDatetimeOperand", "DATE", "DATETIME", "'2020-01-01'", "'2020-01-02'"),
        Silent("SmalldatetimeKeyDatetime2Operand", "SMALLDATETIME", "DATETIME2(7)", "'2020-01-01T00:00:00'", "'2020-01-01T00:01:00'"),
        Silent("TimeKeyCoarserTimeOperand", "TIME(7)", "TIME(0)", "'00:00:00'", "'00:00:01'"),
        Silent("CoarseTimeKeyFinerTimeOperand", "TIME(0)", "TIME(7)", "'00:00:00'", "'00:00:01'"),
        Silent("BitKeyBitOperand", "BIT", "BIT", "0", "1"),
        Silent("UniqueidentifierKeyUniqueidentifierOperand", "UNIQUEIDENTIFIER", "UNIQUEIDENTIFIER", "'00000000-0000-0000-0000-000000000001'", "'00000000-0000-0000-0000-000000000002'"),
        new("BigintKeyFloatOperand", "BIGINT", "FLOAT", "9007199254740992", "9007199254740993", "9007199254740992", "9007199254740992", true),
        new("BigintKeyRealOperand", "BIGINT", "REAL", "16777216", "16777217", "16777216", "16777216", true),
        new("IntKeyRealOperand", "INT", "REAL", "16777216", "16777217", "16777216", "16777216", true),
        new("DecimalKeyFloatOperand", "DECIMAL(38,0)", "FLOAT", "9007199254740992", "9007199254740993", "9007199254740992", "9007199254740992", true),
        new("DecimalKeyRealOperand", "DECIMAL(10,2)", "REAL", "1000000.00", "1000000.01", "1000000", "1000000", true),
    ];

    public static TheoryData<string> FamilyNames()
    {
        var data = new TheoryData<string>();
        foreach (var family in Families)
        {
            data.Add(family.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FamilyNames))]
    public Task ScannerReportsAWrappedChildOperandExactlyWhenItsTypeCanMatchTwoKeysOnBothServers(string name) =>
        PartialCompositeForeignKeyWrappedPairEngineAgreementTests.AssertAgreementAsync(Families.Single(f => f.Name == name).Case, fixture.Servers);
}
