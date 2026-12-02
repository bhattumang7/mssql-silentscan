using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class PartialCompositeForeignKeyCollationFixture : ScannedDatabaseFixture
{
    private const string CodePageSource = """
        CREATE TABLE dbo.Source (v VARCHAR(10) COLLATE Latin1_General_100_BIN2 NULL, raw VARBINARY(4) NULL, wide NVARCHAR(4) COLLATE Latin1_General_100_BIN2 NULL);
        GO
        WITH n AS (SELECT TOP (256) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects)
        INSERT INTO dbo.Source (raw)
        SELECT CAST(i AS BINARY(1)) FROM n
        UNION ALL SELECT CAST(x.i AS BINARY(1)) + CAST(y.i AS BINARY(1)) FROM n AS x CROSS JOIN n AS y;
        WITH n AS (SELECT TOP (65536) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b),
            ascii AS (SELECT i FROM n WHERE i BETWEEN 32 AND 126)
        INSERT INTO dbo.Source (wide)
        SELECT NCHAR(i) FROM n WHERE i NOT BETWEEN 55296 AND 57343
        UNION ALL SELECT NCHAR(x.i) + NCHAR(y.i) FROM ascii AS x CROSS JOIN ascii AS y
        UNION ALL SELECT w FROM (VALUES (N'ss'), (NCHAR(223)), (N'ae'), (NCHAR(230)), (N'oe'), (NCHAR(339)), (N'th'), (NCHAR(254)), (N'ff'), (NCHAR(64256))) AS e(w);
        GO

        """;

    protected override string Script => CodePageSource + string.Concat(PartialCompositeForeignKeyCollationEngineAgreementTests.Keys.Select(k => k.Ddl))
        + string.Concat(PartialCompositeForeignKeyCollationEngineAgreementTests.Keys.Select(k =>
            $"CREATE PROCEDURE dbo.{k.Procedure} AS BEGIN SELECT c.id FROM {k.Join}; END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class PartialCompositeForeignKeyCollationEngineAgreementTests(PartialCompositeForeignKeyCollationFixture fixture) : IClassFixture<PartialCompositeForeignKeyCollationFixture>
{
    internal sealed record CollatedKey(string Name, string Collation, string KeyType, bool MergesKeys)
    {
        public string Procedure => "Case_" + Name;

        public string Join => $"dbo.Ch{Name} c JOIN dbo.Ref{Name} p ON c.a = p.a AND COALESCE(c.bn, c.bn) = p.b";

        public string MeasuredJoin => $"dbo.Ch{Name} c JOIN dbo.Ref{Name} p ON c.a = p.a AND COALESCE(c.bn, c.bn) = CAST(p.b AS NVARCHAR(10))";

        private bool IsUtf8 => Collation.EndsWith("_UTF8", StringComparison.Ordinal);

        private string KeyValues => IsUtf8
            ? $"SELECT 1, CAST(wide COLLATE {Collation} AS {KeyType}) FROM dbo.Source WHERE wide IS NOT NULL"
            : $"SELECT 1, CAST(CAST(raw AS VARCHAR(10)) COLLATE {Collation} AS {KeyType}) FROM dbo.Source WHERE raw IS NOT NULL";

        public string Ddl => $"""
            CREATE TABLE dbo.Ref{Name} (a INT NOT NULL, b {KeyType} COLLATE {Collation} NOT NULL);
            ALTER TABLE dbo.Ref{Name} ADD CONSTRAINT PK_Ref{Name} PRIMARY KEY (a, b) WITH (IGNORE_DUP_KEY = ON);
            GO
            CREATE TABLE dbo.Ch{Name} (id INT IDENTITY NOT NULL PRIMARY KEY, a INT NOT NULL, b {KeyType} COLLATE {Collation} NULL,
                bn NVARCHAR(10) COLLATE {Collation} NOT NULL, CONSTRAINT FK_Ch{Name} FOREIGN KEY (a, b) REFERENCES dbo.Ref{Name} (a, b));
            GO
            INSERT INTO dbo.Ref{Name} (a, b) {KeyValues};
            INSERT INTO dbo.Ch{Name} (a, bn) SELECT a, CAST(b AS NVARCHAR(10)) FROM dbo.Ref{Name};
            INSERT INTO dbo.Ch{Name} (a, bn) SELECT 1, wide FROM dbo.Source WHERE DATALENGTH(wide) = 4 OR UNICODE(wide) IN (223, 230, 339, 254, 64256);
            GO

            """;
    }

    internal static readonly CollatedKey[] Keys =
    [
        new("Windows", "Latin1_General_100_CI_AS", "VARCHAR(10)", false),
        new("WindowsChar", "Latin1_General_100_CI_AS", "CHAR(2)", false),
        new("WindowsAccentInsensitive", "Latin1_General_CI_AI", "VARCHAR(10)", false),
        new("WindowsPhoneBook", "German_PhoneBook_CI_AS", "VARCHAR(10)", false),
        new("Binary", "Latin1_General_100_BIN", "VARCHAR(10)", false),
        new("Binary2", "Latin1_General_100_BIN2", "VARCHAR(10)", false),
        new("Utf8", "Latin1_General_100_CI_AS_SC_UTF8", "VARCHAR(10)", false),
        new("Utf8Char", "Latin1_General_100_CI_AS_SC_UTF8", "CHAR(8)", false),
        new("Japanese", "Japanese_CI_AS", "VARCHAR(10)", false),
        new("ChineseSimplified", "Chinese_PRC_CI_AS", "VARCHAR(10)", false),
        new("ChineseTraditional", "Chinese_Taiwan_Stroke_CI_AS", "VARCHAR(10)", false),
        new("Korean", "Korean_Wansung_CI_AS", "VARCHAR(10)", false),
        new("SqlCp1252", "SQL_Latin1_General_CP1_CI_AS", "VARCHAR(10)", true),
        new("SqlCp1252Char", "SQL_Latin1_General_CP1_CI_AS", "CHAR(2)", true),
        new("SqlCp1252CaseSensitive", "SQL_Latin1_General_CP1_CS_AS", "VARCHAR(10)", true),
        new("SqlCp850", "SQL_Latin1_General_CP850_CI_AS", "VARCHAR(10)", true),
        new("SqlCp1250", "SQL_Latin1_General_CP1250_CI_AS", "VARCHAR(10)", true),
    ];

    public static TheoryData<string> KeyNames()
    {
        var data = new TheoryData<string>();
        foreach (var key in Keys)
        {
            data.Add(key.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(KeyNames))]
    public async Task ScannerReportsAUnicodeOperandExactlyWhereOneValueMatchesTwoKeysOverTheWholeCodePageOnBothServers(string name)
    {
        var key = Keys.Single(k => k.Name == name);
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                $"SELECT MAX(m), COUNT(*), (SELECT COUNT(*) FROM dbo.Ref{key.Name}) FROM (SELECT COUNT(*) AS m FROM {key.MeasuredJoin} GROUP BY c.id) AS x;",
                connection)
            { CommandTimeout = 300 };
            await using (var reader = await command.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                var maxMatches = reader.GetInt32(0);
                var matchedChildren = reader.GetInt32(1);
                var keys = reader.GetInt32(2);
                var label = $"{name} on {server.Label}: at most {maxMatches.ToString(CultureInfo.InvariantCulture)} keys per value over {keys} keys and {matchedChildren} matched values";
                Assert.True(keys > 90, label);
                Assert.True(matchedChildren >= keys / 2, label);
                Assert.True(key.MergesKeys == maxMatches > 1, label);
            }

            var findings = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<PartialCompositeForeignKeyJoinFinding>()
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, key.Procedure))
                .ToList();
            Assert.True(key.MergesKeys == findings.Count > 0, $"{name} on {server.Label}: the scanner reported {findings.Count} finding(s).");
        }
    }
}
