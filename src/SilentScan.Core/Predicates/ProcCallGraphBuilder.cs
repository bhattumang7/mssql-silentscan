using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.DynamicSqlValue;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static class ProcCallGraphBuilder
{
    public static ProcCallGraph Build(IEnumerable<SqlParseResult> parseResults, DatabaseCatalog catalog, SkipLedger ledger, IScanStage? stage = null)
    {
        var edges = new List<ProcCallEdge>();
        var spExecuteSqlCallSites = new List<SpExecuteSqlCallSite>();
        foreach (var result in parseResults)
        {
            stage?.Advance(currentItem: result.SourcePath);
            var rule = new Rule(
                catalog, ledger, result.SourcePath,
                SetOptionByStatementResolver.Resolve(result.Fragment, SetOptions.NumericRoundAbort, setting: true));
            var walker = new ModuleWalker(result.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
            result.Fragment.Accept(walker);
            edges.AddRange(rule.Edges);
            spExecuteSqlCallSites.AddRange(rule.SpExecuteSqlCallSites);
        }

        return new ProcCallGraph(edges, spExecuteSqlCallSites, catalog.IdentifierComparer) { DefaultCollation = catalog.DefaultCollation, CompatibilityLevel = catalog.CompatibilityLevel };
    }

    private const string CallGraphConstructKind = "procedure call graph edge";
    private const string SpExecuteSqlName = "sp_executesql";

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private sealed class Rule(
        DatabaseCatalog catalog, SkipLedger ledger, string sourcePath, Dictionary<TSqlStatement, bool> numericRoundAbortByStatement) : IModuleRule
    {
        private bool IsNumericRoundAbortOn(TSqlStatement statement) => numericRoundAbortByStatement.GetValueOrDefault(statement);

        private IList<TSqlStatement>? _currentScopeStatements;

        private readonly Dictionary<string, SqlType?> _variableTypes = new(StringComparer.OrdinalIgnoreCase);

        public List<ProcCallEdge> Edges { get; } = [];

        public List<SpExecuteSqlCallSite> SpExecuteSqlCallSites { get; } = [];

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            foreach (var declaration in node.Declarations)
            {
                _variableTypes[declaration.VariableName.Value] =
                    Parsing.SqlTypeReferenceResolver.Resolve(declaration.DataType, columnCollation: null, catalog.TypeAliases);
            }
        }

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            _currentScopeStatements = FlattenBeginEndBlocks(node.Statements);
            _variableTypes.Clear();
        }

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) =>
            EnterScopedBody(node.StatementList, walker);

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) =>
            LeaveScopedBody();

        public void OnEnterTriggerBody(TriggerStatementBody node, ModuleWalker walker) =>
            EnterScopedBody(node.StatementList, walker);

        public void OnLeaveTriggerBody(TriggerStatementBody node, ModuleWalker walker) =>
            LeaveScopedBody();

        public void OnEnterExecuteStatement(ExecuteStatement node, ModuleWalker walker)
        {
            switch (node.ExecuteSpecification.ExecutableEntity)
            {
                case ExecutableProcedureReference
                {
                    ProcedureReference.ProcedureReference.Name: { } calleeName,
                } procedureReference
                    when !string.Equals(calleeName.BaseIdentifier.Value, SpExecuteSqlName, StringComparison.OrdinalIgnoreCase):
                    VisitProcedureCall(node, procedureReference, calleeName, walker);
                    break;

                case ExecutableProcedureReference { ProcedureReference.ProcedureVariable: { } }:
                    RecordUnresolvableCall(node, "EXEC target is a variable holding the procedure name - resolved dynamically, not statically");
                    break;

                case ExecutableProcedureReference
                {
                    ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value: var spExecutesqlName,
                    Parameters: [{ ParameterValue: { } statementExpression }, ..],
                } spExecuteSqlCall when string.Equals(spExecutesqlName, SpExecuteSqlName, StringComparison.OrdinalIgnoreCase):
                    TryFoldDynamicCall(node, [statementExpression], walker);
                    TryRecordSpExecuteSqlParameterBindings(node, spExecuteSqlCall.Parameters, walker);
                    break;

                case ExecutableProcedureReference
                {
                    ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value: var spExecutesqlName,
                } when string.Equals(spExecutesqlName, SpExecuteSqlName, StringComparison.OrdinalIgnoreCase):
                    RecordUnresolvableCall(node, "EXEC target is sp_executesql - the executed statement text is dynamic, not a statically known procedure");
                    break;

                case ExecutableStringList { Strings.Count: > 0 } stringList:
                    TryFoldDynamicCall(node, [.. stringList.Strings], walker);
                    break;

                case ExecutableStringList:
                    RecordUnresolvableCall(node, "EXEC target is a dynamic SQL string, not a statically known procedure");
                    break;
            }
        }

        private const int DynamicSqlFoldCap = 32;

        private void TryFoldDynamicCall(ExecuteStatement node, IReadOnlyList<ScalarExpression> statementExpressions, ModuleWalker walker)
        {
            var site = new SourceSpan(sourcePath, node.StartLine, node.StartColumn);
            var state = ResolveVariableStateAtCallSite(node, walker);

            SqlTextValue combined = new SqlTextValue.Template([]);
            foreach (var expression in statementExpressions)
            {
                combined = SqlTextValue.Concat(combined, ExpressionEvaluator.Fold(expression, state, sourcePath, DynamicSqlFoldCap, catalog));
            }

            if (SqlTextValue.Widen(combined, DynamicSqlFoldCap, site) is not SqlTextValue.Template widenedTemplate)
            {
                RecordUnresolvableCall(node, "dynamic SQL statement text does not fold to a deterministic literal string - call graph edge not recorded");
                return;
            }

            var assemblies = SqlTextValue.Expand(widenedTemplate, DynamicSqlFoldCap);
            if (assemblies.Count != 1 || SqlTextValue.ContainsHole(assemblies[0]))
            {
                if (!assemblies.All(assembly => CannotContainProcedureCall(assembly, walker)))
                {
                    RecordUnresolvableCall(node, "dynamic SQL statement text does not fold to a single deterministic literal string - call graph edge not recorded");
                }

                return;
            }

            var rendered = TemplateRenderer.Render(assemblies[0]);
            if (!TryParseFoldedStatements(rendered.InnerText, walker, out var innerExecutes))
            {
                RecordUnresolvableCall(node, "dynamic SQL literal does not fold to a single statically named EXEC call");
                return;
            }

            foreach (var innerExecute in innerExecutes)
            {
                if (innerExecute.ExecuteSpecification.ExecutableEntity is not ExecutableProcedureReference
                    {
                        ProcedureReference.ProcedureReference.Name: { } innerCalleeName,
                        ProcedureReference.ProcedureVariable: null,
                    } innerProcedureReference
                    || string.Equals(innerCalleeName.BaseIdentifier.Value, SpExecuteSqlName, StringComparison.OrdinalIgnoreCase))
                {
                    RecordUnresolvableCall(node, "dynamic SQL literal does not fold to a single statically named EXEC call");
                    continue;
                }

                RecordFoldedCallEdge(node, innerProcedureReference, rendered, site, walker);
            }
        }

        private void RecordFoldedCallEdge(ExecuteStatement node, ExecutableProcedureReference innerProcedureReference, RenderedScript rendered, SourceSpan site, ModuleWalker walker)
        {
            var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(innerProcedureReference.ProcedureReference.ProcedureReference.Name));
            if (!catalog.TryGetProcedureParameters(qualifiedName, out var formalParameters))
            {
                if (IsEngineSuppliedProcedure(qualifiedName))
                {
                    return;
                }

                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, CallGraphConstructKind,
                    $"EXEC target '{qualifiedName}' folded from a dynamic SQL string is not a procedure this scan saw declared - call graph edge not recorded");
                return;
            }

            var matched = MatchFoldedArguments(innerProcedureReference.Parameters, formalParameters, rendered.SegmentMap);
            Edges.Add(new ProcCallEdge(walker.CurrentProcScope, qualifiedName, site, matched, IsNumericRoundAbortOn(node)));
        }

        private bool CannotContainProcedureCall(IReadOnlyList<FlatPiece> assembly, ModuleWalker walker) =>
            TryParseFoldedStatements(TemplateRenderer.Render(assembly).InnerText, walker, out var innerExecutes) && innerExecutes.Count == 0;

        private bool TryParseFoldedStatements(string innerText, ModuleWalker walker, out List<ExecuteStatement> executes)
        {
            executes = [];
            var initialQuotedIdentifiers = catalog.ResolveDynamicSqlQuotedIdentifier(walker.CurrentProcScope);
            var parseResult = SqlScriptParser.ParseText(sourcePath, innerText, initialQuotedIdentifiers, catalog.CompatibilityLevel);
            if (parseResult.Errors.Count > 0)
            {
                return false;
            }

            var collector = new ExecuteStatementCollector();
            parseResult.Fragment.Accept(collector);
            executes = collector.Executes;
            return true;
        }

        private sealed class ExecuteStatementCollector : TSqlFragmentVisitor
        {
            public List<ExecuteStatement> Executes { get; } = [];

            public override void ExplicitVisit(ExecuteStatement node) => Executes.Add(node);
        }

        private const string SpExecuteSqlParameterConstructKind = "sp_executesql inline parameter type";
        private const string SpExecuteSqlSyntheticParameterListName = "dbo.__silentscan_sp_executesql_params";

        private void TryRecordSpExecuteSqlParameterBindings(ExecuteStatement node, IList<ExecuteParameter> parameters, ModuleWalker walker)
        {
            if (parameters.Count < 2)
            {
                return;
            }

            if (parameters[1].ParameterValue is not StringLiteral definitionLiteral)
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, SpExecuteSqlParameterConstructKind,
                    "sp_executesql's parameter-definition argument is not a literal string - inline parameter types not statically decidable");
                return;
            }

            if (!TryParseParameterDefinitions(definitionLiteral.Value, out var declaredParameters, out var parameterDefaults))
            {
                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, SpExecuteSqlParameterConstructKind,
                    "sp_executesql's parameter-definition string did not parse as a declared parameter list - inline parameter types not resolved");
                return;
            }

            var byName = declaredParameters.ToDictionary(p => p.Name, catalog.IdentifierComparer);
            var bindings = new List<SpExecuteSqlParameterBinding>();
            var positionalCursor = 0;
            var supplied = new HashSet<string>(catalog.IdentifierComparer);

            for (var i = 2; i < parameters.Count; i++)
            {
                var actual = parameters[i];
                if (ResolveFormalParameter(actual, byName, declaredParameters, ref positionalCursor) is not { } declared)
                {
                    continue;
                }

                supplied.Add(declared.Name);

                var callerVariableName = actual.ParameterValue is VariableReference variableRef ? variableRef.Name : null;
                var callerArgumentType = ScalarExpressionResolver.ResolveScalarType(
                    actual.ParameterValue, [], sourcePath,
                    new ScalarExpressionResolver.ScalarTypeContext(null, catalog.TypeAliases, catalog, _variableTypes));
                var assignmentFlow = callerVariableName is null
                    ? new ScopeVariableFlowTracker.AssignmentFlow(Assigned: true, Approximate: false)
                    : ScopeVariableFlowTracker.WasAssignedBeforeCall(_currentScopeStatements, callerVariableName, node);

                bindings.Add(new SpExecuteSqlParameterBinding(
                    declared.Name, declared.Type, declared.IsOutput, callerVariableName, callerArgumentType,
                    actual.IsOutput, actual.ParameterValue, assignmentFlow.Assigned, assignmentFlow.Approximate));
            }

            foreach (var declared in declaredParameters)
            {
                if (supplied.Contains(declared.Name) || declared.IsOutput || !parameterDefaults.TryGetValue(declared.Name, out var defaultValue))
                {
                    continue;
                }

                var defaultType = ScalarExpressionResolver.ResolveScalarType(
                    defaultValue, [], sourcePath,
                    new ScalarExpressionResolver.ScalarTypeContext(null, catalog.TypeAliases, catalog, _variableTypes));
                bindings.Add(new SpExecuteSqlParameterBinding(
                    declared.Name, declared.Type, DeclaredIsOutput: false, CallerVariableName: null, defaultType,
                    CallSiteHasOutputKeyword: false, defaultValue, CallerVariableWasAssignedBeforeCall: true, CallerFlowApproximate: false));
            }

            if (bindings.Count > 0)
            {
                SpExecuteSqlCallSites.Add(new SpExecuteSqlCallSite(
                    walker.CurrentProcScope, new SourceSpan(sourcePath, node.StartLine, node.StartColumn), bindings, IsNumericRoundAbortOn(node)));
            }
        }

        private bool TryParseParameterDefinitions(
            string definitionText, out List<ProcedureParameterInfo> parameters, out Dictionary<string, ScalarExpression> defaults)
        {
            parameters = [];
            defaults = new Dictionary<string, ScalarExpression>(catalog.IdentifierComparer);
            if (string.IsNullOrWhiteSpace(definitionText))
            {
                return true;
            }

            var syntheticText = $"CREATE PROCEDURE {SpExecuteSqlSyntheticParameterListName} ({definitionText}) AS SELECT 1;";
            var parseResult = SqlScriptParser.ParseText(sourcePath, syntheticText, initialQuotedIdentifiers: true, catalog.CompatibilityLevel);
            if (parseResult.Errors.Count > 0 || parseResult.Fragment is not TSqlScript { Batches: [{ Statements: [CreateProcedureStatement createStatement] }] })
            {
                return false;
            }

            foreach (var parameter in createStatement.Parameters)
            {
                var resolvedType = SqlTypeReferenceResolver.Resolve(parameter.DataType, columnCollation: null, catalog.TypeAliases, unsizedStringOrBinaryDefaultLength: 1);
                parameters.Add(new ProcedureParameterInfo(parameter.VariableName.Value, resolvedType, parameter.Modifier == ParameterModifier.Output));
                if (parameter.Value is Literal defaultLiteral)
                {
                    defaults[parameter.VariableName.Value] = defaultLiteral;
                }
            }

            return true;
        }

        private static ProcedureParameterInfo? ResolveFormalParameter(
            ExecuteParameter actual,
            Dictionary<string, ProcedureParameterInfo> byName,
            IReadOnlyList<ProcedureParameterInfo> formalParameters,
            ref int positionalCursor)
        {
            if (actual.Variable is { } namedFormal)
            {
                return byName.TryGetValue(namedFormal.Name, out var byNameFormal) ? byNameFormal : null;
            }

            if (positionalCursor < formalParameters.Count)
            {
                var formal = formalParameters[positionalCursor];
                positionalCursor++;
                return formal;
            }

            return null;
        }

        private List<ProcCallArgument> MatchFoldedArguments(
            IList<ExecuteParameter> actualParameters, IReadOnlyList<ProcedureParameterInfo> formalParameters, DynamicSqlSegmentMap segmentMap)
        {
            var byName = formalParameters.ToDictionary(p => p.Name, catalog.IdentifierComparer);
            var positionalCursor = 0;
            var matched = new List<ProcCallArgument>(actualParameters.Count);

            foreach (var actual in actualParameters)
            {
                if (ResolveFormalParameter(actual, byName, formalParameters, ref positionalCursor) is not { } formal)
                {
                    continue;
                }

                var literalArgument = ScopeVariableFlowTracker.TryGetDirectLiteralArgument(actual.ParameterValue, sourcePath);
                if (literalArgument is { } rawLiteralArgument)
                {
                    var translated = segmentMap.Map(rawLiteralArgument.StartLine, rawLiteralArgument.StartColumn);
                    literalArgument = rawLiteralArgument with
                    {
                        SourcePath = translated.SourcePath, StartLine = translated.Line, StartColumn = translated.Column,
                    };
                }

                var callerArgumentType = ScalarExpressionResolver.ResolveScalarType(
                    actual.ParameterValue, [], sourcePath, new ScalarExpressionResolver.ScalarTypeContext(null, catalog.TypeAliases, catalog, _variableTypes));
                matched.Add(new ProcCallArgument(
                    formal.Name, formal.Type, formal.IsOutput, CallerVariableName: null, actual.ParameterValue is Literal, literalArgument,
                    callerArgumentType, actual.IsOutput, actual.ParameterValue, CallerVariableWasAssignedBeforeCall: true, CallerFlowApproximate: false));
            }

            return matched;
        }

        private (IList<TSqlStatement>? Statements, Dictionary<ExecuteStatement, Dictionary<string, SqlTextValue>> Captures) _dynamicSqlScopeCache;

        private Dictionary<string, SqlTextValue> ResolveVariableStateAtCallSite(ExecuteStatement callSite, ModuleWalker walker)
        {
            var emptyState = new Dictionary<string, SqlTextValue>(StringComparer.OrdinalIgnoreCase);
            if (_currentScopeStatements is null)
            {
                return emptyState;
            }

            if (!ReferenceEquals(_dynamicSqlScopeCache.Statements, _currentScopeStatements))
            {
                _dynamicSqlScopeCache = (_currentScopeStatements, ComputeDynamicSqlCallSiteStates(walker));
            }

            return _dynamicSqlScopeCache.Captures.TryGetValue(callSite, out var state) ? state : emptyState;
        }

        private sealed class DynamicSqlCallSiteCollector : TSqlFragmentVisitor
        {
            public HashSet<ExecuteStatement> CallSites { get; } = [];

            private static bool IsDynamicSqlFoldTarget(ExecuteStatement node) => node.ExecuteSpecification.ExecutableEntity switch
            {
                ExecutableProcedureReference
                {
                    ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value: var name,
                    Parameters: [{ ParameterValue: { } }, ..],
                } when string.Equals(name, SpExecuteSqlName, StringComparison.OrdinalIgnoreCase) => true,
                ExecutableStringList { Strings.Count: > 0 } => true,
                _ => false,
            };

            public override void ExplicitVisit(ExecuteStatement node)
            {
                if (IsDynamicSqlFoldTarget(node))
                {
                    CallSites.Add(node);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ProcedureStatementBodyBase node)
            {
                _ = node;
            }

            public override void ExplicitVisit(TriggerStatementBody node)
            {
                _ = node;
            }
        }

        private Dictionary<ExecuteStatement, Dictionary<string, SqlTextValue>> ComputeDynamicSqlCallSiteStates(ModuleWalker walker)
        {
            var collector = new DynamicSqlCallSiteCollector();
            foreach (var statement in _currentScopeStatements!)
            {
                statement.Accept(collector);
            }

            var results = new Dictionary<ExecuteStatement, Dictionary<string, SqlTextValue>>();
            if (collector.CallSites.Count == 0)
            {
                return results;
            }

            var declaredTypes = new Dictionary<string, SqlType>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, type) in _variableTypes)
            {
                if (type is not null)
                {
                    declaredTypes[name] = type;
                }
            }

            var context = new TransferContext(
                declaredTypes, sourcePath, DynamicSqlFoldCap, new DynamicSqlScope(walker.CurrentProcScope, TriggerTarget: null),
                Findings: [], Scripts: [], OutputSummaries: [], CallGraph: null, OutputSummaryIndex: null, Catalog: catalog);

            Action<Dictionary<string, SqlTextValue>, bool> CompileLeafCapturingAll(TSqlStatement statement, IReadOnlyList<int> activeGuards)
            {
                var compiled = DynamicSqlTransfer.CompileLeaf(statement, activeGuards, context);
                if (statement is not ExecuteStatement exec || !collector.CallSites.Contains(exec))
                {
                    return compiled;
                }

                return (state, emit) =>
                {
                    if (emit)
                    {
                        results[exec] = new Dictionary<string, SqlTextValue>(state, StringComparer.OrdinalIgnoreCase);
                    }

                    compiled(state, emit);
                };
            }

            var seed = new Dictionary<string, SqlTextValue>(StringComparer.OrdinalIgnoreCase);
            DynamicSqlTransfer.SeedBatchDeclaredVariables(_currentScopeStatements, context, seed);
            new DynamicSqlCfg(sourcePath, DynamicSqlFoldCap, CompileLeafCapturingAll).Solve(_currentScopeStatements, seed);

            return results;
        }

        private void RecordUnresolvableCall(ExecuteStatement node, string reason) =>
            ledger.Record(AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, CallGraphConstructKind, reason);

        private Dictionary<string, SqlType?>? _previousVariableTypes;

        private IList<TSqlStatement>? _previousScopeStatements;

        private void EnterScopedBody(StatementList? statementList, ModuleWalker walker)
        {
            _previousScopeStatements = _currentScopeStatements;
            _previousVariableTypes = new Dictionary<string, SqlType?>(_variableTypes, StringComparer.OrdinalIgnoreCase);

            _variableTypes.Clear();
            if (catalog.TryGetProcedureParameters(walker.CurrentProcScope!, out var ownFormalParameters))
            {
                foreach (var parameter in ownFormalParameters)
                {
                    _variableTypes[parameter.Name] = parameter.Type;
                }
            }

            _currentScopeStatements = FlattenBeginEndBlocks(statementList?.Statements);
        }

        private void LeaveScopedBody()
        {
            _currentScopeStatements = _previousScopeStatements;
            _variableTypes.Clear();
            foreach (var (variableName, variableType) in _previousVariableTypes!)
            {
                _variableTypes[variableName] = variableType;
            }
        }

        private static List<TSqlStatement>? FlattenBeginEndBlocks(IList<TSqlStatement>? statements)
        {
            if (statements is null)
            {
                return null;
            }

            var flattened = new List<TSqlStatement>(statements.Count);
            AppendFlattened(statements, flattened);
            return flattened;
        }

        private static void AppendFlattened(IList<TSqlStatement> statements, List<TSqlStatement> flattened)
        {
            foreach (var statement in statements)
            {
                if (statement is BeginEndBlockStatement block)
                {
                    AppendFlattened(block.StatementList.Statements, flattened);
                }
                else
                {
                    flattened.Add(statement);
                }
            }
        }

        private static readonly HashSet<string> EngineSuppliedProcedureNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "sp_xml_preparedocument", "sp_xml_removedocument", "sp_rename", "sp_getapplock", "sp_releaseapplock",
            "sp_addumpdevice", "sp_dropdevice", "sp_delete_database_backuphistory", "sp_configure", "sp_recompile",
            "sp_refreshview", "sp_refreshsqlmodule", "sp_updatestats", "sp_who", "sp_who2", "sp_help", "sp_helptext",
            "sp_helpindex", "sp_spaceused", "sp_lock", "sp_depends", "sp_tables", "sp_columns", "sp_stored_procedures",
            "sp_addextendedproperty", "sp_updateextendedproperty", "sp_dropextendedproperty", "sp_bindrule",
            "sp_cursoropen", "sp_cursorfetch", "sp_cursorclose", "sp_prepare", "sp_execute", "sp_unprepare",
            "sp_prepexec", "sp_OACreate", "sp_OAMethod", "sp_OAGetProperty", "sp_OASetProperty", "sp_OADestroy",
            "xp_cmdshell", "xp_regread", "xp_regwrite", "xp_sprintf", "xp_fileexist", "xp_dirtree", "xp_msver",
            "xp_instance_regread", "xp_sscanf", "xp_loginconfig",
        };

        private static bool IsEngineSuppliedProcedure(string qualifiedName)
        {
            var separator = qualifiedName.LastIndexOf('.');
            return EngineSuppliedProcedureNames.Contains(separator < 0 ? qualifiedName : qualifiedName[(separator + 1)..]);
        }

        private void VisitProcedureCall(ExecuteStatement node, ExecutableProcedureReference procedureReference, SchemaObjectName calleeName, ModuleWalker walker)
        {
            var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(calleeName));
            if (!catalog.TryGetProcedureParameters(qualifiedName, out var formalParameters))
            {
                if (IsEngineSuppliedProcedure(qualifiedName))
                {
                    return;
                }

                ledger.Record(
                    AnalysisPass.Predicates, sourcePath, node.StartLine, node.StartColumn, CallGraphConstructKind,
                    $"EXEC target '{qualifiedName}' is not a procedure this scan saw declared - call graph edge not recorded");
                return;
            }

            var arguments = MatchArguments(
                procedureReference.Parameters, formalParameters,
                new MatchArgumentsContext(sourcePath, _currentScopeStatements, node, _variableTypes, catalog, qualifiedName, ledger));
            Edges.Add(new ProcCallEdge(
                walker.CurrentProcScope, qualifiedName, new SourceSpan(sourcePath, node.StartLine, node.StartColumn), arguments,
                IsNumericRoundAbortOn(node)));
        }

        private readonly record struct MatchArgumentsContext(
            string SourcePath,
            IList<TSqlStatement>? CurrentScopeStatements,
            ExecuteStatement CallSite,
            IReadOnlyDictionary<string, SqlType?> VariableTypes,
            DatabaseCatalog Catalog,
            string QualifiedCalleeName,
            SkipLedger Ledger);

        private static List<ProcCallArgument> MatchArguments(
            IList<ExecuteParameter> actualParameters, IReadOnlyList<ProcedureParameterInfo> formalParameters, MatchArgumentsContext context)
        {
            var byName = formalParameters.ToDictionary(p => p.Name, context.Catalog.IdentifierComparer);
            var positionalCursor = 0;
            var matched = new List<ProcCallArgument>(actualParameters.Count);

            foreach (var actual in actualParameters)
            {
                ProcedureParameterInfo? formal = null;
                if (actual.Variable is { } namedFormal && byName.TryGetValue(namedFormal.Name, out var byNameFormal))
                {
                    formal = byNameFormal;
                }
                else if (actual.Variable is null && positionalCursor < formalParameters.Count)
                {
                    formal = formalParameters[positionalCursor];
                    positionalCursor++;
                }

                if (formal is null)
                {
                    var reason = actual.Variable is { } unmatchedName
                        ? $"argument '{unmatchedName.Name}' does not match any declared parameter of '{context.QualifiedCalleeName}' - argument not matched to a formal parameter"
                        : $"positional argument does not match any declared parameter of '{context.QualifiedCalleeName}' - argument not matched to a formal parameter";
                    context.Ledger.Record(AnalysisPass.Predicates, context.SourcePath, actual.StartLine, actual.StartColumn, CallGraphConstructKind, reason);
                    continue;
                }

                var callerVariableName = actual.ParameterValue is VariableReference variableRef ? variableRef.Name : null;
                var literalArgument = ScopeVariableFlowTracker.TryGetDirectLiteralArgument(actual.ParameterValue, context.SourcePath)
                    ?? ScopeVariableFlowTracker.ResolvePropagatedLiteral(callerVariableName, context.CurrentScopeStatements, context.SourcePath, context.CallSite);
                var callerArgumentType = ScalarExpressionResolver.ResolveScalarType(
                    actual.ParameterValue, [], context.SourcePath,
                    new ScalarExpressionResolver.ScalarTypeContext(null, context.Catalog.TypeAliases, context.Catalog, context.VariableTypes));
                var assignmentFlow = callerVariableName is null
                    ? new ScopeVariableFlowTracker.AssignmentFlow(Assigned: true, Approximate: false)
                    : ScopeVariableFlowTracker.WasAssignedBeforeCall(context.CurrentScopeStatements, callerVariableName, context.CallSite);
                matched.Add(new ProcCallArgument(
                    formal.Name, formal.Type, formal.IsOutput, callerVariableName, actual.ParameterValue is Literal, literalArgument,
                    callerArgumentType, actual.IsOutput, actual.ParameterValue, assignmentFlow.Assigned, assignmentFlow.Approximate,
                    formal.TableTypeQualifiedName));
            }

            return matched;
        }
    }
}
