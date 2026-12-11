using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

public static class SchemaObjectNameHelper
{
    public const string DefaultSchema = "dbo";

    public static (string? Schema, string Name) Resolve(SchemaObjectName name)
    {
        if (name.BaseIdentifier.Value.StartsWith('#'))
        {

            return (null, name.BaseIdentifier.Value);
        }

        var schema = name.SchemaIdentifier?.Value ?? (Catalog.ModuleSchemaNameBinding.TryGetBoundSchema(name, out var bound) ? bound : DefaultSchema);
        return (schema, name.BaseIdentifier.Value);
    }

    public static bool IsLocalTempName(string name) => name.StartsWith('#') && !name.StartsWith("##", StringComparison.Ordinal);

    public static string AliasOf(NamedTableReference reference) =>
        reference.Alias?.Value ?? reference.SchemaObject.BaseIdentifier.Value;

    public static string Qualify(SchemaObjectName name)
    {
        var (schema, tableName) = Resolve(name);
        var baseName = schema is null ? tableName : $"{schema}.{tableName}";

        var databaseQualified = name.DatabaseIdentifier is { Value.Length: > 0 } db ? $"{db.Value}.{baseName}" : baseName;

        return name.ServerIdentifier is { Value.Length: > 0 } server ? $"{server.Value}.{databaseQualified}" : databaseQualified;
    }

    public static string QualifyFunctionCall(FunctionCall functionCall)
    {
        var schema = functionCall.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: [.., { } last] }
            ? last.Value
            : DefaultSchema;

        return $"{schema}.{functionCall.FunctionName.Value}";
    }
}
