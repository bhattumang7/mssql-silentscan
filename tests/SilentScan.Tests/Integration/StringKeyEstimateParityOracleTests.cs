using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class StringKeyEstimateParityOracleTests : IAsyncLifetime
{
    private const double RelativePrecision = 2e-5;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private static readonly (string Name, string Type)[] Columns =
    [
        ("VDefault", "VARCHAR(12)"),
        ("VWinCi", "VARCHAR(12) COLLATE Latin1_General_CI_AS"),
        ("VWinCs", "VARCHAR(12) COLLATE Latin1_General_CS_AS"),
        ("VBin2", "VARCHAR(12) COLLATE Latin1_General_BIN2"),
        ("VBin", "VARCHAR(12) COLLATE Latin1_General_BIN"),
        ("VSqlCs", "VARCHAR(12) COLLATE SQL_Latin1_General_CP1_CS_AS"),
        ("VJapanese", "VARCHAR(12) COLLATE Japanese_CI_AS"),
        ("VTurkish", "VARCHAR(12) COLLATE Turkish_CI_AS"),
        ("NDefault", "NVARCHAR(12)"),
        ("NWinCi", "NVARCHAR(12) COLLATE Latin1_General_CI_AS"),
        ("NWinCs", "NVARCHAR(12) COLLATE Latin1_General_CS_AS"),
        ("NBin2", "NVARCHAR(12) COLLATE Latin1_General_BIN2"),
        ("NTurkish", "NVARCHAR(12) COLLATE Turkish_CI_AS"),
        ("CWinCi", "CHAR(8) COLLATE Latin1_General_CI_AS"),
    ];

    private readonly string _databaseName = $"{nameof(StringKeyEstimateParityOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(BuildScript(), _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static string BuildScript()
    {
        var columnDefinitions = string.Join(", ", Columns.Select(c => $"{c.Name} {c.Type} NOT NULL"));
        var generatorA = "CONCAT(IIF(n % 2 = 0, CHAR(65 + n % 23), CHAR(97 + n % 23)), CHAR(97 + (n / 26) % 26), RIGHT(CONCAT('00', n % 97), 2))";
        var generatorB = "CONCAT(IIF(n % 3 = 0, CHAR(66 + n % 19), CHAR(98 + n % 19)), CHAR(100 + (n / 3) % 20), RIGHT(CONCAT('0', n % 53), 2))";
        var selectA = string.Join(", ", Columns.Select(_ => generatorA));
        var selectB = string.Join(", ", Columns.Select(_ => generatorB));
        var statistics = string.Join("\n", Columns.SelectMany(c => new[]
        {
            $"CREATE STATISTICS ST_SA_{c.Name} ON dbo.SA ({c.Name}) WITH FULLSCAN;",
            $"CREATE STATISTICS ST_SB_{c.Name} ON dbo.SB ({c.Name}) WITH FULLSCAN;",
        }));
        return $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.SA ({columnDefinitions});
            CREATE TABLE dbo.SB ({columnDefinitions});
            GO
            WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.SA SELECT {selectA} FROM N;
            WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.SB SELECT {selectB} FROM N;
            {statistics}
            GO
            """;
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var (name, _) in Columns)
        {
            foreach (var shape in new[] { "eq", "eq-absent", "lt", "between", "like-prefix", "like-contains", "like-pattern", "gt", "ne", "not-in-list", "in-list", "join-eq", "join-lt", "semi-eq", "anti-eq" })
            {
                data.Add(name, shape);
            }
        }

        return data;
    }

    private static string StatementFor(string column, string shape) => shape switch
    {
        "eq" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} = 'Dd12'",
        "eq-absent" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} = 'zz99'",
        "lt" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} < 'Mm50'",
        "between" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} BETWEEN 'Cc10' AND 'Qq60'",
        "like-prefix" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} LIKE 'Dd%'",
        "like-contains" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} LIKE '%d1%'",
        "like-pattern" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} LIKE 'D_1%'",
        "gt" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} >= 'Mm50'",
        "ne" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} <> 'Dd12'",
        "not-in-list" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} NOT IN ('Dd12', 'Hh40')",
        "in-list" => $"SELECT 1 AS c FROM dbo.SA a WHERE a.{column} IN ('Dd12', 'Hh40', 'Rr77')",
        "join-eq" => $"SELECT 1 AS c FROM dbo.SA a INNER JOIN dbo.SB b ON a.{column} = b.{column}",
        "join-lt" => $"SELECT 1 AS c FROM dbo.SA a INNER JOIN dbo.SB b ON a.{column} < b.{column}",
        "semi-eq" => $"SELECT 1 AS c FROM dbo.SA a WHERE EXISTS (SELECT 1 FROM dbo.SB b WHERE a.{column} = b.{column})",
        _ => $"SELECT 1 AS c FROM dbo.SA a WHERE NOT EXISTS (SELECT 1 FROM dbo.SB b WHERE a.{column} = b.{column})",
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EstimateMatchesServerOrDeclines(string column, string shape)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = StatementFor(column, shape);
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }

    [Theory]
    [InlineData("a.VDefault > 'Dd' AND a.VDefault < 'Gg'")]
    [InlineData("a.VDefault >= 'Dd' AND a.VDefault < 'Gg'")]
    [InlineData("a.VDefault < 'Cc' OR a.VDefault > 'Rr'")]
    [InlineData("a.VDefault < 'Ee12abcdefghi'")]
    [InlineData("a.VDefault <= 'Ee12abcdefghi'")]
    [InlineData("a.VDefault > 'Ee12abcdefghi'")]
    [InlineData("a.VDefault >= 'Ee12abcdefghi'")]
    [InlineData("a.VDefault < 'Ee12abcdefghijklmno'")]
    [InlineData("a.VDefault <= 'Ee12abcdefghijklmno'")]
    [InlineData("a.VDefault > 'Ee12abcdefghijklmno'")]
    [InlineData("a.VDefault >= 'Ee12abcdefghijklmno'")]
    [InlineData("a.VDefault < 'Dd5xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'")]
    [InlineData("a.VDefault <= 'Dd5xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'")]
    [InlineData("a.VDefault > 'Dd5xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'")]
    [InlineData("a.VDefault >= 'Dd5xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'")]
    [InlineData("a.VDefault < 'Ee12abcdefgh   '")]
    [InlineData("a.VDefault <= 'Ee12abcdefgh   '")]
    [InlineData("a.VDefault > 'Ee12abcdefgh   '")]
    [InlineData("a.VDefault >= 'Ee12abcdefgh   '")]
    [InlineData("a.VDefault < 'Dd'")]
    [InlineData("a.VDefault <= 'Dd'")]
    [InlineData("a.VDefault > 'Dd'")]
    [InlineData("a.VDefault >= 'Dd'")]
    [InlineData("a.VDefault < 'dd50'")]
    [InlineData("a.VDefault <= 'dd50'")]
    [InlineData("a.VDefault > 'dd50'")]
    [InlineData("a.VDefault >= 'dd50'")]
    [InlineData("a.VDefault < 'Dd5'")]
    [InlineData("a.VDefault <= 'Dd5'")]
    [InlineData("a.VDefault > 'Dd5'")]
    [InlineData("a.VDefault >= 'Dd5'")]
    [InlineData("a.VDefault < 'b'")]
    [InlineData("a.VDefault <= 'b'")]
    [InlineData("a.VDefault > 'b'")]
    [InlineData("a.VDefault >= 'b'")]
    [InlineData("a.VDefault < 'q'")]
    [InlineData("a.VDefault <= 'q'")]
    [InlineData("a.VDefault > 'q'")]
    [InlineData("a.VDefault >= 'q'")]
    [InlineData("a.VDefault < 'Ccc'")]
    [InlineData("a.VDefault <= 'Ccc'")]
    [InlineData("a.VDefault > 'Ccc'")]
    [InlineData("a.VDefault >= 'Ccc'")]
    [InlineData("a.VDefault < 'M0'")]
    [InlineData("a.VDefault <= 'M0'")]
    [InlineData("a.VDefault > 'M0'")]
    [InlineData("a.VDefault >= 'M0'")]
    [InlineData("a.VDefault < 'dc47'")]
    [InlineData("a.VDefault <= 'dc47'")]
    [InlineData("a.VDefault > 'dc47'")]
    [InlineData("a.VDefault >= 'dc47'")]
    [InlineData("a.VDefault < 'DF43'")]
    [InlineData("a.VDefault <= 'DF43'")]
    [InlineData("a.VDefault > 'DF43'")]
    [InlineData("a.VDefault >= 'DF43'")]
    [InlineData("a.VDefault BETWEEN 'A' AND 'Zz99'")]
    [InlineData("a.VDefault >= 'A' AND a.VDefault < 'Zz99'")]
    [InlineData("a.VDefault > 'A' AND a.VDefault <= 'Zz99'")]
    [InlineData("a.VDefault BETWEEN 'Dd' AND 'Df'")]
    [InlineData("a.VDefault >= 'Dd' AND a.VDefault < 'Df'")]
    [InlineData("a.VDefault > 'Dd' AND a.VDefault <= 'Df'")]
    [InlineData("a.VDefault BETWEEN 'dc47' AND 'Df43'")]
    [InlineData("a.VDefault >= 'dc47' AND a.VDefault < 'Df43'")]
    [InlineData("a.VDefault > 'dc47' AND a.VDefault <= 'Df43'")]
    [InlineData("a.VDefault BETWEEN 'Dd5' AND 'Dd9'")]
    [InlineData("a.VDefault >= 'Dd5' AND a.VDefault < 'Dd9'")]
    [InlineData("a.VDefault > 'Dd5' AND a.VDefault <= 'Dd9'")]
    [InlineData("a.VDefault BETWEEN 'b' AND 'q'")]
    [InlineData("a.VDefault >= 'b' AND a.VDefault < 'q'")]
    [InlineData("a.VDefault > 'b' AND a.VDefault <= 'q'")]
    [InlineData("a.VDefault BETWEEN 'a' AND 'c'")]
    [InlineData("a.VDefault >= 'a' AND a.VDefault < 'c'")]
    [InlineData("a.VDefault > 'a' AND a.VDefault <= 'c'")]
    [InlineData("a.VDefault BETWEEN 'Ee' AND 'Ev'")]
    [InlineData("a.VDefault >= 'Ee' AND a.VDefault < 'Ev'")]
    [InlineData("a.VDefault > 'Ee' AND a.VDefault <= 'Ev'")]
    [InlineData("a.VDefault LIKE 'Dd%'")]
    [InlineData("a.VDefault LIKE 'D_1%'")]
    [InlineData("a.VDefault LIKE '%d1%'")]
    public async Task SqlSortOrderRangeEstimateMatchesServer(string predicate)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.SA a WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog));
        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }

    [Theory]
    [InlineData("a.VBin2 < 'Dd'")]
    [InlineData("a.VBin2 <= 'Dd'")]
    [InlineData("a.VBin2 > 'Dd'")]
    [InlineData("a.VBin2 >= 'Dd'")]
    [InlineData("a.VBin2 = 'Dd12'")]
    [InlineData("a.VBin2 <> 'Dd12'")]
    [InlineData("a.VBin2 < 'dd50'")]
    [InlineData("a.VBin2 > 'dd50'")]
    [InlineData("a.VBin2 < 'Ee12abcdefghi'")]
    [InlineData("a.VBin2 >= 'Ee12abcdefghijklmno'")]
    [InlineData("a.VBin2 < 'b'")]
    [InlineData("a.VBin2 > 'q'")]
    [InlineData("a.VBin2 < 'M0'")]
    [InlineData("a.VBin2 > 'DF43'")]
    [InlineData("a.VBin2 >= 'dc47'")]
    [InlineData("a.VBin2 > 'Dd' AND a.VBin2 < 'Gg'")]
    [InlineData("a.VBin2 >= 'A' AND a.VBin2 < 'Zz99'")]
    [InlineData("a.VBin2 BETWEEN 'Dd5' AND 'Dd9'")]
    [InlineData("a.VBin2 BETWEEN 'a' AND 'c'")]
    [InlineData("a.VBin2 BETWEEN 'Ee' AND 'Ev'")]
    [InlineData("a.VBin2 < 'Cc' OR a.VBin2 > 'Rr'")]
    [InlineData("a.VBin2 > 'Zz99'")]
    [InlineData("a.VBin < 'Dd'")]
    [InlineData("a.VBin <= 'Dd'")]
    [InlineData("a.VBin > 'Dd'")]
    [InlineData("a.VBin >= 'Dd'")]
    [InlineData("a.VBin = 'Dd12'")]
    [InlineData("a.VBin <> 'Dd12'")]
    [InlineData("a.VBin < 'dd50'")]
    [InlineData("a.VBin > 'dd50'")]
    [InlineData("a.VBin < 'Ee12abcdefghi'")]
    [InlineData("a.VBin >= 'Ee12abcdefghijklmno'")]
    [InlineData("a.VBin < 'b'")]
    [InlineData("a.VBin > 'q'")]
    [InlineData("a.VBin < 'M0'")]
    [InlineData("a.VBin > 'DF43'")]
    [InlineData("a.VBin >= 'dc47'")]
    [InlineData("a.VBin > 'Dd' AND a.VBin < 'Gg'")]
    [InlineData("a.VBin >= 'A' AND a.VBin < 'Zz99'")]
    [InlineData("a.VBin BETWEEN 'Dd5' AND 'Dd9'")]
    [InlineData("a.VBin BETWEEN 'a' AND 'c'")]
    [InlineData("a.VBin BETWEEN 'Ee' AND 'Ev'")]
    [InlineData("a.VBin < 'Cc' OR a.VBin > 'Rr'")]
    [InlineData("a.VBin > 'Zz99'")]
    [InlineData("a.VSqlCs < 'Dd'")]
    [InlineData("a.VSqlCs <= 'Dd'")]
    [InlineData("a.VSqlCs > 'Dd'")]
    [InlineData("a.VSqlCs >= 'Dd'")]
    [InlineData("a.VSqlCs = 'Dd12'")]
    [InlineData("a.VSqlCs <> 'Dd12'")]
    [InlineData("a.VSqlCs < 'dd50'")]
    [InlineData("a.VSqlCs > 'dd50'")]
    [InlineData("a.VSqlCs < 'Ee12abcdefghi'")]
    [InlineData("a.VSqlCs >= 'Ee12abcdefghijklmno'")]
    [InlineData("a.VSqlCs < 'b'")]
    [InlineData("a.VSqlCs > 'q'")]
    [InlineData("a.VSqlCs < 'M0'")]
    [InlineData("a.VSqlCs > 'DF43'")]
    [InlineData("a.VSqlCs >= 'dc47'")]
    [InlineData("a.VSqlCs > 'Dd' AND a.VSqlCs < 'Gg'")]
    [InlineData("a.VSqlCs >= 'A' AND a.VSqlCs < 'Zz99'")]
    [InlineData("a.VSqlCs BETWEEN 'Dd5' AND 'Dd9'")]
    [InlineData("a.VSqlCs BETWEEN 'a' AND 'c'")]
    [InlineData("a.VSqlCs BETWEEN 'Ee' AND 'Ev'")]
    [InlineData("a.VSqlCs < 'Cc' OR a.VSqlCs > 'Rr'")]
    public async Task BinaryOrderRangeEstimateMatchesServer(string predicate)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.SA a WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog));
        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }

    [Theory]
    [InlineData("a.VDefault < 'A'")]
    [InlineData("a.VBin2 < 'A'")]
    [InlineData("a.VBin < 'A'")]
    [InlineData("a.VSqlCs > 'Zz99'")]
    [InlineData("a.VDefault <= '0'")]
    [InlineData("a.VDefault > 'Zz99'")]
    [InlineData("a.VDefault >= 'zzzzzzzzzzzzzzzz'")]
    [InlineData("a.VDefault = 'Ee12abcdefghi'")]
    [InlineData("a.VDefault <> 'Ee12abcdefghi'")]
    [InlineData("a.VWinCs > 'Dd' AND a.VWinCs < 'Gg'")]
    [InlineData("a.VWinCi > 'Dd' AND a.VWinCi < 'Gg'")]
    [InlineData("a.VWinCs < 'Cc' OR a.VWinCs > 'Rr'")]
    [InlineData("a.CWinCi < 'Dd'")]
    [InlineData("a.NDefault >= 'Dd'")]
    [InlineData("a.VTurkish BETWEEN 'D' AND 'F'")]
    public async Task UnmodelledStringRangeShapesAreDeclined(string predicate)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.SA a WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        Assert.True(server > 0.0);
        Assert.Throws<InvalidOperationException>(() => JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog)));
    }
}
