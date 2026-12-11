using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

public static class CteNameHelper
{
    public static HashSet<string> Names(WithCtesAndXmlNamespaces? withClause, StringComparer identifierComparer) =>
        withClause is { CommonTableExpressions: { } ctes }
            ? new HashSet<string>(ctes.Select(cte => cte.ExpressionName.Value), identifierComparer)
            : [];

    public static bool IsCteReference(SchemaObjectName schemaObject, WithCtesAndXmlNamespaces? withClause, StringComparer identifierComparer) =>
        withClause is { CommonTableExpressions: { } ctes }
        && IsCteReference(schemaObject, ctes, identifierComparer);

    public static bool IsCteReference(SchemaObjectName schemaObject, IEnumerable<CommonTableExpression> ctes, StringComparer identifierComparer) =>
        schemaObject.SchemaIdentifier is null
        && ctes.Any(cte => identifierComparer.Equals(cte.ExpressionName.Value, schemaObject.BaseIdentifier.Value));

    public static bool IsCteReference(SchemaObjectName schemaObject, IReadOnlySet<string> cteNames) =>
        schemaObject.SchemaIdentifier is null && cteNames.Contains(schemaObject.BaseIdentifier.Value);

    public static bool IsCteReference<T>(SchemaObjectName schemaObject, IReadOnlyDictionary<string, T> cteRelations) =>
        schemaObject.SchemaIdentifier is null && cteRelations.ContainsKey(schemaObject.BaseIdentifier.Value);

    public static bool IsCteReference(SchemaObjectName schemaObject, string cteName, StringComparer identifierComparer) =>
        schemaObject.SchemaIdentifier is null && identifierComparer.Equals(schemaObject.BaseIdentifier.Value, cteName);
}
