using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class ForcedSerialScanner
{
    internal static readonly HashSet<string> NonParallelizableIntrinsicFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "OBJECT_ID", "IDENT_CURRENT", "OBJECT_NAME", "SCHEMA_NAME", "OBJECTPROPERTY", "COLUMNPROPERTY",
        "XACT_STATE", "SCHEMA_ID", "COL_LENGTH", "USER_ID", "IS_MEMBER", "OBJECTPROPERTYEX", "CURRENT_TRANSACTION_ID",
        "ORIGINAL_LOGIN", "TYPE_ID", "CURSOR_STATUS", "OBJECT_DEFINITION", "INDEXPROPERTY", "IDENT_SEED",
        "ERROR_NUMBER", "ERROR_MESSAGE", "ERROR_LINE", "ERROR_SEVERITY", "ERROR_STATE", "ERROR_PROCEDURE",
        "COL_NAME", "OBJECT_SCHEMA_NAME", "IDENT_INCR", "IDENTITYPROPERTY", "HAS_PERMS_BY_NAME", "IS_ROLEMEMBER", "IS_SRVROLEMEMBER",
        "PERMISSIONS", "TYPEPROPERTY", "DATABASE_PRINCIPAL_ID", "FILE_ID", "INDEX_COL",
        "APPLOCK_MODE", "APPLOCK_TEST", "LOGINPROPERTY", "SESSIONPROPERTY", "CERT_ID", "ASYMKEY_ID", "KEY_ID", "KEY_GUID",
        "CHANGE_TRACKING_CURRENT_VERSION", "HAS_DBACCESS", "CERTPROPERTY", "ASYMKEYPROPERTY", "USER_SID", "INDEXKEY_PROPERTY", "CERTENCODED",
        "COLUMNPROPERTYEX", "CERTPRIVATEKEY", "DEFAULT_DOMAIN", "ENCRYPTBYASYMKEY", "ENCRYPTBYCERT", "ENCRYPTBYKEY", "EVENTDATA",
        "GET_FILESTREAM_TRANSACTION_CONTEXT", "GET_TRANSMISSION_STATUS", "IS_OBJECTSIGNED", "TEXTVALID", "USER_OID", "COLUMNS_UPDATED",
        "TYPEPROPERTYEX", "CERTPFX", "UPDATE", "GETFILENAMESPACEPATH", "HAS_PERMS_BY_ID", "FILEPROPERTYBYID", "FILEPROPERTYEXBYID",
        "ENGINEEDITION", "ENTITY_NAME", "HAS_EXTERNAL_POLICY_ACTIONS_BY_NAME",
    };

    private static readonly ConditionalWeakTable<IReadOnlyList<ViewDefinition>, HashSet<string>> CatalogReadingViewsByDefinitions = [];

    public static IReadOnlyList<ForcedSerialFinding> Scan(SqlParseResult parseResult, IReadOnlyList<ViewDefinition>? views = null, int? compatibilityLevel = null, bool databaseLimitsToOneDegree = false, DatabaseCatalog? catalog = null)
    {
        var rule = CreateRule(parseResult.SourcePath, views, compatibilityLevel, databaseLimitsToOneDegree, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, IReadOnlyList<ViewDefinition>? views = null, int? compatibilityLevel = null, bool databaseLimitsToOneDegree = false, DatabaseCatalog? catalog = null) =>
        new(sourcePath, views is null ? [] : CatalogReadingViewsByDefinitions.GetValue(views, FindCatalogReadingViews), compatibilityLevel, databaseLimitsToOneDegree, catalog);

    private static HashSet<string> FindCatalogReadingViews(IReadOnlyList<ViewDefinition> views)
    {
        var found = Enumerable.Empty<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = views.Select(view => (view.QualifiedName, References: ReferencedTables(view.SelectStatement))).ToList();
        int added;
        do
        {
            added = pending.RemoveAll(view => view.References.Any(r => ReadsSystemCatalog(r, found)) && found.Add(view.QualifiedName));
        }
        while (added > 0);

        return found;
    }

    private static List<NamedTableReference> ReferencedTables(TSqlFragment query)
    {
        var references = new NamedTableReferenceCollector();
        query.Accept(references);
        return references.References;
    }

    private static bool ReadsSystemCatalog(NamedTableReference reference, HashSet<string> catalogReadingViews)
    {
        var (schema, name) = SchemaObjectNameHelper.Resolve(reference.SchemaObject);
        return catalogReadingViews.Contains(SchemaObjectNameHelper.Qualify(reference.SchemaObject))
            || schema is not null
                && (string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(schema, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)
                    || SystemCatalogViewRegistry.TryResolve($"{schema}.{name}") is not null);
    }

    private sealed class NamedTableReferenceCollector : TSqlFragmentVisitor
    {
        public List<NamedTableReference> References { get; } = [];

        public override void ExplicitVisit(NamedTableReference node)
        {
            References.Add(node);
            base.ExplicitVisit(node);
        }
    }

    internal static IReadOnlyList<ForcedSerialFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, HashSet<string> catalogReadingViews, int? compatibilityLevel, bool databaseLimitsToOneDegree, DatabaseCatalog? catalog) : IModuleRule
    {
        private const int FirstCompatibilityLevelWithParallelSessionContext = 150;

        public List<ForcedSerialFinding> Findings { get; } = [];

        private readonly HashSet<string> _tableVariableNames = new(StringComparer.OrdinalIgnoreCase);

        private readonly List<(int First, int Last)> _statementsLimitedToOneDegree = [];

        private readonly List<(int First, int Last, IList<OptimizerHint> Hints, TSqlFragment Statement)> _statements = [];

        private readonly OptimizerEnvironment _environment = catalog is null ? OptimizerEnvironment.ForLevel(compatibilityLevel) : OptimizerEnvironment.From(catalog);

        private int _queryWithFromDepth;

        private bool _outermostQueryReadsSystemCatalogView;

        private bool ReadsSystemCatalogView(TSqlFragment query) =>
            ReferencedTables(query).Exists(reference => ReadsSystemCatalog(reference, catalogReadingViews));

        private TSqlBatch? _batch;

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            _batch = node;
            _tableVariableNames.Clear();
            _statementsLimitedToOneDegree.Clear();
            _statements.Clear();
            _outermostQueryReadsSystemCatalogView = false;
            node.Accept(new LimitedStatementCollector(_statementsLimitedToOneDegree, _statements, databaseLimitsToOneDegree));
            _nativelyCompiled = false;
            FlowRowCount(node.Statements, false);
        }

        private bool _nativelyCompiled;

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _nativelyCompiled = node is ProcedureStatementBody procedure && procedure.Options.Any(option => option.OptionKind == ProcedureOptionKind.NativeCompilation);

            if (node is FunctionStatementBody { ReturnType: TableValuedFunctionReturnType { DeclareTableVariableBody.VariableName: { } returned } })
            {
                _tableVariableNames.Add(returned.Value);
            }
        }

        public void OnEnterDeclareTableVariableStatement(DeclareTableVariableStatement node, ModuleWalker walker) =>
            _tableVariableNames.Add(node.Body.VariableName.Value);

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            if (catalog is null)
            {
                return;
            }

            foreach (var decl in node.Declarations)
            {
                if (decl.DataType is UserDataTypeReference udt)
                {
                    var qualified = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(udt.Name));
                    if (catalog.Find(qualified) is { Kind: CatalogTableKind.TableType })
                    {
                        _tableVariableNames.Add(decl.VariableName.Value);
                    }
                }
            }
        }

        private bool FlowRowCount(IList<TSqlStatement> statements, bool limited) =>
            statements.Aggregate(limited, (current, statement) => FlowRowCount(statement, current));

        private bool FlowRowCount(TSqlStatement statement, bool limited)
        {
            switch (statement)
            {
                case SetRowCountStatement set:
                    return SetsPositiveRowCount(set);
                case ProcedureStatementBodyBase { StatementList: { } body }:
                    FlowRowCount(body.Statements, false);
                    return limited;
                case TriggerStatementBody { StatementList: { } body }:
                    FlowRowCount(body.Statements, false);
                    return limited;
                case BeginEndBlockStatement block:
                    return FlowRowCount(block.StatementList.Statements, limited);
                case IfStatement branch:
                    var then = FlowRowCount(branch.ThenStatement, limited);
                    var otherwise = branch.ElseStatement is null ? limited : FlowRowCount(branch.ElseStatement, limited);
                    return then && otherwise;
                case WhileStatement loop:
                    var entry = limited && !LiftsRowCount(loop.Statement);
                    FlowRowCount(loop.Statement, entry);
                    return entry;
                case TryCatchStatement attempt:
                    var tried = FlowRowCount(attempt.TryStatements.Statements, limited);
                    var handled = FlowRowCount(attempt.CatchStatements.Statements, limited && !LiftsRowCount(attempt.TryStatements));
                    return tried && handled;
                case LabelStatement:
                    return false;
                default:
                    if (limited)
                    {
                        InspectRowCountLimitedStatement(statement);
                    }

                    return limited;
            }
        }

        private static bool SetsPositiveRowCount(SetRowCountStatement set) =>
            set.NumberRows is IntegerLiteral literal && literal.Value.Any(digit => digit != '0');

        private static bool LiftsRowCount(TSqlFragment fragment)
        {
            var finder = new RowCountLiftFinder();
            fragment.Accept(finder);
            return finder.Found;
        }

        private sealed class RowCountLiftFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(SetRowCountStatement node) => Found |= !SetsPositiveRowCount(node);
        }

        private void InspectRowCountLimitedStatement(TSqlStatement statement)
        {
            var target = statement switch
            {
                InsertStatement { InsertSpecification: { Target: NamedTableReference named, InsertSource: SelectInsertSource { Select: { } source } } } when ReadsATable(source) =>
                    named.SchemaObject,
                SelectStatement { Into: { } into, QueryExpression: QuerySpecification { FromClause: not null } } => into,
                _ => null,
            };
            if (target is not null && !target.BaseIdentifier.Value.StartsWith('@')
                && (statement is not InsertStatement insert || CouldInsertInParallel(insert)))
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.RowCountLimitForcesSerialInsert, sourcePath, sourcePath,
                    statement.StartLine, statement.StartColumn, DetailText: SchemaObjectNameHelper.Qualify(target), Confidence: FindingConfidence.High));
            }
        }

        private const int LargestAlwaysSerialInsertRowCount = 250;

        private static bool IsSerialWhateverTheTarget(QueryExpression source) =>
            source is QuerySpecification specification
            && (specification.TopRowFilter is { Percent: false, WithTies: false } top
                && UnwrapParentheses(top.Expression) is IntegerLiteral literal
                && long.TryParse(literal.Value, System.Globalization.CultureInfo.InvariantCulture, out var rows)
                && rows <= LargestAlwaysSerialInsertRowCount
                || specification.GroupByClause is null && ReturnsOneAggregatedRow(specification));

        private static bool ReturnsOneAggregatedRow(QuerySpecification specification)
        {
            var finder = new ScalarAggregateFinder();
            foreach (var element in specification.SelectElements)
            {
                element.Accept(finder);
            }

            return finder.Found;
        }

        private static ScalarExpression UnwrapParentheses(ScalarExpression expression) =>
            expression is ParenthesisExpression parenthesis ? UnwrapParentheses(parenthesis.Expression) : expression;

        private sealed class ScalarAggregateFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(FunctionCall node) =>
                Found |= node.OverClause is null && AggregateFunctions.Names.Contains(node.FunctionName.Value);

            public override void ExplicitVisit(ScalarSubquery node)
            {
            }
        }

        private bool CouldInsertInParallel(InsertStatement insert)
        {
            if (insert.InsertSpecification.Target is not NamedTableReference { TableHints: var hints } target
                || !hints.Any(hint => hint.HintKind is TableHintKind.TabLock or TableHintKind.TabLockX))
            {
                return false;
            }

            if (catalog?.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(target.SchemaObject))) is not { Kind: CatalogTableKind.Table } table)
            {
                return true;
            }

            return !table.Indexes.Any(index => !index.IsDisabled && !(index.IsClustered && index.IsColumnstore))
                && !catalog.TriggerEvents.Any(trigger => !trigger.IsDisabled && catalog.IdentifierComparer.Equals(trigger.TableQualifiedName, table.QualifiedName));
        }

        private static bool ReadsATable(QueryExpression query) => query switch
        {
            QuerySpecification specification => specification.FromClause is not null,
            BinaryQueryExpression binary => ReadsATable(binary.FirstQueryExpression) || ReadsATable(binary.SecondQueryExpression),
            QueryParenthesisExpression parenthesis => ReadsATable(parenthesis.QueryExpression),
            _ => false,
        };

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            InspectClrTableFunctionReads(node);
            if (node.InsertSpecification.InsertSource is SelectInsertSource)
            {
                InspectMemoryOptimizedRead(node, node.InsertSpecification.Target, walker.CurrentProcScope);
            }

            InspectDataModification(node.InsertSpecification, node.WithCtesAndXmlNamespaces);
            InspectTablockInsert(node, walker.CurrentProcScope);
        }

        private const int FirstCompatibilityLevelWithParallelInsert = 130;

        private void InspectTablockInsert(InsertStatement node, string? procScope)
        {
            if (catalog is null
                || node.InsertSpecification is not
                {
                    Target: NamedTableReference { TableHints: var hints } target,
                    InsertSource: SelectInsertSource { Select: QuerySpecification { FromClause: not null } },
                }
                || !hints.Any(hint => hint.HintKind is TableHintKind.TabLock or TableHintKind.TabLockX)
                || InStatementLimitedToOneDegree(node)
                || IsSerialWhateverTheTarget(((SelectInsertSource)node.InsertSpecification.InsertSource).Select)
                || node.InsertSpecification.OutputClause is not null
                || node.InsertSpecification.OutputIntoClause is not null
                || InspectedAsTempTableInsert(node, target.SchemaObject.BaseIdentifier.Value, procScope)
                || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(target.SchemaObject))) is not { Kind: CatalogTableKind.Table } table)
            {
                return;
            }

            var hasTrigger = catalog.TriggerEvents.Any(trigger => !trigger.IsDisabled && catalog.IdentifierComparer.Equals(trigger.TableQualifiedName, table.QualifiedName));
            var level = ModelOf(node, procScope).OptimizerLevelAtLeast(FirstCompatibilityLevelWithParallelInsert);
            ForcedSerialFindingKind? kind = level switch
            {
                Knowledge.No when !hasTrigger && !table.IsLedger && !ReadsTarget(node, table.QualifiedName) && !table.Indexes.Any(i => !i.IsDisabled && !(i.IsClustered && i.IsColumnstore)) =>
                    ForcedSerialFindingKind.InsertBelowParallelInsertLevel,
                Knowledge.Yes when !table.Indexes.Any(i => i.IsClustered && !i.IsDisabled && !i.IsColumnstore)
                    && (hasTrigger || table.IsLedger
                        || table.Indexes.Any(i => !i.IsDisabled && !(i.IsClustered && i.IsColumnstore))
                        || ReadsTarget(node, table.QualifiedName)) =>
                    ForcedSerialFindingKind.TablockInsertBlocked,
                _ => null,
            };
            if (kind is not { } found)
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                found, sourcePath, sourcePath,
                node.StartLine, node.StartColumn, DetailText: Annotated(table.QualifiedName, node, procScope), Confidence: LevelConfidence(node, procScope)));
        }

        private bool InspectedAsTempTableInsert(InsertStatement node, string name, string? procScope)
        {
            if (!name.StartsWith('#'))
            {
                return false;
            }

            var finder = new TempTableIndexFinder(name, node.StartOffset);
            _batch?.Accept(finder);
            if (finder is { Definitions: 1, HasClustered: false, HasNonclustered: false }
                && !ReadsTempTarget(node, name)
                && ModelOf(node, procScope).OptimizerLevelAtLeast(FirstCompatibilityLevelWithParallelInsert) == Knowledge.No)
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.InsertBelowParallelInsertLevel, sourcePath, sourcePath,
                    node.StartLine, node.StartColumn, DetailText: name, Confidence: LevelConfidence(node, procScope)));
            }

            if (finder is { Definitions: 1, HasClustered: false }
                && (finder.HasNonclustered || ReadsTempTarget(node, name))
                && ModelOf(node, procScope).OptimizerLevelAtLeast(FirstCompatibilityLevelWithParallelInsert) == Knowledge.Yes)
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.TablockInsertBlocked, sourcePath, sourcePath,
                    node.StartLine, node.StartColumn, DetailText: name, Confidence: LevelConfidence(node, procScope)));
            }

            return true;
        }

        private sealed class TempTableIndexFinder(string name, int insertOffset) : TSqlFragmentVisitor
        {
            public int Definitions { get; private set; }

            public bool HasNonclustered { get; private set; }

            public bool HasClustered { get; private set; }

            public override void Visit(CreateTableStatement node)
            {
                if (node.Definition is null || !Names(node.SchemaObjectName))
                {
                    return;
                }

                Definitions++;
                foreach (var index in node.Definition.Indexes.Concat(node.Definition.ColumnDefinitions.Select(column => column.Index).OfType<IndexDefinition>()))
                {
                    if (index.IndexType?.IndexTypeKind != IndexTypeKind.ClusteredColumnStore)
                    {
                        Record(index.IndexType?.IndexTypeKind == IndexTypeKind.Clustered);
                    }
                }

                foreach (var unique in node.Definition.TableConstraints
                    .Concat(node.Definition.ColumnDefinitions.SelectMany(column => column.Constraints))
                    .OfType<UniqueConstraintDefinition>())
                {
                    Record(unique.Clustered ?? unique.IsPrimaryKey);
                }
            }

            public override void Visit(CreateIndexStatement node)
            {
                if (node.StartOffset < insertOffset && Names(node.OnName))
                {
                    Record(node.Clustered == true);
                }
            }

            public override void Visit(CreateColumnStoreIndexStatement node)
            {
                if (node.Clustered != true && Names(node.OnName))
                {
                    HasNonclustered = true;
                }
            }

            private bool Names(SchemaObjectName table) => table.BaseIdentifier.Value.Equals(name, StringComparison.OrdinalIgnoreCase);

            private void Record(bool clustered)
            {
                HasClustered |= clustered;
                HasNonclustered |= !clustered;
            }
        }

        private static bool ReadsTempTarget(InsertStatement node, string name) =>
            ReferencedTables(((SelectInsertSource)node.InsertSpecification.InsertSource).Select)
                .Any(reference => reference.SchemaObject.BaseIdentifier.Value.Equals(name, StringComparison.OrdinalIgnoreCase));

        private bool ReadsTarget(InsertStatement node, string targetName)
        {
            var references = ReferencedTables(((SelectInsertSource)node.InsertSpecification.InsertSource).Select);
            return references.Any(reference => catalog!.IdentifierComparer.Equals(
                catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(reference.SchemaObject)), targetName));
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryWithFromDepth == 0)
            {
                _outermostQueryReadsSystemCatalogView = false;
            }

            _queryWithFromDepth++;
            InspectDataModification(node.UpdateSpecification, node.WithCtesAndXmlNamespaces);
            InspectClrTableFunctionReads(node);
            InspectMemoryOptimizedRead(node, WrittenSource(node.UpdateSpecification.Target, node.UpdateSpecification.FromClause, node.WithCtesAndXmlNamespaces), walker.CurrentProcScope);
            foreach (var setClause in node.UpdateSpecification.SetClauses.OfType<FunctionCallSetClause>())
            {
                if (setClause.MutatorFunction is { FunctionName.Value: var fnName } && fnName.Equals("modify", StringComparison.OrdinalIgnoreCase))
                {
                    Findings.Add(new ForcedSerialFinding(
                        ForcedSerialFindingKind.NonParallelizableIntrinsic,
                        sourcePath,
                        sourcePath,
                        setClause.StartLine,
                        setClause.StartColumn,
                        "XML .modify() (PartialDiffUpdate)",
                        FindingConfidence.High));
                }
            }
        }

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryWithFromDepth > 0)
            {
                _queryWithFromDepth--;
            }
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryWithFromDepth == 0)
            {
                _outermostQueryReadsSystemCatalogView = false;
            }

            _queryWithFromDepth++;
            InspectDataModification(node.DeleteSpecification, node.WithCtesAndXmlNamespaces);
            InspectClrTableFunctionReads(node);
            InspectMemoryOptimizedRead(node, WrittenSource(node.DeleteSpecification.Target, node.DeleteSpecification.FromClause, node.WithCtesAndXmlNamespaces), walker.CurrentProcScope);
        }

        public void OnLeaveDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryWithFromDepth > 0)
            {
                _queryWithFromDepth--;
            }
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryWithFromDepth == 0)
            {
                _outermostQueryReadsSystemCatalogView = false;
            }

            _queryWithFromDepth++;
            InspectDataModification(node.MergeSpecification, node.WithCtesAndXmlNamespaces);
            InspectClrTableFunctionReads(node);
            InspectMemoryOptimizedRead(node, node.MergeSpecification.Target, walker.CurrentProcScope);
        }

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_queryWithFromDepth > 0)
            {
                _queryWithFromDepth--;
            }
        }

        private bool InStatementLimitedToOneDegree(TSqlFragment node) =>
            _statementsLimitedToOneDegree.Exists(span => span.First <= node.FirstTokenIndex && node.LastTokenIndex <= span.Last);

        private StatementOptimizerModel ModelOf(TSqlFragment node, string? procScope = null)
        {
            var enclosing = _statements
                .Where(span => span.First <= node.FirstTokenIndex && node.LastTokenIndex <= span.Last)
                .OrderBy(span => span.Last - span.First)
                .Select(span => ((IList<OptimizerHint> Hints, TSqlFragment Statement)?)(span.Hints, span.Statement))
                .FirstOrDefault();
            return enclosing is { } found ? _environment.ForStatement(found.Statement, found.Hints, procScope) : _environment.ForStatement([], procScope);
        }

        private FindingConfidence LevelConfidence(TSqlFragment node, string? procScope = null) =>
            ModelOf(node, procScope).HintsCertain ? FindingConfidence.High : FindingConfidence.Low;

        private string Annotated(string detail, TSqlFragment node, string? procScope = null) =>
            LevelConfidence(node, procScope) == FindingConfidence.Low
                ? $"{detail} (a plan guide or Query Store hint that this scan cannot match to the statement may change the compatibility level it is optimized at)"
                : detail;

        private bool IsSerialSessionContext(FunctionCall node, string? procScope = null)
        {
            if (!string.Equals(node.FunctionName.Value, "SESSION_CONTEXT", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var model = ModelOf(node, procScope);
            return model.OptimizerLevelAtLeast(FirstCompatibilityLevelWithParallelSessionContext) == Knowledge.No
                || model.PinTraceFlagActive(11042) == Knowledge.Yes;
        }

        private bool IntrinsicForcesSerial(TSqlFragment node) =>
            _queryWithFromDepth > 0
            && !_outermostQueryReadsSystemCatalogView
            && !InStatementLimitedToOneDegree(node);

        private sealed class LimitedStatementCollector(List<(int First, int Last)> spans, List<(int First, int Last, IList<OptimizerHint> Hints, TSqlFragment Statement)> statements, bool databaseLimitsToOneDegree) : TSqlFragmentVisitor
        {
            public override void Visit(SelectStatement node) => Collect(node, node.OptimizerHints);

            public override void Visit(InsertStatement node) => Collect(node, node.OptimizerHints);

            public override void Visit(UpdateStatement node) => Collect(node, node.OptimizerHints);

            public override void Visit(DeleteStatement node) => Collect(node, node.OptimizerHints);

            public override void Visit(MergeStatement node) => Collect(node, node.OptimizerHints);

            private void Collect(TSqlFragment statement, IList<OptimizerHint> hints)
            {
                if (StatementHints.LimitsDegreeOfParallelismToOne(hints) || (databaseLimitsToOneDegree && !StatementHints.SetsDegreeOfParallelism(hints)))
                {
                    spans.Add((statement.FirstTokenIndex, statement.LastTokenIndex));
                }

                statements.Add((statement.FirstTokenIndex, statement.LastTokenIndex, hints, statement));
            }
        }

        public void OnEnterDeclareCursorStatement(DeclareCursorStatement node, ModuleWalker walker) =>
            InspectCursorDefinition(node.CursorDefinition, node.Name.Value);

        public void OnEnterSetVariableStatement(SetVariableStatement node, ModuleWalker walker)
        {
            if (node.CursorDefinition is not null)
            {
                InspectCursorDefinition(node.CursorDefinition, node.Variable.Name);
            }
        }

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            InspectClrTableFunctionReads(node);
            InspectMemoryOptimizedRead(node, null, walker.CurrentProcScope);

            if (node is { Into: not null, QueryExpression: QuerySpecification { FromClause: not null } query }
                && !InStatementLimitedToOneDegree(node)
                && query.SelectElements.OfType<SelectScalarExpression>().Select(element => element.Expression).OfType<IdentityFunctionCall>().FirstOrDefault() is { } identity)
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.IdentityIntoSerialInsert, sourcePath, sourcePath,
                    identity.StartLine, identity.StartColumn));
            }
        }

        private void InspectClrTableFunctionReads(TSqlStatement statement)
        {
            if (catalog is null || InStatementLimitedToOneDegree(statement))
            {
                return;
            }

            var found = new ClrTableFunctionFinder(name => catalog.ClrTableFunctionReadsData(catalog.ResolveSynonymName(name)));
            statement.Accept(found);
            if (found.Name is { } function)
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.ClrTableFunctionDataAccess, sourcePath, sourcePath,
                    statement.StartLine, statement.StartColumn, DetailText: function));
            }
        }

        private sealed class ClrTableFunctionFinder(Func<string, bool> readsData) : TSqlFragmentVisitor
        {
            public string? Name { get; private set; }

            public override void Visit(SchemaObjectFunctionTableReference node)
            {
                var name = SchemaObjectNameHelper.Qualify(node.SchemaObject);
                if (Name is null && readsData(name))
                {
                    Name = name;
                }
            }
        }

        private const int FirstCompatibilityLevelWithParallelMemoryOptimizedReads = 130;

        private void InspectMemoryOptimizedRead(TSqlStatement statement, TableReference? written, string? procScope)
        {
            if (catalog is null
                || _nativelyCompiled
                || InStatementLimitedToOneDegree(statement)
                || written is NamedTableReference target && Resolve(target) is { IsMemoryOptimized: true }
                || ModelOf(statement, procScope).OptimizerLevelAtLeast(FirstCompatibilityLevelWithParallelMemoryOptimizedReads) != Knowledge.No
                || ReferencedTables(statement).Select(Resolve).FirstOrDefault(table => table is { IsMemoryOptimized: true }) is not { } read)
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                ForcedSerialFindingKind.MemoryOptimizedReadBelowParallelLevel, sourcePath, sourcePath,
                statement.StartLine, statement.StartColumn, DetailText: Annotated(read.QualifiedName, statement, procScope), Confidence: LevelConfidence(statement, procScope)));
        }

        private const int LargestExchangedColumnCount = 2046;

        private void InspectExchangeWidth(QuerySpecification node)
        {
            if (catalog is null
                || node.FromClause is null
                || InStatementLimitedToOneDegree(node))
            {
                return;
            }

            var tables = new List<(string Alias, CatalogTable Table)>();
            if (!CollectTables(node.FromClause.TableReferences, tables))
            {
                return;
            }

            var crossing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in node.SelectElements)
            {
                if (element is SelectStarExpression star)
                {
                    var qualifier = star.Qualifier?.Identifiers[^1].Value;
                    crossing.UnionWith(tables.Where(table => qualifier is null || catalog.IdentifierComparer.Equals(table.Alias, qualifier))
                        .SelectMany(table => table.Table.Columns.Select(column => table.Alias + "." + column.Name)));
                }
                else if (element is SelectScalarExpression { Expression: ColumnReferenceExpression column })
                {
                    crossing.Add(Exchanged(column, tables));
                }
            }

            crossing.UnionWith((node.OrderByClause?.OrderByElements ?? []).Select(sort => sort.Expression).OfType<ColumnReferenceExpression>().Select(column => Exchanged(column, tables)));
            if (crossing.Count <= LargestExchangedColumnCount)
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                ForcedSerialFindingKind.TooManyColumnsForExchange, sourcePath, sourcePath,
                node.StartLine, node.StartColumn, DetailText: crossing.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        private bool CollectTables(IEnumerable<TableReference> references, List<(string Alias, CatalogTable Table)> tables) =>
            references.All(reference => reference switch
            {
                QualifiedJoin join => CollectTables([join.FirstTableReference, join.SecondTableReference], tables),
                NamedTableReference named when catalog!.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { } table =>
                    AddTable(tables, named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value, table),
                _ => false,
            });

        private static bool AddTable(List<(string Alias, CatalogTable Table)> tables, string alias, CatalogTable table)
        {
            tables.Add((alias, table));
            return true;
        }

        private string Exchanged(ColumnReferenceExpression column, List<(string Alias, CatalogTable Table)> tables)
        {
            var parts = column.MultiPartIdentifier.Identifiers;
            var name = parts[^1].Value;
            var alias = parts.Count > 1
                ? parts[^2].Value
                : tables.FirstOrDefault(table => table.Table.FindColumn(name, catalog!.IdentifierComparer) is not null).Alias;
            return alias + "." + name;
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.FromClause is { TableReferences: { Count: > 0 } refs }
                && (refs.Count > 1 || refs[0] is JoinTableReference or JoinParenthesisTableReference)
                && !InStatementLimitedToOneDegree(node))
            {
                var assignments = node.SelectElements.OfType<SelectSetVariable>().ToList();
                var assigned = assignments.Select(a => a.Variable.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var assignment in assignments)
                {
                    var reads = new VariableReadFinder(assigned);
                    assignment.Expression.Accept(reads);
                    var readVariable = assignment.AssignmentKind == AssignmentKind.Equals ? reads.FirstRead : assignment.Variable.Name;
                    if (readVariable is not null)
                    {
                        Findings.Add(new ForcedSerialFinding(
                            ForcedSerialFindingKind.UpdatingWritebackVariable, sourcePath, sourcePath,
                            assignment.StartLine, assignment.StartColumn, DetailText: assignment.Variable.Name,
                            ReadVariable: readVariable));
                    }
                }
            }

            InspectExchangeWidth(node);

            if (node.FromClause is not null)
            {
                if (_queryWithFromDepth == 0)
                {
                    _outermostQueryReadsSystemCatalogView = ReadsSystemCatalogView(node);
                }

                _queryWithFromDepth++;
            }
        }

        public void OnLeaveQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.FromClause is not null)
            {
                _queryWithFromDepth--;
            }
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is null && IntrinsicForcesSerial(node) && (NonParallelizableIntrinsicFunctionNames.Contains(node.FunctionName.Value) || IsSerialSessionContext(node, walker.CurrentProcScope)))
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.NonParallelizableIntrinsic, sourcePath, sourcePath,
                    node.StartLine, node.StartColumn, DetailText: IsSerialSessionContext(node, walker.CurrentProcScope) ? Annotated(node.FunctionName.Value, node, walker.CurrentProcScope) : node.FunctionName.Value,
                    Confidence: IsSerialSessionContext(node, walker.CurrentProcScope) ? LevelConfidence(node, walker.CurrentProcScope) : FindingConfidence.High));
            }
        }

        public void OnEnterGlobalVariableExpression(GlobalVariableExpression node, ModuleWalker walker)
        {
            if (IntrinsicForcesSerial(node) && string.Equals(node.Name, "@@TRANCOUNT", StringComparison.OrdinalIgnoreCase))
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.NonParallelizableIntrinsic, sourcePath, sourcePath,
                    node.StartLine, node.StartColumn, DetailText: "@@TRANCOUNT"));
            }
        }

        private void InspectDataModification(DataModificationSpecification spec, WithCtesAndXmlNamespaces? with)
        {
            if (InStatementLimitedToOneDegree(spec))
            {
                return;
            }

            if (spec.OutputClause is { } output)
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.OutputReturnedToClient, sourcePath, sourcePath,
                    output.StartLine, output.StartColumn, DetailText: SourceText(output)));
            }

            var fromClause = (spec as UpdateDeleteSpecificationBase)?.FromClause;
            if (spec is UpdateSpecification update && WrittenSource(spec.Target, fromClause, with) is NamedTableReference written)
            {
                InspectJsonIndexedColumnWrite(update.SetClauses, written, update);
            }

            if (spec is MergeSpecification { Target: NamedTableReference merged } merge)
            {
                var assignments = merge.ActionClauses.Select(clause => clause.Action).OfType<UpdateMergeAction>().SelectMany(action => action.SetClauses).ToList();
                InspectJsonIndexedColumnWrite(assignments, merged, merge);
            }

            if (!InsertHasNoRowSource(spec)
                && WrittenSource(spec.Target, fromClause, with) is NamedTableReference target
                && catalog?.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(target.SchemaObject))) is { IsMemoryOptimized: true } optimized)
            {
                Findings.Add(new ForcedSerialFinding(
                    ForcedSerialFindingKind.MemoryOptimizedModification, sourcePath, sourcePath,
                    spec.StartLine, spec.StartColumn, DetailText: optimized.QualifiedName));
            }

            InspectSelfReferencingLobChange(spec, fromClause, with);

            var targetVariable = TableVariableName(WrittenSource(spec.Target, fromClause, with));
            var outputVariable = TableVariableName(spec.OutputIntoClause?.IntoTable);
            var variableName = targetVariable ?? outputVariable;
            if (variableName is null || (targetVariable is not null && InsertHasNoRowSource(spec)))
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                ForcedSerialFindingKind.TableVariableModification, sourcePath, sourcePath,
                spec.StartLine, spec.StartColumn, DetailText: variableName));
        }

        private void InspectSelfReferencingLobChange(DataModificationSpecification spec, FromClause? fromClause, WithCtesAndXmlNamespaces? with)
        {
            if (WrittenSource(spec.Target, fromClause, with) is not NamedTableReference target
                || Resolve(target) is not { Kind: CatalogTableKind.Table, IsMemoryOptimized: false } table)
            {
                return;
            }

            var lobColumns = table.Columns.Where(column => HoldsLargeObjects(column.Type)).ToList();
            if (!ChangesLargeObjects(spec, lobColumns))
            {
                return;
            }

            bool Reads(NamedTableReference reference) => Resolve(reference) is { } read && read.QualifiedName == table.QualifiedName;
            var counter = new TableReadCounter(Reads);
            spec.Accept(counter);
            var repeatedTarget = spec.Target is NamedTableReference named && Reads(named) && fromClause is not null && fromClause.TableReferences.Any(source => JoinsDirectly(source, Reads));
            var references = counter.Count - (repeatedTarget ? 1 : 0);
            if (references < 2 && !RewritesLargeObjectsFromEachOther(spec, table, lobColumns))
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                ForcedSerialFindingKind.SelfReferencingLobModification, sourcePath, sourcePath,
                spec.StartLine, spec.StartColumn, DetailText: table.QualifiedName));
        }

        private bool ChangesLargeObjects(DataModificationSpecification spec, List<CatalogColumn> lobColumns) =>
            lobColumns.Count > 0 && spec switch
            {
                DeleteSpecification => true,
                UpdateSpecification update => AssignedColumns(update.SetClauses, lobColumns).Any(),
                MergeSpecification merge => merge.ActionClauses.Any(clause => clause.Action switch
                {
                    DeleteMergeAction => true,
                    UpdateMergeAction update => AssignedColumns(update.SetClauses, lobColumns).Any(),
                    _ => false,
                }),
                _ => false,
            };

        private IEnumerable<AssignmentSetClause> AssignedColumns(IList<SetClause> clauses, List<CatalogColumn> lobColumns) =>
            clauses.OfType<AssignmentSetClause>().Where(set =>
                set.Column is not null && lobColumns.Exists(column => catalog!.IdentifierComparer.Equals(column.Name, set.Column.MultiPartIdentifier.Identifiers[^1].Value)));

        private bool RewritesLargeObjectsFromEachOther(DataModificationSpecification spec, CatalogTable table, List<CatalogColumn> lobColumns)
        {
            if (spec is not UpdateSpecification update)
            {
                return false;
            }

            return AssignedColumns(update.SetClauses, lobColumns).Count(set =>
            {
                var finder = new LobColumnFinder(name => table.Columns.Any(column => HoldsLargeObjects(column.Type) && catalog!.IdentifierComparer.Equals(column.Name, name)));
                set.NewValue.Accept(finder);
                return finder.Found;
            }) > 1;
        }

        private static bool JoinsDirectly(TableReference source, Func<NamedTableReference, bool> matches) => source switch
        {
            NamedTableReference named => matches(named),
            JoinTableReference join => JoinsDirectly(join.FirstTableReference, matches) || JoinsDirectly(join.SecondTableReference, matches),
            JoinParenthesisTableReference parenthesis => JoinsDirectly(parenthesis.Join, matches),
            _ => false,
        };

        private sealed class LobColumnFinder(Func<string, bool> isLargeObject) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ColumnReferenceExpression node) =>
                Found |= node.MultiPartIdentifier is { Identifiers: [.., var last] } && isLargeObject(last.Value);
        }

        private CatalogTable? Resolve(NamedTableReference reference) =>
            catalog?.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(reference.SchemaObject)));

        private static bool HoldsLargeObjects(SqlType? type) =>
            type is { IsMax: true } or { Category: SqlTypeCategory.Xml or SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image };

        private sealed class TableReadCounter(Func<NamedTableReference, bool> matches) : TSqlFragmentVisitor
        {
            public int Count { get; private set; }

            public override void Visit(NamedTableReference node) => Count += matches(node) ? 1 : 0;
        }

        private void InspectJsonIndexedColumnWrite(IList<SetClause> setClauses, NamedTableReference written, TSqlFragment statement)
        {
            if (catalog?.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(written.SchemaObject))) is not { Kind: CatalogTableKind.Table } table)
            {
                return;
            }

            var assigned = setClauses.Select(clause => clause switch
            {
                AssignmentSetClause { Column.MultiPartIdentifier.Identifiers: [.., var column] } => column.Value,
                FunctionCallSetClause { MutatorFunction.CallTarget: MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: [.., var column] } } => column.Value,
                _ => null,
            }).OfType<string>().ToHashSet(catalog.IdentifierComparer);
            var index = table.Indexes.FirstOrDefault(i => i.IsJsonIndex && !i.IsDisabled && i.KeyColumns.Any(assigned.Contains));
            if (index is null)
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                ForcedSerialFindingKind.JsonIndexUpdate, sourcePath, sourcePath,
                statement.StartLine, statement.StartColumn, DetailText: $"{table.QualifiedName}:{index.Name}"));
        }

        private sealed class VariableReadFinder(HashSet<string> names) : TSqlFragmentVisitor
        {
            public string? FirstRead { get; private set; }

            public override void ExplicitVisit(ScalarSubquery node) => _ = node;

            public override void Visit(VariableReference node)
            {
                if (FirstRead is null && names.Contains(node.Name))
                {
                    FirstRead = node.Name;
                }
            }
        }

        private static string SourceText(TSqlFragment fragment) =>
            string.Concat(Enumerable.Range(fragment.FirstTokenIndex, fragment.LastTokenIndex - fragment.FirstTokenIndex + 1).Select(i => fragment.ScriptTokenStream[i].Text));

        private static bool InsertHasNoRowSource(DataModificationSpecification spec)
        {
            if (spec is not InsertSpecification insert)
            {
                return false;
            }

            if (insert.InsertSource is SelectInsertSource select)
            {
                var references = new TableReferenceCounter();
                select.Select.Accept(references);
                return references.Count == 0;
            }

            return true;
        }

        private sealed class TableReferenceCounter : TSqlFragmentVisitor
        {
            public int Count { get; private set; }

            public override void Visit(TSqlFragment fragment)
            {
                if (fragment is TableReference)
                {
                    Count++;
                }
            }
        }

        private static TableReference? WrittenSource(TableReference? target, FromClause? fromClause, WithCtesAndXmlNamespaces? with)
        {
            if (target is not NamedTableReference { SchemaObject: { SchemaIdentifier: null, BaseIdentifier.Value: var name } })
            {
                return target;
            }

            var aliased = fromClause?.TableReferences
                .SelectMany(Leaves)
                .FirstOrDefault(leaf => string.Equals(ExposedName(leaf), name, StringComparison.OrdinalIgnoreCase));
            if (aliased is not null)
            {
                return aliased is QueryDerivedTable derived ? SoleSource(derived.QueryExpression) : aliased;
            }

            var expression = with?.CommonTableExpressions
                .FirstOrDefault(cte => string.Equals(cte.ExpressionName.Value, name, StringComparison.OrdinalIgnoreCase));
            return expression is null ? target : SoleSource(expression.QueryExpression);
        }

        private static IEnumerable<TableReference> Leaves(TableReference tableReference) => tableReference switch
        {
            JoinTableReference join => Leaves(join.FirstTableReference).Concat(Leaves(join.SecondTableReference)),
            JoinParenthesisTableReference parenthesis => Leaves(parenthesis.Join),
            _ => [tableReference],
        };

        private static string? ExposedName(TableReference tableReference) => tableReference switch
        {
            TableReferenceWithAlias { Alias: { } alias } => alias.Value,
            NamedTableReference named => named.SchemaObject.BaseIdentifier.Value,
            _ => null,
        };

        private static TableReference? SoleSource(QueryExpression query) =>
            query is QuerySpecification { FromClause.TableReferences: [var only] } ? only : null;

        private string? TableVariableName(TableReference? tableReference) =>
            tableReference is VariableTableReference variableRef && _tableVariableNames.Contains(variableRef.Variable.Name)
                ? variableRef.Variable.Name
                : null;

        private static bool IsBareTableVariableScan(QueryExpression query) =>
            query is QuerySpecification
            {
                FromClause.TableReferences: [VariableTableReference],
                WhereClause: null,
                GroupByClause: null,
                HavingClause: null,
                TopRowFilter: null,
                OrderByClause: null,
                WindowClause: null,
                UniqueRowFilter: UniqueRowFilter.NotSpecified,
            } spec
            && spec.SelectElements.All(e => e is SelectStarExpression || e is SelectScalarExpression { Expression: ColumnReferenceExpression });

        private static readonly CursorOptionKind[] OptionsThatKeepAReadOnlyCursorFromFastForward =
        [
            CursorOptionKind.Static,
            CursorOptionKind.Keyset,
            CursorOptionKind.Dynamic,
            CursorOptionKind.Scroll,
            CursorOptionKind.Insensitive,
        ];

        private bool IsPlainReadOfBaseTables(SelectStatement select) =>
            catalog is not null
            && select.WithCtesAndXmlNamespaces is null
            && IsPlainRead(select.QueryExpression, catalog);

        private static bool IsPlainRead(QueryExpression query, DatabaseCatalog catalog) =>
            query is QuerySpecification
            {
                FromClause.TableReferences: [var source],
                GroupByClause: null,
                HavingClause: null,
                TopRowFilter: null,
                OrderByClause: null,
                OffsetClause: null,
                WindowClause: null,
                UniqueRowFilter: UniqueRowFilter.NotSpecified or UniqueRowFilter.All,
                ForClause: null or ReadOnlyForClause or UpdateForClause,
            } specification
            && specification.SelectElements.All(e => e is SelectStarExpression || e is SelectScalarExpression { Expression: ColumnReferenceExpression or Literal })
            && !ContainsSubqueryOrCall(specification.WhereClause)
            && JoinsOnlyBaseTables(source, catalog);

        private static bool JoinsOnlyBaseTables(TableReference source, DatabaseCatalog catalog) =>
            source switch
            {
                NamedTableReference named => catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { Kind: CatalogTableKind.Table },
                QualifiedJoin { QualifiedJoinType: QualifiedJoinType.Inner or QualifiedJoinType.LeftOuter } join =>
                    !ContainsSubqueryOrCall(join.SearchCondition)
                    && JoinsOnlyBaseTables(join.FirstTableReference, catalog)
                    && JoinsOnlyBaseTables(join.SecondTableReference, catalog),
                QueryDerivedTable derived => IsPlainRead(derived.QueryExpression, catalog),
                _ => false,
            };

        private static bool ContainsSubqueryOrCall(TSqlFragment? fragment)
        {
            var collector = new SubqueryOrCallCollector();
            fragment?.Accept(collector);
            return collector.Found;
        }

        private sealed class SubqueryOrCallCollector : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(QueryExpression node) => Found = true;

            public override void Visit(FunctionCall node) => Found = true;
        }

        private void InspectCursorDefinition(CursorDefinition definition, string cursorName)
        {
            if (InStatementLimitedToOneDegree(definition.Select)
                || ReadsSystemCatalogView(definition.Select)
                || IsBareTableVariableScan(definition.Select.QueryExpression))
            {
                return;
            }

            var kinds = definition.Options.Select(o => o.OptionKind).ToHashSet();

            var readOnly = kinds.Contains(CursorOptionKind.ReadOnly) || definition.Select.QueryExpression.ForClause is ReadOnlyForClause;
            var fires = kinds.Contains(CursorOptionKind.FastForward)
                || (readOnly && !kinds.Overlaps(OptionsThatKeepAReadOnlyCursorFromFastForward));

            var dynamic = !fires && kinds.Contains(CursorOptionKind.Dynamic) && IsPlainReadOfBaseTables(definition.Select);
            if (!fires && !dynamic)
            {
                return;
            }

            Findings.Add(new ForcedSerialFinding(
                fires ? ForcedSerialFindingKind.FastForwardCursor : ForcedSerialFindingKind.DynamicCursor, sourcePath, sourcePath,
                definition.StartLine, definition.StartColumn, DetailText: cursorName));
        }
    }
}
