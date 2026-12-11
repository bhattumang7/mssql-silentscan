using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class ExecResultSetsShapeCandidateScanner
{
    public static IReadOnlyList<ExecResultSetsShapeCandidate> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = new Rule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return rule.Candidates;
    }

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<ExecResultSetsShapeCandidate> Candidates { get; } = [];

        public void OnEnterExecuteStatement(ExecuteStatement node, ModuleWalker walker)
        {
            if (node.ExecuteSpecification is not
                {
                    ExecutableEntity: ExecutableProcedureReference
                    {
                        ProcedureReference.ProcedureReference.Name: { } procedureName,
                    },
                })
            {
                return;
            }

            var resultSetsOption = node.Options.OfType<ResultSetsExecuteOption>().FirstOrDefault();
            if (resultSetsOption is not
                {
                    ResultSetsOptionKind: ResultSetsOptionKind.ResultSetsDefined,
                    Definitions: [var firstDefinition, ..],
                })
            {
                return;
            }

            var declaredColumns = firstDefinition switch
            {
                InlineResultSetDefinition inlineDefinition => TryResolveDeclaredColumns(inlineDefinition, catalog),
                SchemaObjectResultSetDefinition schemaObjDefinition => TryResolveSchemaObjectColumns(schemaObjDefinition, catalog),
                _ => null,
            };
            if (declaredColumns is null)
            {
                return;
            }

            Candidates.Add(new ExecResultSetsShapeCandidate(
                DeclaredColumns: declaredColumns,
                ExecutedProcQualifiedName: catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(procedureName)),
                CallerScopeQualifiedName: walker.CurrentProcScope,
                SourcePath: sourcePath,
                Line: node.StartLine,
                Column: node.StartColumn));
        }

        private static List<ExecResultSetsDeclaredColumn>? TryResolveDeclaredColumns(
            InlineResultSetDefinition inlineDefinition, DatabaseCatalog catalog)
        {
            var declaredColumns = new List<ExecResultSetsDeclaredColumn>(inlineDefinition.ResultColumnDefinitions.Count);
            foreach (var columnDefinition in inlineDefinition.ResultColumnDefinitions.Select(d => d.ColumnDefinition))
            {
                if (columnDefinition is not { ColumnIdentifier: { } identifier, DataType: { } dataType })
                {
                    return null;
                }

                var type = SqlTypeReferenceResolver.Resolve(dataType, columnDefinition.Collation, catalog.TypeAliases);
                if (type is null)
                {
                    return null;
                }

                declaredColumns.Add(new ExecResultSetsDeclaredColumn(identifier.Value, type));
            }

            return declaredColumns;
        }

        private static List<ExecResultSetsDeclaredColumn>? TryResolveSchemaObjectColumns(
            SchemaObjectResultSetDefinition schemaObjDefinition, DatabaseCatalog catalog)
        {
            if (catalog.Find(SchemaObjectNameHelper.Qualify(schemaObjDefinition.Name)) is not { Columns.Count: > 0 } tableOrType)
            {
                return null;
            }

            var declaredColumns = new List<ExecResultSetsDeclaredColumn>(tableOrType.Columns.Count);
            foreach (var column in tableOrType.Columns)
            {
                if (column.Type is null)
                {
                    return null;
                }

                declaredColumns.Add(new ExecResultSetsDeclaredColumn(column.Name, column.Type));
            }

            return declaredColumns;
        }
    }
}

public readonly record struct ExecResultSetsDeclaredColumn(string Name, SqlType Type);

public readonly record struct ExecResultSetsShapeCandidate(
    IReadOnlyList<ExecResultSetsDeclaredColumn> DeclaredColumns,
    string ExecutedProcQualifiedName,
    string? CallerScopeQualifiedName,
    string SourcePath,
    int Line,
    int Column);
