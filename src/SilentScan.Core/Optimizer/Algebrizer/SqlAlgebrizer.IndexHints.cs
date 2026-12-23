using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static partial class SqlAlgebrizer
{
    private const int IncorrectSetOptionsError = 1934;

    private static LogGetTableHints? ResolveTableHints(NamedTableReference named, CatalogTable table, AlgebrizerContext ctx)
    {
        var hints = ExtractTableHints(named.TableHints, named.TableSampleClause is not null);
        if (named.TableHints is not { Count: > 0 })
        {
            return hints;
        }

        var sink = new HintErrorSink(ctx.ColRefs);
        if (table.Kind is CatalogTableKind.Table or CatalogTableKind.TemporaryTable
            && named.TableHints.Any(hint => hint.HintKind == TableHintKind.NoExpand))
        {
            sink.Report(new EngineError(TableReferenceBinding.NoExpandOnNonIndexedView, 16, 2));
        }

        if (table.Kind == CatalogTableKind.IndexedView)
        {
            CheckSetOptions(ctx, sink);
        }

        if (hints is null || IgnoresIndexHints(ctx))
        {
            return hints;
        }

        var namesIndex = named.TableHints.Any(hint => hint is IndexTableHint or ForceSeekTableHint { IndexValue: not null });
        ctx.ColRefs.HintsForceSearch |= namesIndex || hints.ForceSeek || hints.ForceScan;
        ctx.ColRefs.CompiledInModule |= ctx.ModuleName is not null;
        if (!namesIndex && !(hints.ForceSeek && hints.ForceScan))
        {
            return hints;
        }

        try
        {
            var context = new HintParseContext(HintTarget.FromClause, false, false, (uint)named.StartLine);
            if (ParsedTableHints.Parse(named.TableHints, named.TableSampleClause, context, sink) is { Indexes.Count: > 0 } state)
            {
                var subject = new IndexHintSubject(table.QualifiedName, (uint)named.StartLine);
                var resolved = IndexHintResolution.Select(table, subject, state, ctx.Catalog.IdentifierComparer, sink);
                hints = hints with { Resolved = resolved };
                ctx.ColRefs.SearchDeclined |= resolved.Indexes.Any(static index => index.IsSpatialIndex || index.IsJsonIndex);
                if (resolved.Indexes.Any(index => index.IsFiltered))
                {
                    CheckSetOptions(ctx, sink);
                }
            }
        }
        catch (EngineErrorException)
        {
            return hints;
        }
        catch (NotSupportedException)
        {
            return hints;
        }

        return hints;
    }

    private static void CheckSetOptions(AlgebrizerContext ctx, HintErrorSink sink)
    {
        if (ModuleHasIncorrectSetOptions(ctx))
        {
            sink.Report(new EngineError(IncorrectSetOptionsError, 16, 1));
        }
    }

    private static void CheckTargetHints(TSqlStatement statement, ColRefTable colRefs)
    {
        var (target, kind) = statement switch
        {
            UpdateStatement update => (update.UpdateSpecification.Target, HintTarget.UpdateOrDeleteTarget),
            DeleteStatement delete => (delete.DeleteSpecification.Target, HintTarget.UpdateOrDeleteTarget),
            InsertStatement insert => (insert.InsertSpecification.Target, HintTarget.OtherModificationTarget),
            _ => (null, HintTarget.FromClause),
        };
        if (target is not NamedTableReference { TableHints.Count: > 0 } named)
        {
            return;
        }

        try
        {
            var context = new HintParseContext(kind, false, false, (uint)named.StartLine);
            ParsedTableHints.Parse(named.TableHints, null, context, new BindErrors());
        }
        catch (EngineErrorException raised)
        {
            colRefs.HintError = raised.Number;
        }
    }

    private static bool IgnoresIndexHints(AlgebrizerContext ctx) =>
        ctx.RootFragment is StatementWithCtesAndXmlNamespaces statement
        && statement.OptimizerHints.Any(hint => hint.HintKind == OptimizerHintKind.UsePlan);

    private static void CheckViewHints(NamedTableReference named, string qualifiedName, bool noExpand, AlgebrizerContext ctx)
    {
        if (named.TableHints is not { Count: > 0 } || !ctx.Catalog.TryGetViewDefinitionText(qualifiedName, out _))
        {
            return;
        }

        var sink = new HintErrorSink(ctx.ColRefs);
        if (noExpand)
        {
            if (!ctx.Catalog.IsIndexedView(qualifiedName) && ctx.Catalog.TryGetViewCompiledColumns(qualifiedName, out _))
            {
                sink.Report(new EngineError(TableReferenceBinding.NoExpandOnNonIndexedView, 16, 2));
            }
        }
        else if (!IgnoresIndexHints(ctx) && named.TableHints.Any(hint => hint is ForceSeekTableHint { ColumnValues.Count: > 0 }))
        {
            sink.Report(new EngineError(ViewReferenceBinder.HintsNotAllowedOnView, 16, 1));
        }
    }

    private static void CheckTriggerTableHints(NamedTableReference named, AlgebrizerContext ctx)
    {
        if (IgnoresIndexHints(ctx))
        {
            return;
        }

        var value = named.TableHints.Select(hint => hint switch
        {
            IndexTableHint index => index.IndexValues.FirstOrDefault(),
            ForceSeekTableHint seek => seek.IndexValue,
            _ => null,
        }).FirstOrDefault(entry => entry is not null);
        if (value is null)
        {
            return;
        }

        var number = value.ValueExpression is IntegerLiteral ? IndexHintResolution.IndexIdMissing : IndexHintResolution.IndexNameMissing;
        new HintErrorSink(ctx.ColRefs).Report(new EngineError(number, 16, 1));
    }

    private sealed class HintErrorSink(ColRefTable colRefs) : IEngineErrorSink
    {
        public void Report(EngineError raised)
        {
            if (raised.Severity is null or > 10)
            {
                colRefs.HintError ??= raised.Number;
            }
        }
    }
}
