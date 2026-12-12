using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class BuiltinReturnTypeOracleTests : OracleTestFixture
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    private const string ViewDdl = """
        CREATE VIEW dbo.vw_Builtins AS
        SELECT LEN(s.VMax) AS LenVarcharMax,
               LEN(s.V8000) AS LenVarchar,
               LEN(s.NMax) AS LenNvarcharMax,
               DATALENGTH(s.BMax) AS DataLengthVarbinaryMax,
               DATALENGTH(s.T) AS DataLengthText,
               DATALENGTH(s.V8000) AS DataLengthVarchar,
               CHARINDEX('a', s.VMax) AS CharIndexInMax,
               CHARINDEX(s.VMax, 'abc') AS CharIndexOfMax,
               CHARINDEX('a', s.T) AS CharIndexInText,
               PATINDEX('%a%', s.NMax) AS PatIndexInMax,
               PATINDEX(s.NMax, N'abc') AS PatIndexOfMax,
               SYSDATETIME() AS NowDateTime2,
               SYSDATETIMEOFFSET() AS NowOffset,
               CURRENT_TIMESTAMP AS NowTimestamp,
               CURRENT_USER AS WhoCurrent,
               SYSTEM_USER AS WhoSystem,
               SCOPE_IDENTITY() AS LastIdentity,
               OBJECT_NAME(1) AS ObjName
        FROM dbo.Src AS s;
        """;

    protected override string Ddl => $"""
        CREATE TABLE dbo.Src (VMax VARCHAR(MAX) NULL, V8000 VARCHAR(8000) NULL, NMax NVARCHAR(MAX) NULL, BMax VARBINARY(MAX) NULL, T TEXT NULL);
        GO
        {ViewDdl}
        """;

    private static readonly IReadOnlySet<string> DefaultConstraintOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "NEWSEQUENTIALID" };

    private static readonly Dictionary<string, string> FixedInvocations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GETDATE"] = "GETDATE()", ["GETUTCDATE"] = "GETUTCDATE()", ["SYSDATETIME"] = "SYSDATETIME()", ["SYSUTCDATETIME"] = "SYSUTCDATETIME()",
        ["SYSDATETIMEOFFSET"] = "SYSDATETIMEOFFSET()", ["NEWID"] = "NEWID()", ["TEXTPTR"] = "TEXTPTR(s.T)",
        ["ISNUMERIC"] = "ISNUMERIC('1')", ["ISDATE"] = "ISDATE('x')", ["ASCII"] = "ASCII('a')",
        ["DATEDIFF"] = "DATEDIFF(day, 0, 1)", ["DATEDIFF_BIG"] = "DATEDIFF_BIG(day, 0, 1)", ["DATEPART"] = "DATEPART(day, 0)",
        ["DAY"] = "DAY(0)", ["MONTH"] = "MONTH(0)", ["YEAR"] = "YEAR(0)", ["OBJECT_ID"] = "OBJECT_ID('x')", ["OBJECTPROPERTY"] = "OBJECTPROPERTY(1, 'IsTable')",
        ["ROW_NUMBER"] = "ROW_NUMBER() OVER (ORDER BY (SELECT 1))", ["RANK"] = "RANK() OVER (ORDER BY (SELECT 1))",
        ["DENSE_RANK"] = "DENSE_RANK() OVER (ORDER BY (SELECT 1))", ["NTILE"] = "NTILE(2) OVER (ORDER BY (SELECT 1))",
        ["COUNT"] = "COUNT(*)", ["COUNT_BIG"] = "COUNT_BIG(*)",
        ["APPROX_COUNT_DISTINCT"] = "APPROX_COUNT_DISTINCT(1)", ["APPROX_PERCENTILE_CONT"] = "APPROX_PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY LEN(s.V8000))",
        ["SUSER_SNAME"] = "SUSER_SNAME()", ["SUSER_NAME"] = "SUSER_NAME()", ["USER_NAME"] = "USER_NAME()", ["APP_NAME"] = "APP_NAME()",
        ["DB_NAME"] = "DB_NAME()", ["HOST_NAME"] = "HOST_NAME()", ["ORIGINAL_LOGIN"] = "ORIGINAL_LOGIN()",
        ["ERROR_NUMBER"] = "ERROR_NUMBER()", ["ERROR_SEVERITY"] = "ERROR_SEVERITY()", ["ERROR_STATE"] = "ERROR_STATE()", ["ERROR_LINE"] = "ERROR_LINE()",
        ["ERROR_PROCEDURE"] = "ERROR_PROCEDURE()", ["ERROR_MESSAGE"] = "ERROR_MESSAGE()",
        ["UNICODE"] = "UNICODE(N'a')", ["CHAR"] = "CHAR(65)", ["NCHAR"] = "NCHAR(65)", ["SPACE"] = "SPACE(3)", ["QUOTENAME"] = "QUOTENAME(N'a')",
        ["SOUNDEX"] = "SOUNDEX('a')", ["DIFFERENCE"] = "DIFFERENCE('a', 'b')", ["ISJSON"] = "ISJSON('{}')",
        ["DB_ID"] = "DB_ID()", ["SCHEMA_ID"] = "SCHEMA_ID()", ["TYPE_ID"] = "TYPE_ID('int')", ["USER_ID"] = "USER_ID()", ["SUSER_ID"] = "SUSER_ID()",
        ["COL_LENGTH"] = "COL_LENGTH('a', 'b')", ["COLUMNPROPERTY"] = "COLUMNPROPERTY(1, 'a', 'IsIdentity')", ["INDEXPROPERTY"] = "INDEXPROPERTY(1, 'a', 'IsClustered')",
        ["FILE_ID"] = "FILE_ID('a')", ["FILE_IDEX"] = "FILE_IDEX('a')", ["FILEGROUP_ID"] = "FILEGROUP_ID('a')", ["XACT_STATE"] = "XACT_STATE()",
        ["SCOPE_IDENTITY"] = "SCOPE_IDENTITY()", ["IDENT_CURRENT"] = "IDENT_CURRENT('a')", ["IDENT_INCR"] = "IDENT_INCR('a')", ["IDENT_SEED"] = "IDENT_SEED('a')",
        ["ROWCOUNT_BIG"] = "ROWCOUNT_BIG()", ["OBJECT_NAME"] = "OBJECT_NAME(1)", ["OBJECT_SCHEMA_NAME"] = "OBJECT_SCHEMA_NAME(1)", ["SCHEMA_NAME"] = "SCHEMA_NAME()",
        ["TYPE_NAME"] = "TYPE_NAME(1)", ["COL_NAME"] = "COL_NAME(1, 1)", ["FILE_NAME"] = "FILE_NAME(1)", ["FILEGROUP_NAME"] = "FILEGROUP_NAME(1)",
        ["INDEX_COL"] = "INDEX_COL('a', 1, 1)", ["PROGRAM_NAME"] = "PROGRAM_NAME()", ["DATENAME"] = "DATENAME(month, 0)", ["EOMONTH"] = "EOMONTH(SYSDATETIME())",
        ["DATEFROMPARTS"] = "DATEFROMPARTS(1, 2, 3)", ["DATETIMEFROMPARTS"] = "DATETIMEFROMPARTS(1, 2, 3, 4, 5, 6, 7)",
        ["SMALLDATETIMEFROMPARTS"] = "SMALLDATETIMEFROMPARTS(2000, 2, 3, 4, 5)", ["CURRENT_TIMEZONE"] = "CURRENT_TIMEZONE()", ["CURRENT_TIMEZONE_ID"] = "CURRENT_TIMEZONE_ID()",
        ["JSON_VALUE"] = "JSON_VALUE('{}', '$.a')", ["STRING_ESCAPE"] = "STRING_ESCAPE('a', 'json')",
        ["HASHBYTES"] = "HASHBYTES('SHA2_256', 'a')", ["CHECKSUM"] = "CHECKSUM(1)", ["BINARY_CHECKSUM"] = "BINARY_CHECKSUM(1)",
        ["PI"] = "PI()", ["RAND"] = "RAND()", ["SQRT"] = "SQRT(4)", ["SQUARE"] = "SQUARE(4)", ["EXP"] = "EXP(1)", ["LOG"] = "LOG(2)", ["LOG10"] = "LOG10(2)",
        ["SIN"] = "SIN(1)", ["COS"] = "COS(1)", ["TAN"] = "TAN(1)", ["COT"] = "COT(1)", ["ASIN"] = "ASIN(1)", ["ACOS"] = "ACOS(1)", ["ATAN"] = "ATAN(1)", ["ATN2"] = "ATN2(1, 2)",
        ["CONTEXT_INFO"] = "CONTEXT_INFO()", ["SESSION_CONTEXT"] = "SESSION_CONTEXT(N'a')", ["SERVERPROPERTY"] = "SERVERPROPERTY('a')",
        ["CONNECTIONPROPERTY"] = "CONNECTIONPROPERTY('net_transport')", ["DATABASEPROPERTYEX"] = "DATABASEPROPERTYEX('a', 'b')",
        ["HAS_PERMS_BY_NAME"] = "HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE')", ["IS_MEMBER"] = "IS_MEMBER('a')", ["IS_ROLEMEMBER"] = "IS_ROLEMEMBER('a')",
        ["IS_SRVROLEMEMBER"] = "IS_SRVROLEMEMBER('a')", ["SUSER_SID"] = "SUSER_SID()", ["ORIGINAL_DB_NAME"] = "ORIGINAL_DB_NAME()", ["HOST_ID"] = "HOST_ID()",
        ["FORMATMESSAGE"] = "FORMATMESSAGE('a %s', 'b')", ["COMPRESS"] = "COMPRESS('a')", ["DECOMPRESS"] = "DECOMPRESS(0x00)",
        ["CURRENT_REQUEST_ID"] = "CURRENT_REQUEST_ID()", ["CURRENT_TRANSACTION_ID"] = "CURRENT_TRANSACTION_ID()", ["TRIGGER_NESTLEVEL"] = "TRIGGER_NESTLEVEL()",
        ["GETANSINULL"] = "GETANSINULL()", ["OBJECTPROPERTYEX"] = "OBJECTPROPERTYEX(1, 'a')", ["SQL_VARIANT_PROPERTY"] = "SQL_VARIANT_PROPERTY(1, 'BaseType')",
        ["COLLATIONPROPERTY"] = "COLLATIONPROPERTY('a', 'b')", ["TYPEPROPERTY"] = "TYPEPROPERTY('int', 'Precision')", ["STATS_DATE"] = "STATS_DATE(1, 1)",
        ["APPLOCK_MODE"] = "APPLOCK_MODE('public', 'a', 'Transaction')", ["APPLOCK_TEST"] = "APPLOCK_TEST('public', 'a', 'Shared', 'Transaction')",
        ["MIN_ACTIVE_ROWVERSION"] = "MIN_ACTIVE_ROWVERSION()", ["REGEXP_COUNT"] = "REGEXP_COUNT('a', 'a')", ["REGEXP_INSTR"] = "REGEXP_INSTR('a', 'a')",
        ["BIT_COUNT"] = "BIT_COUNT(1)", ["GET_BIT"] = "GET_BIT(1, 0)", ["CURSOR_STATUS"] = "CURSOR_STATUS('local', 'c')", ["DATABASE_PRINCIPAL_ID"] = "DATABASE_PRINCIPAL_ID('dbo')",
    };

    private static readonly Dictionary<string, string> GlobalVariableInvocations = BuiltinFunctionTypeResolver.GlobalVariableNames
        .ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<ParameterlessCallType, string> ParameterlessInvocations = new()
    {
        [ParameterlessCallType.CurrentTimestamp] = "CURRENT_TIMESTAMP",
        [ParameterlessCallType.CurrentDate] = "CURRENT_DATE",
        [ParameterlessCallType.CurrentUser] = "CURRENT_USER",
        [ParameterlessCallType.SessionUser] = "SESSION_USER",
        [ParameterlessCallType.SystemUser] = "SYSTEM_USER",
        [ParameterlessCallType.User] = "USER",
    };

    private static async Task<string?> EngineTypeAsync(SqlConnection connection, string expression)
    {
        await using var command = new SqlCommand(
            "SELECT system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);", connection);
        command.Parameters.AddWithValue("@sql", $"SELECT {expression} AS X FROM dbo.Src AS s");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), expression);
        var typeName = reader.GetString(0).Split('(')[0];
        return LiveTypeMapper.BuildType(typeName, reader.GetInt16(1), reader.GetByte(2), reader.GetByte(3), collationName: null)?.ToString();
    }

    private static string? Ours(SqlType? type) => type switch
    {
        null => null,
        { LengthKnown: false } => type.Category.ToString(),
        _ => (type with { Collation = null }).ToString(),
    };

    private static string? EngineComparable(string? engine, SqlType? ours) =>
        ours is { LengthKnown: false } && engine is not null ? engine.Split('(')[0] : engine;

    [Fact]
    public void InvocationTable_ListsOnlyNamesTheResolverStillTypes_AndEveryParameterlessCallIsTyped()
    {
        var stale = FixedInvocations.Keys.Except(BuiltinFunctionTypeResolver.FixedReturnTypeFunctionNames, StringComparer.OrdinalIgnoreCase).ToList();

        Assert.Empty(stale);
        Assert.Equal(Enum.GetValues<ParameterlessCallType>().Order(), BuiltinFunctionTypeResolver.TypedParameterlessCalls.Order());
    }

    [Fact]
    public async Task EveryFixedReturnTypeGlobalVariableAndParameterlessCall_MatchesTheEngine()
    {
        await using var connection = await OpenConnectionAsync();
        var mismatches = new List<string>();

        async Task Compare(string label, string invocation, SqlType? ours)
        {
            var engine = await EngineTypeAsync(connection, invocation);
            if (EngineComparable(engine, ours) != Ours(ours))
            {
                mismatches.Add($"{label}: engine {engine}, ours {Ours(ours)}");
            }
        }

        foreach (var (name, invocation) in FixedInvocations)
        {
            await Compare(name, invocation, BuiltinFunctionTypeResolver.ResolveFixedReturnType(name));
        }

        foreach (var (name, invocation) in GlobalVariableInvocations)
        {
            await Compare(name, invocation, BuiltinFunctionTypeResolver.ResolveGlobalVariable(name));
        }

        foreach (var (callType, invocation) in ParameterlessInvocations)
        {
            await Compare(callType.ToString(), invocation, BuiltinFunctionTypeResolver.ResolveParameterlessCall(callType));
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task BuiltinViewColumns_StaticLineageTypesMatchTheEngineBoundViewColumns()
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var view = LineageResolver.Resolve(catalog, [SqlScriptParser.ParseText("view.sql", ViewDdl)]).Find("dbo.vw_Builtins")!;

        await using var connection = await OpenConnectionAsync();
        await using var command = new SqlCommand("""
            SELECT c.name, TYPE_NAME(c.user_type_id), c.max_length, c.precision, c.scale
            FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.vw_Builtins') ORDER BY c.column_id;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var mismatches = new List<string>();
        var compared = 0;
        while (await reader.ReadAsync())
        {
            var name = reader.GetString(0);
            var engine = LiveTypeMapper.BuildType(reader.GetString(1), reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            var ours = Ours(ColumnProvenanceAnalysis.TryGetScalarType(view.FindColumn(name)!.Provenance));
            if (engine != ours)
            {
                mismatches.Add($"{name}: engine {engine}, ours {ours}");
            }

            compared++;
        }

        Assert.Equal(18, compared);
        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task CollationAwareStringSliceAndCaseMapping_MatchesEngineDescribeResult()
    {
        var cases = new (string Name, string Expr, string ArgCol, SqlType ArgType)[]
        {
            ("LeftSc", "LEFT(c.NSc, 5)", "NSc", new SqlType(SqlTypeCategory.NVarChar, Length: 100, Collation: new Collation("Latin1_General_100_CI_AS_SC"))),
            ("LeftVss", "LEFT(c.NVss, 5)", "NVss", new SqlType(SqlTypeCategory.NVarChar, Length: 100, Collation: new Collation("Japanese_Bushu_Kakusu_140_CI_AI_VSS"))),
            ("RightUtf8", "RIGHT(c.VUtf8, 5)", "VUtf8", new SqlType(SqlTypeCategory.VarChar, Length: 100, Collation: new Collation("Latin1_General_100_CI_AS_SC_UTF8"))),
            ("SubstrDbcs", "SUBSTRING(c.VDbcs, 1, 5)", "VDbcs", new SqlType(SqlTypeCategory.VarChar, Length: 100, Collation: new Collation("Japanese_CI_AS"))),
            ("LeftZero", "LEFT(c.VSbcs, 0)", "VSbcs", new SqlType(SqlTypeCategory.VarChar, Length: 100, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"))),
            ("UpperDbcs", "UPPER(c.VDbcs500)", "VDbcs500", new SqlType(SqlTypeCategory.VarChar, Length: 500, Collation: new Collation("Japanese_CI_AS"))),
            ("LowerUtf8", "LOWER(c.VUtf8500)", "VUtf8500", new SqlType(SqlTypeCategory.VarChar, Length: 500, Collation: new Collation("Latin1_General_100_CI_AS_SC_UTF8"))),
        };

        var tableCols = string.Join(", ", cases.Select(c =>
            $"{c.ArgCol} {(c.ArgType.IsUnicodeString ? "NVARCHAR" : "VARCHAR")}({c.ArgType.Length}) COLLATE {c.ArgType.Collation!.Name} NULL"));
        var selectCols = string.Join(", ", cases.Select(c => $"{c.Expr} AS {c.Name}"));

        await using var connection = await OpenConnectionAsync();
        await using (var createCmd = new SqlCommand($"CREATE TABLE dbo.CollationSliceSrc ({tableCols});", connection))
        {
            await createCmd.ExecuteNonQueryAsync();
        }

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
            connection);
        describeCmd.Parameters.AddWithValue("@sql", $"SELECT {selectCols} FROM dbo.CollationSliceSrc AS c");

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var mismatches = new List<string>();
        foreach (var c in cases)
        {
            var parser = new TSql170Parser(initialQuotedIdentifiers: true);
            var fragment = parser.Parse(new StringReader($"SELECT {c.Expr};"), out var errors);
            Assert.Empty(errors);
            var select = (SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0];
            var expr = ((SelectScalarExpression)((QuerySpecification)select.QueryExpression).SelectElements[0]).Expression;
            var ours = Ours(ExpressionTypeInferencer.Resolve(expr, e => e is ColumnReferenceExpression ? c.ArgType : null, typeAliases: null));
            if (engineByName[c.Name] != ours)
            {
                mismatches.Add($"{c.Name}: engine {engineByName[c.Name]}, ours {ours}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task JsonValueSoundexCollationConcatLobAndOversizedBinaryLiteral_MatchEngine()
    {
        await using var connection = await OpenConnectionAsync();
        await using (var createCmd = new SqlCommand(
            "CREATE TABLE dbo.DerivedMiscSrc (V VARCHAR(100) COLLATE Latin1_General_100_CS_AS NULL, T TEXT NULL);",
            connection))
        {
            await createCmd.ExecuteNonQueryAsync();
        }

        var bigHex = "0x" + string.Concat(Enumerable.Repeat("41", 8001));
        var query = $"""
            SELECT JSON_VALUE(s.V, N'$.a') AS Jv,
                   SOUNDEX(s.V) AS Sx,
                   CONCAT(s.T, 'b') AS ConcatText,
                   {bigHex} AS BigBin
            FROM dbo.DerivedMiscSrc AS s
            """;

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale, collation_name FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
            connection);
        describeCmd.Parameters.AddWithValue("@sql", query);

        var engineByName = new Dictionary<string, (string? Type, string? Collation)>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                var type = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
                var coll = reader.IsDBNull(5) ? null : reader.GetString(5);
                engineByName[name] = (type, coll);
            }
        }

        var types = new Dictionary<string, SqlType?>
        {
            ["V"] = new SqlType(SqlTypeCategory.VarChar, Length: 100, Collation: new Collation("Latin1_General_100_CS_AS")),
            ["T"] = new SqlType(SqlTypeCategory.Text, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")),
        };
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(query), out var errors);
        Assert.Empty(errors);
        var spec = (QuerySpecification)((SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0]).QueryExpression;
        foreach (SelectScalarExpression elem in spec.SelectElements)
        {
            var alias = elem.ColumnName!.Value;
            var resolved = ExpressionTypeInferencer.Resolve(
                elem.Expression,
                e => e is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { } col] } ? types.GetValueOrDefault(col.Value) : null,
                typeAliases: null);
            var (engineType, engineCollation) = engineByName[alias];
            Assert.Equal(engineType, Ours(resolved));
            if (engineCollation is not null)
            {
                Assert.Equal(engineCollation, resolved?.Collation?.Name);
            }
        }
    }

    [Fact]
    public async Task OdbcScalarSpatialMethodAndScalarCatalogBuiltins_MatchEngine()
    {
        await using var connection = await OpenConnectionAsync();
        await using (var createCmd = new SqlCommand(
            """
            CREATE TABLE dbo.ExtendedBuiltinsSrc (
                C CHAR(10) NULL,
                NC NCHAR(10) NULL,
                DecVal DECIMAL(5,1) NULL,
                Geom GEOMETRY NULL,
                Geog GEOGRAPHY NULL
            );
            """,
            connection))
        {
            await createCmd.ExecuteNonQueryAsync();
        }

        const string query = """
            SELECT { fn ACOS(1) } AS OdbcAcos,
                   { fn ASIN(0.5) } AS OdbcAsin,
                   { fn ATAN(1) } AS OdbcAtan,
                   { fn ATAN2(1, 2) } AS OdbcAtan2,
                   { fn COS(1) } AS OdbcCos,
                   { fn COT(1) } AS OdbcCot,
                   { fn TAN(1) } AS OdbcTan,
                   { fn ABS(-1) } AS OdbcAbs,
                   { fn CEILING(1.5) } AS OdbcCeiling,
                   { fn FLOOR(1.5) } AS OdbcFloor,
                   { fn POWER(2, 3) } AS OdbcPower,
                   { fn ROUND(1.5, 0) } AS OdbcRound,
                   { fn SIGN(-5) } AS OdbcSign,
                   { fn LOG10(10) } AS OdbcLog10,
                   { fn DEGREES(45) } AS OdbcDegrees,
                   { fn RADIANS(45) } AS OdbcRadians,
                   { fn MOD(10, 3) } AS OdbcModInt,
                   { fn MOD(s.DecVal, 3) } AS OdbcModDec,
                   { fn ROWCOUNT_BIG() } AS OdbcRowcountBig,
                   { fn UCASE(s.C) } AS OdbcUcaseChar,
                   { fn LCASE(s.NC) } AS OdbcLcaseNChar,
                   { fn LTRIM(s.C) } AS OdbcLtrimChar,
                   { fn RTRIM(s.C) } AS OdbcRtrimChar,
                   { fn CONVERT(123, SQL_VARCHAR) } AS OdbcConvertVarchar,
                   s.Geom.STArea() AS GeomArea,
                   s.Geom.STBuffer(1) AS GeomBuffer,
                   s.Geom.STAsText() AS GeomAsText,
                   s.Geom.STAsBinary() AS GeomAsBinary,
                   s.Geom.AsGml() AS GeomAsGml,
                   s.Geom.IsValidDetailed() AS GeomIsValidDet,
                   s.Geom.STDimension() AS GeomDim,
                   s.Geog.STIntersects(s.Geog) AS GeogIntersects,
                   s.Geog.MakeValid() AS GeogMakeValid,
                   s.Geog.STDimension() AS GeogDim,
                   GetPathLocator(N'\\a\b\c') AS PathLoc,
                   COLLATIONPROPERTYFROMID(1, 'CodePage') AS CollPropId
            FROM dbo.ExtendedBuiltinsSrc AS s
            """;

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
            connection);
        describeCmd.Parameters.AddWithValue("@sql", query);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var types = new Dictionary<string, SqlType?>
        {
            ["C"] = new SqlType(SqlTypeCategory.Char, Length: 10),
            ["NC"] = new SqlType(SqlTypeCategory.NChar, Length: 10),
            ["DecVal"] = new SqlType(SqlTypeCategory.Decimal, Precision: 5, Scale: 1),
            ["Geom"] = new SqlType(SqlTypeCategory.Geometry),
            ["Geog"] = new SqlType(SqlTypeCategory.Geography),
        };
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(query), out var errors);
        Assert.Empty(errors);
        var spec = (QuerySpecification)((SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0]).QueryExpression;
        var mismatches = new List<string>();
        foreach (SelectScalarExpression elem in spec.SelectElements)
        {
            var alias = elem.ColumnName!.Value;
            var resolved = ExpressionTypeInferencer.Resolve(
                elem.Expression,
                e => e is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { } col] } ? types.GetValueOrDefault(col.Value) : null,
                typeAliases: null);
            var ours = Ours(resolved);
            if (engineByName[alias] != ours)
            {
                mismatches.Add($"{alias}: engine {engineByName[alias]}, ours {ours}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task Sql2025BuiltinTvfs_MatchEngine()
    {
        const string tvfScript = """
            CREATE TABLE dbo.TvfSrc (V VARCHAR(20) NULL, C CHAR(10) NULL, NV NVARCHAR(20) NULL, B VARBINARY(16) NULL);
            GO
            CREATE VIEW dbo.vw_Sql2025Tvfs AS
            SELECT rm.match_id AS RmId,
                   rm.start_position AS RmStart,
                   rm.end_position AS RmEnd,
                   rm.match_value AS RmVal,
                   rm.substring_matches AS RmSub,
                   rmc.match_value AS RmcVal,
                   rs.value AS RsVal,
                   rs.ordinal AS RsOrd,
                   rsc.value AS RscVal,
                   ui.value AS UnpackVal
            FROM dbo.TvfSrc AS s
            CROSS APPLY REGEXP_MATCHES(s.V, 'a') AS rm
            CROSS APPLY REGEXP_MATCHES(s.C, 'a') AS rmc
            CROSS APPLY REGEXP_SPLIT_TO_TABLE(s.NV, N',') AS rs
            CROSS APPLY REGEXP_SPLIT_TO_TABLE(s.C, ',') AS rsc
            CROSS APPLY UNPACK_INT(s.B) AS ui;
            """;

        await using var connection = await OpenConnectionAsync();
        await using (var compatCmd = new SqlCommand("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;", connection))
        {
            await compatCmd.ExecuteNonQueryAsync();
        }
        foreach (var batch in tvfScript.Split(["\r\nGO\r\n", "\nGO\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            await using var cmd = new SqlCommand(batch, connection);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(N'SELECT * FROM dbo.vw_Sql2025Tvfs', NULL, 0);",
            connection);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var parsed = SqlScriptParser.ParseText("tvfs.sql", tvfScript);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var lineage = LineageResolver.Resolve(CatalogBuilder.Build([parsed]), [parsed]);
        var relation = lineage.Find("dbo.vw_Sql2025Tvfs");
        Assert.NotNull(relation);

        var mismatches = new List<string>();
        foreach (var (name, engineType) in engineByName)
        {
            var col = relation.FindColumn(name);
            var actual = col is null ? "missing" : Ours(ColumnProvenanceAnalysis.TryGetScalarType(col.Provenance));
            if (engineType != actual)
            {
                mismatches.Add($"{name}: engine {engineType}, ours {actual}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task SpatialProperties_MatchEngine()
    {
        const string propScript = """
            CREATE TABLE dbo.SpatialPropSrc (Geom GEOMETRY NULL, Geog GEOGRAPHY NULL);
            GO
            CREATE VIEW dbo.vw_SpatialProps AS
            SELECT s.Geom.STSrid AS GeomSrid,
                   s.Geog.Lat AS GeogLat,
                   s.Geog.Long AS GeogLong,
                   s.Geog.STSrid AS GeogSrid
            FROM dbo.SpatialPropSrc AS s;
            """;

        await using var connection = await OpenConnectionAsync();
        foreach (var batch in propScript.Split(["\r\nGO\r\n", "\nGO\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            await using var cmd = new SqlCommand(batch, connection);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(N'SELECT * FROM dbo.vw_SpatialProps', NULL, 0);",
            connection);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var parsed = SqlScriptParser.ParseText("spatialprops.sql", propScript);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var lineage = LineageResolver.Resolve(CatalogBuilder.Build([parsed]), [parsed]);
        var relation = lineage.Find("dbo.vw_SpatialProps");
        Assert.NotNull(relation);

        var mismatches = new List<string>();
        foreach (var (name, engineType) in engineByName)
        {
            var col = relation.FindColumn(name);
            var actual = col is null ? "missing" : Ours(ColumnProvenanceAnalysis.TryGetScalarType(col.Provenance));
            if (engineType != actual)
            {
                mismatches.Add($"{name}: engine {engineType}, ours {actual}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task ChangeTableChangesAndVersion_MatchEngine()
    {
        const string ctSetup = """
            ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 2 DAYS, AUTO_CLEANUP = ON);
            GO
            CREATE TABLE dbo.CtSrc (Id INT NOT NULL PRIMARY KEY, Name NVARCHAR(20) NULL);
            GO
            ALTER TABLE dbo.CtSrc ENABLE CHANGE_TRACKING;
            GO
            CREATE VIEW dbo.vw_ChangeTable AS
            SELECT c.SYS_CHANGE_VERSION AS ChgVer,
                   c.SYS_CHANGE_CREATION_VERSION AS ChgCreateVer,
                   c.SYS_CHANGE_OPERATION AS ChgOp,
                   c.SYS_CHANGE_COLUMNS AS ChgCols,
                   c.SYS_CHANGE_CONTEXT AS ChgCtx,
                   c.Id AS ChgId,
                   v.SYS_CHANGE_VERSION AS VerVer,
                   v.SYS_CHANGE_CONTEXT AS VerCtx
            FROM CHANGETABLE(CHANGES dbo.CtSrc, 0) AS c
            CROSS APPLY CHANGETABLE(VERSION dbo.CtSrc, (Id), (1)) AS v;
            """;

        await using var connection = await OpenConnectionAsync();
        foreach (var batch in ctSetup.Split(["\r\nGO\r\n", "\nGO\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            await using var cmd = new SqlCommand(batch, connection);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(N'SELECT * FROM dbo.vw_ChangeTable', NULL, 0);",
            connection);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var parsed = SqlScriptParser.ParseText("changetable.sql", ctSetup);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var lineage = LineageResolver.Resolve(CatalogBuilder.Build([parsed]), [parsed]);
        var relation = lineage.Find("dbo.vw_ChangeTable");
        Assert.NotNull(relation);

        var mismatches = new List<string>();
        foreach (var (name, engineType) in engineByName)
        {
            var col = relation.FindColumn(name);
            var actual = col is null ? "missing" : Ours(ColumnProvenanceAnalysis.TryGetScalarType(col.Provenance));
            if (engineType != actual)
            {
                mismatches.Add($"{name}: engine {engineType}, ours {actual}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task AiGenerateChunks_MatchEngine()
    {
        const string chunkScript = """
            CREATE TABLE dbo.ChunkSrc (V VARCHAR(20) NULL, C CHAR(10) NULL);
            GO
            CREATE VIEW dbo.vw_AiChunks AS
            SELECT cv.chunk AS ChunkV,
                   cv.chunk_order AS OrderV,
                   cv.chunk_offset AS OffsetV,
                   cv.chunk_length AS LenV,
                   cc.chunk AS ChunkC
            FROM dbo.ChunkSrc AS s
            CROSS APPLY AI_GENERATE_CHUNKS(SOURCE = s.V, CHUNK_TYPE = FIXED, CHUNK_SIZE = 5) AS cv
            CROSS APPLY AI_GENERATE_CHUNKS(SOURCE = s.C, CHUNK_TYPE = FIXED, CHUNK_SIZE = 5) AS cc;
            """;

        await using var connection = await OpenConnectionAsync();
        await using (var compatCmd = new SqlCommand("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;", connection))
        {
            await compatCmd.ExecuteNonQueryAsync();
        }
        foreach (var batch in chunkScript.Split(["\r\nGO\r\n", "\nGO\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            await using var cmd = new SqlCommand(batch, connection);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(N'SELECT * FROM dbo.vw_AiChunks', NULL, 0);",
            connection);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var parsed = SqlScriptParser.ParseText("aichunks.sql", chunkScript);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var lineage = LineageResolver.Resolve(CatalogBuilder.Build([parsed]), [parsed]);
        var relation = lineage.Find("dbo.vw_AiChunks");
        Assert.NotNull(relation);

        var mismatches = new List<string>();
        foreach (var (name, engineType) in engineByName)
        {
            var col = relation.FindColumn(name);
            var actual = col is null ? "missing" : Ours(ColumnProvenanceAnalysis.TryGetScalarType(col.Provenance));
            if (engineType != actual)
            {
                mismatches.Add($"{name}: engine {engineType}, ours {actual}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task InternalCatalogAndOdbcSpatialBuiltins_MatchEngine()
    {
        await using var connection = await OpenConnectionAsync();
        await using (var createCmd = new SqlCommand(
            "CREATE TABLE dbo.OdbcSpatialSrc (Geom GEOMETRY NULL, Geog GEOGRAPHY NULL);",
            connection))
        {
            await createCmd.ExecuteNonQueryAsync();
        }

        const string query = """
            SELECT collationname(1) AS CollName,
                   odbcscale(1, 2) AS OdbcScale,
                   platform() AS PlatformVal,
                   nt_client() AS NtClient,
                   xtypetotds(56, 4) AS XtypeTds,
                   IsFipsAlgorithmModeEnabled() AS FipsMode,
                   showplanxmldecompress(0x01) AS ShowplanDecomp,
                   uncompress(0x01) AS UncompressVal,
                   { fn GeographySTDistance(s.Geog, s.Geog) } AS GeogDist,
                   { fn GeometrySTDistance(s.Geom, s.Geom) } AS GeomDist,
                   { fn GeometrySTBoundary(s.Geom) } AS GeomBound,
                   { fn GeographySTContains(s.Geog, s.Geog) } AS GeogCont,
                   { fn GeometrySTContains(s.Geom, s.Geom) } AS GeomCont,
                   { fn GeographySTIntersects(s.Geog, s.Geog) } AS GeogInter,
                   { fn GeometrySTIntersects(s.Geom, s.Geom) } AS GeomInter,
                   { fn GeographySTWithin(s.Geog, s.Geog) } AS GeogWithin,
                   { fn GeometrySTWithin(s.Geom, s.Geom) } AS GeomWithin,
                   { fn GeographyMakeValid(s.Geog) } AS GeogValid,
                   { fn GeometryMakeValid(s.Geom) } AS GeomValid
            FROM dbo.OdbcSpatialSrc AS s
            """;

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
            connection);
        describeCmd.Parameters.AddWithValue("@sql", query);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var types = new Dictionary<string, SqlType?>
        {
            ["Geom"] = new SqlType(SqlTypeCategory.Geometry),
            ["Geog"] = new SqlType(SqlTypeCategory.Geography),
        };
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(query), out var errors);
        Assert.Empty(errors);
        var spec = (QuerySpecification)((SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0]).QueryExpression;
        var mismatches = new List<string>();
        foreach (SelectScalarExpression elem in spec.SelectElements)
        {
            var alias = elem.ColumnName!.Value;
            var resolved = ExpressionTypeInferencer.Resolve(
                elem.Expression,
                e => e is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { } col] } ? types.GetValueOrDefault(col.Value) : null,
                typeAliases: null);
            var ours = Ours(resolved);
            if (engineByName[alias] != ours)
            {
                mismatches.Add($"{alias}: engine {engineByName[alias]}, ours {ours}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task StringAndBinaryLengthEdgeCases_MatchEngineMetadata()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        const string query = """
            SELECT REPLICATE('abc', 0) AS RepZero,
                   REPLICATE(N'abc', 0) AS NRepZero,
                   REPLICATE('abc', (-1)) AS RepNegParen,
                   STR(1.5, 0) AS StrZero,
                   STR(1.5, -2) AS StrNeg,
                   STR(1.5, LEN(s.V8000)) AS StrDynamic,
                   SPACE(0) AS SpaceZero,
                   SPACE(-3) AS SpaceNeg,
                   SPACE(10) AS SpaceTen,
                   SPACE(LEN(s.V8000)) AS SpaceDynamic,
                   SUBSTRING(CAST(0x0102030405 AS BINARY(5)), 1, 3) AS SubBinConst,
                   SUBSTRING(CAST(0x0102030405 AS VARBINARY(5)), 1, 0) AS SubBinZero,
                   SUBSTRING(CAST(0x0102030405 AS VARBINARY(5)), 1, LEN(s.V8000)) AS SubBinDynamic
            FROM dbo.Src AS s
            """;

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
            connection);
        describeCmd.Parameters.AddWithValue("@sql", query);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var v8000 = new SqlType(SqlTypeCategory.VarChar, Length: 8000);
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(query), out var errors);
        Assert.Empty(errors);
        var spec = (QuerySpecification)((SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0]).QueryExpression;
        var mismatches = new List<string>();
        foreach (SelectScalarExpression elem in spec.SelectElements)
        {
            var alias = elem.ColumnName!.Value;
            var resolved = ExpressionTypeInferencer.Resolve(
                elem.Expression,
                e => e is ColumnReferenceExpression ? v8000 : null,
                typeAliases: null);
            var ours = Ours(resolved);
            if (engineByName[alias] != ours)
            {
                mismatches.Add($"{alias}: engine {engineByName[alias]}, ours {ours}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task TypeDerivationAndScalarTypeBinderParity_MatchEngineMetadata()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        const string query = """
            SELECT CAST('a' AS CHAR(5000)) + CAST('b' AS CHAR(5000)) AS CharAddMax,
                   CAST('a' AS VARCHAR(5000)) + CAST('b' AS VARCHAR(5000)) AS VarcharAddMax,
                   CAST(N'a' AS NCHAR(3000)) + CAST(N'b' AS NCHAR(3000)) AS NcharAddMax,
                   CAST(0x01 AS BINARY(5000)) + CAST(0x02 AS BINARY(5000)) AS BinAddMax,
                   CONCAT(CAST('a' AS VARCHAR(5000)), CAST('b' AS VARCHAR(5000))) AS ConcatVarcharCap,
                   CONCAT(CAST(N'a' AS NVARCHAR(3000)), CAST(N'b' AS NVARCHAR(3000))) AS ConcatNvarcharCap,
                   CONCAT(s.VMax, 'a') AS ConcatWithMax,
                   CAST(1.23 AS DECIMAL(5, 2)) + CAST(1 AS INT) AS DecPlusInt,
                   CAST(1.23 AS DECIMAL(5, 2)) + 3000000000 AS DecPlusBigintLit,
                   CASE WHEN OBJECT_ID('x') IS NULL THEN CAST(1.23 AS DECIMAL(5, 2)) ELSE 3000000000 END AS CaseDecBigintLit,
                   CASE WHEN OBJECT_ID('x') IS NULL THEN CAST(0x01 AS BINARY(4)) ELSE CAST(0x02 AS VARBINARY(10)) END AS CaseBinVarbin,
                   CASE WHEN OBJECT_ID('x') IS NULL THEN CAST('12:00:00' AS TIME(2)) ELSE CAST('12:00:00' AS TIME(5)) END AS CaseTimeScale,
                   CHARINDEX('a', s.VMax) AS CharIndexInMax,
                   CHARINDEX(s.VMax, 'abc') AS CharIndexOfMax,
                   LEFT(CAST('abcdef' AS CHAR(10)), 3) AS LeftCharConst,
                   SUBSTRING(CAST('abcdef' AS CHAR(10)), 1, 3) AS SubCharConst,
                   DATEADD(day, 1, '2020-01-01') AS DateAddStrLit,
                   REPLACE(CAST('abc' AS VARCHAR(10)), 'a', 'b') AS ReplaceVarchar,
                   TRANSLATE(CAST('abc' AS VARCHAR(10)), 'a', 'b') AS TranslateVarchar,
                   STUFF(CAST('abc' AS VARCHAR(10)), 1, 1, 'x') AS StuffVarcharConst,
                   STUFF(CAST('abc' AS VARCHAR(10)), LEN(s.V8000), 1, 'x') AS StuffVarcharNonConst
            FROM dbo.Src AS s
            """;

        await using var describeCmd = new SqlCommand(
            "SELECT name, system_type_name, max_length, precision, scale FROM sys.dm_exec_describe_first_result_set(@sql, NULL, 0);",
            connection);
        describeCmd.Parameters.AddWithValue("@sql", query);

        var engineByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await describeCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                var typeName = reader.GetString(1).Split('(')[0];
                engineByName[name] = LiveTypeMapper.BuildType(typeName, reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collationName: null)?.ToString();
            }
        }

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(query), out var errors);
        Assert.Empty(errors);
        var selectStmt = (SelectStatement)((TSqlScript)fragment).Batches[0].Statements[0];
        var spec = (QuerySpecification)selectStmt.QueryExpression;

        var bound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(selectStmt, catalog);
        var proj = Assert.IsType<SilentScan.Core.Optimizer.Ir.RelProject>(bound.Root);

        var vMax = new SqlType(SqlTypeCategory.VarChar, IsMax: true);
        var mismatches = new List<string>();
        for (var i = 0; i < spec.SelectElements.Count; i++)
        {
            var elem = (SelectScalarExpression)spec.SelectElements[i];
            var alias = elem.ColumnName!.Value;
            var astType = Ours(ExpressionTypeInferencer.Resolve(
                elem.Expression,
                e => e is ColumnReferenceExpression ? vMax : null,
                typeAliases: null));
            var irCol = proj.OutputCols[i];
            var irAssign = proj.Assignments.FirstOrDefault(a => a.OutputCol == irCol);
            var irSqlType = irAssign is not null
                ? SilentScan.Core.Optimizer.Algebrizer.ScalarTypeBinder.InferType(irAssign.Expression, bound.ColRefs, catalog)
                : bound.ColRefs.Get(irCol).Type;
            var irType = Ours(irSqlType);

            if (engineByName[alias] != astType)
            {
                mismatches.Add($"AST {alias}: engine {engineByName[alias]}, ours {astType}");
            }

            if (engineByName[alias] != irType)
            {
                mismatches.Add($"IR {alias}: engine {engineByName[alias]}, ours {irType}");
            }
        }

        Assert.Empty(mismatches);
    }
}
