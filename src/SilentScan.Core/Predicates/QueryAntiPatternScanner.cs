using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class QueryAntiPatternScanner
{
    private static readonly HashSet<string> CountStarFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "COUNT_BIG",
    };

    public static IReadOnlyList<QueryAntiPatternFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var cteNameCollector = new Rule.CteNameCollector(catalog.IdentifierComparer);
        parseResult.Fragment.Accept(cteNameCollector);
        var estimateSensitiveFromClauses = new EstimateSensitiveFromClauseCollector();
        parseResult.Fragment.Accept(estimateSensitiveFromClauses);
        var moduleDetector = new Rule.ModuleBodyDetector();
        parseResult.Fragment.Accept(moduleDetector);
        return new Rule(parseResult.SourcePath, catalog, cteNameCollector.Names, estimateSensitiveFromClauses.FromClauses, moduleDetector.Found);
    }

    internal static IReadOnlyList<QueryAntiPatternFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(
        string sourcePath, DatabaseCatalog catalog, HashSet<string> cteNames, HashSet<FromClause> estimateSensitiveFromClauses, bool insideModule) : IModuleRule
    {
        public List<QueryAntiPatternFinding> Findings { get; } = [];

        private readonly HashSet<BooleanComparisonExpression> _confirmedChecksumComparisons = [];

        private readonly VariableTypeTracker _variables = new(catalog);

        private void InspectGroupByAll(QuerySpecification node)
        {
            if (node is not { WhereClause: not null, GroupByClause.All: true, FromClause.TableReferences: [NamedTableReference named] }
                || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is not { Kind: CatalogTableKind.Table } table)
            {
                return;
            }

            Findings.Add(new QueryAntiPatternFinding(
                QueryAntiPatternFindingKind.GroupByAllRereads, sourcePath,
                node.GroupByClause.StartLine, node.GroupByClause.StartColumn,
                $"GROUP BY ALL beside a WHERE clause reads '{table.QualifiedName}' twice.",
                FindingConfidence.High,
                TableQualifiedName: table.QualifiedName));
        }

        public void OnEnterDeclareCursorStatement(DeclareCursorStatement node, ModuleWalker walker) =>
            InspectCursorModel(node.CursorDefinition, node.Name.Value);

        public void OnEnterSetVariableStatement(SetVariableStatement node, ModuleWalker walker)
        {
            if (node.CursorDefinition is not null)
            {
                InspectCursorModel(node.CursorDefinition, node.Variable.Name);
            }
        }

        private void InspectCursorModel(CursorDefinition definition, string cursorName)
        {
            var found = CursorModelDowngrade.Find(definition, catalog);
            if (found is not { } downgrade)
            {
                return;
            }

            Findings.Add(new QueryAntiPatternFinding(
                QueryAntiPatternFindingKind.CursorModelDowngraded, sourcePath,
                definition.StartLine, definition.StartColumn,
                $"Cursor '{cursorName}' is declared {downgrade.Declared} but the query contains {downgrade.Reason}, so the engine creates a {downgrade.Becomes} instead.",
                FindingConfidence.High,
                CursorName: cursorName,
                CursorBecomes: downgrade.Becomes.Split(' ')[0]));
        }

        public void OnEnterBooleanBinaryExpression(BooleanBinaryExpression node, ModuleWalker walker)
        {
            if (node.BinaryExpressionType != BooleanBinaryExpressionType.And)
            {
                return;
            }

            var conjuncts = Conjuncts(node).OfType<BooleanComparisonExpression>().ToList();
            foreach (var comparison in conjuncts)
            {
                if (ChecksumArguments(comparison) is { } arguments
                    && conjuncts.Any(other => other.ComparisonType == BooleanComparisonType.Equals
                        && ComparesTexts(other, arguments.First, arguments.Second)))
                {
                    _confirmedChecksumComparisons.Add(comparison);
                }
            }
        }

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (node.ComparisonType is not (BooleanComparisonType.Equals
                    or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)
                || _confirmedChecksumComparisons.Contains(node)
                || ChecksumArguments(node) is null
                || CannotCollide(node, walker))
            {
                return;
            }

            var function = ((FunctionCall)WithoutParentheses(node.FirstExpression)).FunctionName.Value.ToUpperInvariant();
            Findings.Add(new QueryAntiPatternFinding(
                QueryAntiPatternFindingKind.ChecksumComparison, sourcePath, node.StartLine, node.StartColumn,
                $"{function} results are compared in place of the values - different values can produce the same {function}, so they are silently treated as equal.",
                FindingConfidence.High));
        }

        private bool CannotCollide(BooleanComparisonExpression comparison, ModuleWalker walker)
        {
            var first = (FunctionCall)WithoutParentheses(comparison.FirstExpression);
            var second = (FunctionCall)WithoutParentheses(comparison.SecondExpression);
            return first.FunctionName.Value.Equals(second.FunctionName.Value, StringComparison.OrdinalIgnoreCase)
                && first.Parameters.Count == 1
                && second.Parameters.Count == 1
                && CollisionFreeType(first.Parameters[0], walker) is { } firstType
                && CollisionFreeType(second.Parameters[0], walker) == firstType;
        }

        private SqlTypeCategory? CollisionFreeType(ScalarExpression argument, ModuleWalker walker)
        {
            var (type, isNotNull) = WithoutParentheses(argument) switch
            {
                ColumnReferenceExpression column => ColumnTypeAndNullability(column, walker),
                VariableReference variable => (_variables.Find(variable.Name), false),
                _ => (null, false),
            };

            return type?.Category switch
            {
                SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt => type.Category,
                SqlTypeCategory.Int when isNotNull => type.Category,
                _ => null,
            };
        }

        private static (SqlType? Type, bool IsNotNull) ColumnTypeAndNullability(ColumnReferenceExpression column, ModuleWalker walker)
        {
            var scopeChain = walker.CurrentScopeChain();
            return (walker.ResolveCatalogColumn(column, scopeChain)?.Column.Type, walker.ResolveColumnFacts(column, scopeChain).IsNotNull == true);
        }

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            _variables.OnEnterDeclareVariableStatement(node, walker);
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

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) =>
            _variables.OnLeaveProcedureOrFunctionBody(node, walker);

        private sealed class VariableTypeTracker(DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog)
        {
            public SqlType? Find(string name) => VariableTypes.GetValueOrDefault(name);
        }

        private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression expression) => expression switch
        {
            BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } both =>
                Conjuncts(both.FirstExpression).Concat(Conjuncts(both.SecondExpression)),
            BooleanParenthesisExpression parenthesis => Conjuncts(parenthesis.Expression),
            _ => [expression],
        };

        private static ScalarExpression WithoutParentheses(ScalarExpression expression) =>
            expression is ParenthesisExpression parenthesis ? WithoutParentheses(parenthesis.Expression) : expression;

        private static (string First, string Second)? ChecksumArguments(BooleanComparisonExpression comparison) =>
            ChecksumArgument(comparison.FirstExpression) is { } first && ChecksumArgument(comparison.SecondExpression) is { } second
                && !first.Equals(second, StringComparison.OrdinalIgnoreCase)
                ? (first, second)
                : null;

        private static string? ChecksumArgument(ScalarExpression expression) =>
            WithoutParentheses(expression) is FunctionCall { CallTarget: null, Parameters.Count: > 0 } call
                && (call.FunctionName.Value.Equals("CHECKSUM", StringComparison.OrdinalIgnoreCase)
                    || call.FunctionName.Value.Equals("BINARY_CHECKSUM", StringComparison.OrdinalIgnoreCase))
                ? string.Join(",", call.Parameters.Select(TextOf))
                : null;

        private static bool ComparesTexts(BooleanComparisonExpression comparison, string first, string second)
        {
            var left = TextOf(comparison.FirstExpression);
            var right = TextOf(comparison.SecondExpression);
            return left.Equals(first, StringComparison.OrdinalIgnoreCase) && right.Equals(second, StringComparison.OrdinalIgnoreCase)
                || left.Equals(second, StringComparison.OrdinalIgnoreCase) && right.Equals(first, StringComparison.OrdinalIgnoreCase);
        }

        private static string TextOf(TSqlFragment fragment) =>
            string.Concat(fragment.ScriptTokenStream
                .Skip(fragment.FirstTokenIndex)
                .Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
                .Where(token => token.TokenType != TSqlTokenType.WhiteSpace)
                .Select(token => token.Text));

        private TSqlBatch? _currentBatch;
        private readonly HashSet<string> _tableVariableNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _tableValuedParameterNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _scalarParameterNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Stack<PspStatement> _hintedStatements = new();

        private readonly HashSet<string> _outputParameterNames = new(StringComparer.OrdinalIgnoreCase);

        private bool _inFunctionBody;

        private bool _moduleExcludedFromPlanVariants;

        private sealed record PspEligibility(List<string> Unknowns, List<string> Predicates);

        private sealed class PspStatement(StatementWithCtesAndXmlNamespaces statement, StatementOptimizerModel model, bool takesPlanVariants)
        {
            public StatementWithCtesAndXmlNamespaces Statement { get; } = statement;

            public StatementOptimizerModel Model { get; } = model;

            public bool TakesPlanVariants { get; } = takesPlanVariants;

            public List<PspCandidate> Candidates { get; } = [];

            public List<VariableTableReference> TableVariableReads { get; } = [];
        }

        private readonly HashSet<QuerySpecification> _queriesWithoutPlanVariants = [];

        private bool TakesPlanVariants(StatementWithCtesAndXmlNamespaces statement, StatementOptimizerModel model) =>
            !StatementHints.DisablesParameterSniffing(model.EffectiveHints)
            && !(statement is SelectStatement { QueryExpression: QuerySpecification query } && _queriesWithoutPlanVariants.Contains(query));

        private bool IsTableVariable(string name) => _tableVariableNames.Contains(name) || _tableValuedParameterNames.Contains(name);

        private bool UsesLocalVariable(TSqlFragment statement)
        {
            var collector = new VariableNameCollector();
            statement.Accept(collector);
            return collector.Names.Any(name => !_scalarParameterNames.Contains(name) && !IsTableVariable(name));
        }

        private sealed class VariableNameCollector : TSqlFragmentVisitor
        {
            public List<string> Names { get; } = [];

            public override void Visit(VariableReference node) => Names.Add(node.Name);
        }

        private static string? AliasOf(TableReference reference) =>
            reference is NamedTableReference named ? Common.SchemaObjectNameHelper.AliasOf(named) : null;

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _variables.OnEnterProcedureOrFunctionBody(node, walker);
            _tableVariableNames.Clear();
            _tableValuedParameterNames.Clear();
            _inTableFunction = false;
            _inFunctionBody = node is FunctionStatementBody;
            _moduleExcludedFromPlanVariants = node switch
            {
                ProcedureStatementBody procedureBody => procedureBody.IsForReplication
                    || procedureBody.Options.Any(option => option.OptionKind is ProcedureOptionKind.Recompile or ProcedureOptionKind.NativeCompilation),
                FunctionStatementBody functionBody => functionBody.Options.Any(option => option.OptionKind == FunctionOptionKind.NativeCompilation),
                _ => false,
            };
            _outputParameterNames.Clear();
            foreach (var parameter in node.Parameters.Where(parameter => parameter.Modifier == ParameterModifier.Output))
            {
                _outputParameterNames.Add(parameter.VariableName.Value);
            }

            if (node is FunctionStatementBody { ReturnType: TableValuedFunctionReturnType returned })
            {
                _inTableFunction = true;
                _tableVariableNames.Add(returned.DeclareTableVariableBody.VariableName.Value);
            }

            InspectTableValuedParameters(node.Parameters);
            if (node is ProcedureStatementBody procedure && !procedure.Options.Any(option => option.OptionKind == ProcedureOptionKind.Recompile))
            {
                InspectTempTableCaching(procedure.StatementList);
            }
        }

        public void OnEnterTriggerBody(TriggerStatementBody node, ModuleWalker walker) => InspectTempTableCaching(node.StatementList);

        private void InspectTempTableCaching(StatementList? body)
        {
            if (body is null)
            {
                return;
            }

            foreach (var hit in TempTableCacheDetector.Detect(body))
            {
                Findings.Add(new QueryAntiPatternFinding(
                    QueryAntiPatternFindingKind.TempTableCacheDefeatedByDdl, sourcePath,
                    hit.Second.StartLine, hit.Second.StartColumn,
                    $"'{hit.Name}' is changed by CREATE INDEX or ALTER TABLE after CREATE TABLE, so it is dropped and created again on every execution instead of being cached.",
                    FindingConfidence.High,
                    TableQualifiedName: hit.Name));
            }
        }

        public void OnEnterDeclareTableVariableStatement(DeclareTableVariableStatement node, ModuleWalker walker) =>
            _tableVariableNames.Add(node.Body.VariableName.Value);

        private readonly Stack<StatementOptimizerModel> _statementModels = new();

        private OptimizerEnvironment? _environment;

        private bool _inTableFunction;

        private int? StatementCompatibilityLevel =>
            _statementModels.TryPeek(out var model) ? model.PreOptimizerLevel : catalog.CompatibilityLevel;

        private bool TableVariableEstimateIsFixed(int? level, bool deferredCompilationHintedOff, bool deferredCompilationHintedOn)
        {
            if (level is null)
            {
                return false;
            }

            if (_statementModels.TryPeek(out var model))
            {
                if (model.PinTraceFlagActive(11033) == Knowledge.Yes)
                {
                    return true;
                }

                if (model.PinTraceFlagActive(11034) == Knowledge.Yes)
                {
                    return false;
                }
            }
            else
            {
                var envModel = (_environment ??= OptimizerEnvironment.From(catalog)).ForStatement([]);
                if (envModel.PinTraceFlagActive(11033) == Knowledge.Yes)
                {
                    return true;
                }

                if (envModel.PinTraceFlagActive(11034) == Knowledge.Yes)
                {
                    return false;
                }
            }

            return DeferredCompilationIsSwitchedOff(deferredCompilationHintedOff)
                || (!deferredCompilationHintedOn && (level < 150 || _inTableFunction));
        }

        private readonly Dictionary<StatementWithCtesAndXmlNamespaces, bool> _statementsReadingTableValuedParameter = [];

        private bool CurrentStatementReadsTableValuedParameter()
        {
            if (_tableValuedParameterNames.Count == 0 || !_hintedStatements.TryPeek(out var frame))
            {
                return false;
            }

            if (!_statementsReadingTableValuedParameter.TryGetValue(frame.Statement, out var reads))
            {
                reads = ReadsTableValuedParameter(frame.Statement);
                _statementsReadingTableValuedParameter[frame.Statement] = reads;
            }

            return reads;
        }

        private bool ReadsTableValuedParameter(TSqlFragment statement)
        {
            var collector = new TableVariableReadCollector();
            statement.Accept(collector);
            return collector.Names.Any(_tableValuedParameterNames.Contains);
        }

        private sealed class TableVariableReadCollector : TSqlFragmentVisitor
        {
            public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

            public override void ExplicitVisit(VariableTableReference node) => Names.Add(node.Variable.Name);
        }

        private bool DeferredCompilationIsSwitchedOff(bool deferredCompilationHintedOff) =>
            deferredCompilationHintedOff || catalog.IsScopedConfigurationDisabled("DEFERRED_COMPILATION_TV");

        private int _deferredCompilationHintedOffDepth;

        private int _deferredCompilationHintedOnDepth;

        private static bool HintsDeferredCompilationOff(StatementOptimizerModel model) =>
            model.PinHintActive("DISABLE_DEFERRED_COMPILATION_TV");

        private static bool HintsDeferredCompilationOn(StatementWithCtesAndXmlNamespaces statement) =>
            StatementHints.UsesHint(statement.OptimizerHints, "FORCE_DEFERRED_COMPILATION_TV");

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            foreach (var tableReference in node.TableReferences)
            {
                foreach (var variableRef in CollectVariableTableReferences(tableReference))
                {
                    InspectLowCompatEstimate(node, variableRef);
                    InspectTableVariablePspSkip(variableRef);
                }

                foreach (var named in CollectNamedTableReferences(tableReference))
                {
                    InspectUnqualifiedReference(named);
                }
            }
        }

        private void InspectLowCompatEstimate(FromClause node, VariableTableReference variableRef)
        {
            if (_recompileStatementDepth != 0
                || !estimateSensitiveFromClauses.Contains(node)
                || !_tableVariableNames.Contains(variableRef.Variable.Name)
                || StatementCompatibilityLevel is not { } level)
            {
                return;
            }

            var fixedEstimate = TableVariableEstimateIsFixed(level, _deferredCompilationHintedOffDepth > 0, _deferredCompilationHintedOnDepth > 0);
            var endedByParameter = !fixedEstimate && CurrentStatementReadsTableValuedParameter();
            if (!fixedEstimate && !endedByParameter)
            {
                return;
            }

            if (endedByParameter)
            {
                Findings.Add(new QueryAntiPatternFinding(
                    QueryAntiPatternFindingKind.TableVariableLowCompatEstimate,
                    sourcePath,
                    variableRef.StartLine, variableRef.StartColumn,
                    $"{variableRef.Variable.Name} (the statement also reads a table-valued parameter, which ends deferred compilation of its table variables)",
                    FindingConfidence.High));
                return;
            }

            var onlyBecauseOfTheFunction = _inTableFunction && level >= 150
                && _deferredCompilationHintedOffDepth == 0 && !DeferredCompilationIsSwitchedOff(false);
            var switchedOff = _deferredCompilationHintedOffDepth > 0
                ? "the statement's hint switches deferred compilation of table variables off"
                : "deferred compilation of table variables is switched off for the database";
            var reason = level < 150 && _deferredCompilationHintedOnDepth == 0 ? $"connected compatibility level {level}, below 150" : switchedOff;
            Findings.Add(new QueryAntiPatternFinding(
                onlyBecauseOfTheFunction
                    ? QueryAntiPatternFindingKind.TableVariableInFunctionEstimate
                    : QueryAntiPatternFindingKind.TableVariableLowCompatEstimate,
                sourcePath,
                variableRef.StartLine, variableRef.StartColumn,
                onlyBecauseOfTheFunction
                    ? $"{variableRef.Variable.Name} (a table function does not defer compilation of its table variables)"
                    : $"{variableRef.Variable.Name} ({reason})",
                FindingConfidence.High));
        }

        private void InspectTableVariablePspSkip(VariableTableReference variableRef)
        {
            if (IsTableVariable(variableRef.Variable.Name) && _hintedStatements.TryPeek(out var statement))
            {
                statement.TableVariableReads.Add(variableRef);
            }
        }

        private void CollectPspCandidates(IEnumerable<BooleanExpression> conjuncts, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_hintedStatements.TryPeek(out var statement))
            {
                statement.Candidates.AddRange(ParameterSensitivePlanEligibility.CollectCandidates(
                    conjuncts, scopeChain, walker, name => _variables.Find(name), _scalarParameterNames));
            }
        }

        private void ReportTableVariablesThatCostAPlanVariant(PspStatement frame)
        {
            if (frame.TableVariableReads.Count == 0 || EvaluatePspEligibility(frame) is not { } eligibility)
            {
                return;
            }

            foreach (var variableRef in frame.TableVariableReads)
            {
                Findings.Add(new QueryAntiPatternFinding(
                    QueryAntiPatternFindingKind.TableVariablePspSkip, sourcePath,
                    variableRef.StartLine, variableRef.StartColumn,
                    DescribePspSkip(variableRef.Variable.Name, eligibility),
                    FindingConfidence.Low));
            }
        }

        private static string DescribePspSkip(string variableName, PspEligibility eligibility)
        {
            var text = $"{variableName}: reading this table variable keeps the statement out of parameter sensitive plan optimization, which would otherwise apply to its equality on a parameter; ";
            text += eligibility.Predicates.Count == 0
                ? "it only costs a better plan where the column's values are skewed, which a scan cannot see"
                : $"the histogram is skewed enough for plan variants on {string.Join(" and ", eligibility.Predicates)}";
            return eligibility.Unknowns.Count == 0 ? text + "." : $"{text}. Not known to this scan: {string.Join(", ", eligibility.Unknowns)}.";
        }

        private PspEligibility? EvaluatePspEligibility(PspStatement frame)
        {
            var statement = frame.Statement;
            var model = frame.Model;
            var unknowns = new List<string>();
            if (!frame.TakesPlanVariants || _inFunctionBody || _moduleExcludedFromPlanVariants
                || !StatementKindIsEligible(statement)
                || ParameterSensitivePlanEligibility.DatabaseGetsNoPlanVariants(catalog.CurrentDatabaseName, model.OptimizerLevelAtLeast(ParameterSensitivePlanEligibility.DataModificationLevel) == Knowledge.Yes)
                || catalog.IsScopedConfigurationDisabled("PARAMETER_SNIFFING")
                || catalog.IsScopedConfigurationDisabled("PARAMETER_SENSITIVE_PLAN_OPTIMIZATION")
                || HintsOutOfPsp(model)
                || UsesLocalVariable(statement)
                || ReferencesOutputParameter(statement)
                || ContainsConstructWithoutPsp(statement))
            {
                return null;
            }

            switch (model.PinTraceFlagActive(ParameterSensitivePlanEligibility.DisableParameterSniffingTraceFlag))
            {
                case Knowledge.Yes:
                    return null;
                case Knowledge.Unknown:
                    unknowns.Add("whether trace flag 4136 is on");
                    break;
            }

            var requiredLevel = statement is SelectStatement ? ParameterSensitivePlanEligibility.SelectLevel : ParameterSensitivePlanEligibility.DataModificationLevel;
            switch (model.OptimizerLevelAtLeast(requiredLevel))
            {
                case Knowledge.No:
                    return null;
                case Knowledge.Unknown:
                    unknowns.Add("the compatibility level the statement is optimized at");
                    break;
            }

            if (!model.HintsCertain)
            {
                unknowns.Add("the hints of a plan guide or Query Store hint that may apply to the statement");
            }

            var best = Knowledge.No;
            var candidateUnknowns = new List<string>();
            var skewed = new List<(PspCandidate Candidate, PspSkew Skew)>();
            foreach (var candidate in frame.Candidates)
            {
                var (verdict, reasons, skew) = JudgeCandidate(candidate, model);
                if (verdict != Knowledge.No && skew.Skewed == Knowledge.Yes)
                {
                    skewed.Add((candidate, skew));
                }

                if (verdict == Knowledge.Yes && best != Knowledge.Yes)
                {
                    best = Knowledge.Yes;
                    candidateUnknowns = reasons;
                }

                if (verdict == Knowledge.Unknown && best == Knowledge.No)
                {
                    best = Knowledge.Unknown;
                    candidateUnknowns = reasons;
                }
            }

            if (best == Knowledge.No)
            {
                return null;
            }

            unknowns.AddRange(candidateUnknowns);
            return new PspEligibility(unknowns, DispatcherPredicates(skewed, model));
        }

        private List<string> DispatcherPredicates(List<(PspCandidate Candidate, PspSkew Skew)> skewed, StatementOptimizerModel model)
        {
            var onePerColumn = model.OptimizerLevelAtLeast(ParameterSensitivePlanEligibility.DataModificationLevel) == Knowledge.Yes;
            return skewed
                .DistinctBy(entry => onePerColumn ? $"{entry.Candidate.TableQualifiedName}.{entry.Candidate.Column.Name}" : entry.Candidate.TableQualifiedName, catalog.IdentifierComparer)
                .OrderByDescending(entry => Math.Log2(entry.Skew.Ratio))
                .ThenByDescending(entry => ColumnOrdinal(entry.Candidate))
                .Take(ParameterSensitiveSkew.PredicateLimit)
                .Select(entry => Describe(entry.Candidate, entry.Skew))
                .ToList();
        }

        private int ColumnOrdinal(PspCandidate candidate) =>
            catalog.Find(candidate.TableQualifiedName)?.Columns.TakeWhile(column => !catalog.IdentifierComparer.Equals(column.Name, candidate.Column.Name)).Count() ?? 0;

        private static string Describe(PspCandidate candidate, PspSkew skew)
        {
            var predicate = $"{candidate.TableQualifiedName}.{candidate.Column.Name} = {candidate.ParameterName}";
            return skew.Boundaries is { } boundaries
                ? string.Create(CultureInfo.InvariantCulture, $"{predicate} (low boundary {boundaries.Low}, high boundary {boundaries.High})")
                : predicate;
        }

        private (Knowledge Verdict, List<string> Unknowns, PspSkew Skew) JudgeCandidate(PspCandidate candidate, StatementOptimizerModel model)
        {
            var unknowns = new List<string>();
            var unjudged = new PspSkew(Knowledge.Unknown, 0.0, null);
            if (StatementHints.BlocksPlanVariants(model.EffectiveHints, candidate.ParameterName))
            {
                return (Knowledge.No, unknowns, unjudged);
            }

            var table = catalog.Find(candidate.TableQualifiedName);
            if (table is not { Kind: CatalogTableKind.Table })
            {
                return (Knowledge.No, unknowns, unjudged);
            }

            var skew = ParameterSensitivePlanEligibility.Skew(table, candidate.Column.Name, catalog.IdentifierComparer, model.UsesLegacyEstimator);
            if (candidate.UnderDisjunction && model.OptimizerLevelAtLeast(ParameterSensitivePlanEligibility.DataModificationLevel) != Knowledge.No)
            {
                unknowns.Add($"whether the OR around the equality on {candidate.ParameterName} keeps enough rows for plan variants at compatibility level 170");
                skew = unjudged;
            }

            var checks = new (Knowledge Result, string Unknown)[]
            {
                (ParameterSensitivePlanEligibility.ParameterIsEligible(candidate.ParameterType), $"the type of {candidate.ParameterName}"),
                (ParameterSensitivePlanEligibility.TypesAreCompatible(candidate.Column.Type, candidate.ParameterType), $"whether {candidate.ParameterName} converts the column"),
                (ParameterSensitivePlanEligibility.HasStatistics(catalog, table, candidate.Column.Name), $"whether {candidate.Column.Name} has statistics"),
                (ParameterSensitivePlanEligibility.ReachesTheRowFloor(table), $"the row count of {table.QualifiedName}"),
            };

            if (skew.Skewed == Knowledge.No || checks.Any(check => check.Result == Knowledge.No))
            {
                return (Knowledge.No, unknowns, skew);
            }

            unknowns.AddRange(checks.Where(check => check.Result == Knowledge.Unknown).Select(check => check.Unknown));
            return (unknowns.Count == 0 ? Knowledge.Yes : Knowledge.Unknown, unknowns, skew);
        }

        private static bool StatementKindIsEligible(StatementWithCtesAndXmlNamespaces statement) => statement switch
        {
            SelectStatement select => select.Into is null,
            InsertStatement insert => insert.InsertSpecification.InsertSource is not ExecuteInsertSource,
            _ => true,
        };

        private static bool HintsOutOfPsp(StatementOptimizerModel model) =>
            model.EffectiveHints.Any(hint => hint.HintKind == OptimizerHintKind.Recompile)
            || model.PinHintActive("DISABLE_PARAMETER_SENSITIVE_PLAN")
            || model.PinTraceFlagActive(ParameterSensitivePlanEligibility.DisableParameterSniffingTraceFlag) == Knowledge.Yes;

        private bool ReferencesOutputParameter(TSqlFragment statement)
        {
            var collector = new VariableNameCollector();
            statement.Accept(collector);
            return collector.Names.Any(_outputParameterNames.Contains);
        }

        private bool ContainsConstructWithoutPsp(TSqlFragment statement)
        {
            var finder = new ConstructWithoutPspFinder(catalog);
            statement.Accept(finder);
            return finder.Found;
        }

        private sealed class ConstructWithoutPspFinder(DatabaseCatalog catalog) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(TSqlStatement node) => Found |= ParameterSensitivePlanEligibility.StatementTooLargeForPlanVariants(node);

            public override void Visit(NamedTableReference node) =>
                Found |= node.SchemaObject.ServerIdentifier is not null;

            public override void Visit(OpenQueryTableReference node) => Found = true;

            public override void Visit(OpenRowsetTableReference node) => Found = true;

            public override void Visit(AdHocTableReference node) => Found = true;

            public override void Visit(BulkOpenRowset node) => Found = true;

            public override void Visit(InternalOpenRowset node) => Found = true;

            public override void Visit(FullTextPredicate node) => Found = true;

            public override void Visit(FullTextTableReference node) => Found = true;

            public override void Visit(SchemaObjectFunctionTableReference node) =>
                Found |= !(catalog.TryGetTableValuedFunctionKind(SchemaObjectNameHelper.Qualify(node.SchemaObject), out var kind) && kind == TableValuedFunctionKind.Inline);
        }

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            EnterStatementHints(node, walker);

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            LeaveStatementHints(node);

        public void OnLeaveInsertStatementScope(InsertStatement node, ModuleWalker walker) =>
            LeaveStatementHints(node);

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            LeaveStatementHints(node);

        public void OnLeaveDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            LeaveStatementHints(node);

        public void OnLeaveMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            LeaveStatementHints(node);

        private int _recompileStatementDepth;

        private HashSet<string> _createdTempTables = new(StringComparer.OrdinalIgnoreCase);

        private bool SeesRealRowCount(StatementWithCtesAndXmlNamespaces statement) =>
            HasOptionRecompile(statement) || ReferencesAny(statement, _createdTempTables);

        private static bool ReferencesAny(TSqlFragment statement, HashSet<string> tableNames)
        {
            if (tableNames.Count == 0)
            {
                return false;
            }

            var uses = new TempTableUseCollector();
            statement.Accept(uses);
            return uses.Referenced.Overlaps(tableNames);
        }

        private sealed class TempTableUseCollector : TSqlFragmentVisitor
        {
            public HashSet<string> Created { get; } = new(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> Referenced { get; } = new(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> Written { get; } = new(StringComparer.OrdinalIgnoreCase);

            public override void Visit(CreateTableStatement node) => Add(Created, node.SchemaObjectName);

            public override void Visit(SelectStatement node) => Add(Created, node.Into);

            public override void Visit(NamedTableReference node) => Add(Referenced, node.SchemaObject);

            public override void Visit(InsertSpecification node) => AddTarget(node.Target);

            public override void Visit(UpdateDeleteSpecificationBase node) => AddTarget(node.Target);

            private void AddTarget(TableReference target)
            {
                if (target is NamedTableReference named)
                {
                    Add(Written, named.SchemaObject);
                }
            }

            private static void Add(HashSet<string> names, SchemaObjectName? name)
            {
                if (name?.BaseIdentifier.Value is { } value && value.StartsWith('#'))
                {
                    names.Add(value);
                }
            }
        }

        private static bool HasOptionRecompile(StatementWithCtesAndXmlNamespaces statement) =>
            statement.OptimizerHints.Any(h => h.HintKind == OptimizerHintKind.Recompile);

        private void EnterStatementHints(StatementWithCtesAndXmlNamespaces statement, ModuleWalker walker)
        {
            var model = (_environment ??= OptimizerEnvironment.From(catalog)).ForStatement(statement, statement.OptimizerHints, walker.CurrentProcScope);
            _statementModels.Push(model);
            _hintedStatements.Push(new PspStatement(statement, model, TakesPlanVariants(statement, model)));
            if (SeesRealRowCount(statement))
            {
                _recompileStatementDepth++;
            }

            if (HintsDeferredCompilationOff(model))
            {
                _deferredCompilationHintedOffDepth++;
            }

            if (HintsDeferredCompilationOn(statement))
            {
                _deferredCompilationHintedOnDepth++;
            }
        }

        private void LeaveStatementHints(StatementWithCtesAndXmlNamespaces statement)
        {
            var model = _statementModels.Pop();
            ReportTableVariablesThatCostAPlanVariant(_hintedStatements.Pop());
            if (SeesRealRowCount(statement))
            {
                _recompileStatementDepth--;
            }

            if (HintsDeferredCompilationOff(model))
            {
                _deferredCompilationHintedOffDepth--;
            }

            if (HintsDeferredCompilationOn(statement))
            {
                _deferredCompilationHintedOnDepth--;
            }
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            EnterStatementHints(node, walker);
            InspectSiteIfNamedTable(node.InsertSpecification.Target);
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EnterStatementHints(node, walker);
            CollectPspCandidates(
                PredicateTreeWalker.FlattenAnd(node.UpdateSpecification.WhereClause?.SearchCondition)
                    .Concat(ParameterSensitivePlanEligibility.InnerJoinConjuncts(node.UpdateSpecification.FromClause?.TableReferences)),
                scopeChain, walker);
            InspectSiteIfNamedTable(node.UpdateSpecification.Target);
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EnterStatementHints(node, walker);
            CollectPspCandidates(
                PredicateTreeWalker.FlattenAnd(node.DeleteSpecification.WhereClause?.SearchCondition)
                    .Concat(ParameterSensitivePlanEligibility.InnerJoinConjuncts(node.DeleteSpecification.FromClause?.TableReferences)),
                scopeChain, walker);
            InspectSiteIfNamedTable(node.DeleteSpecification.Target);
        }

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            EnterStatementHints(node, walker);
            CollectPspCandidates(PredicateTreeWalker.FlattenAnd(node.MergeSpecification.SearchCondition), scopeChain, walker);
            InspectSiteIfNamedTable(node.MergeSpecification.Target);
            InspectSiteIfNamedTable(node.MergeSpecification.TableReference);
            InspectMergeHazards(node.MergeSpecification);
        }

        public void OnEnterWhileStatement(WhileStatement node, ModuleWalker walker)
        {
            InspectStaleTableVariableInLoop(node);

            InspectRbarSingleRowLoopDml(node);
        }

        public void OnEnterStatementList(StatementList node, ModuleWalker walker)
        {
            InspectCountStarExistenceSequence(node.Statements);
            InspectMultiRowInsertIgnoreDupKeySequence(node.Statements);
        }

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            _variables.OnEnterTSqlBatch(node, walker);
            _currentBatch = node;
            var temps = new TempTableUseCollector();
            node.Accept(temps);
            _createdTempTables = temps.Created;
            node.Accept(new PlanPerBranchExclusions(_queriesWithoutPlanVariants));
            InspectCountStarExistenceSequence(node.Statements);
            InspectMultiRowInsertIgnoreDupKeySequence(node.Statements);
            _tableVariableNames.Clear();
            _tableValuedParameterNames.Clear();
            _scalarParameterNames.Clear();
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            InspectGroupByAll(node);
            CollectPspCandidates(
                PredicateTreeWalker.FlattenAnd(node.WhereClause?.SearchCondition)
                    .Concat(ParameterSensitivePlanEligibility.InnerJoinConjuncts(node.FromClause?.TableReferences)),
                scopeChain, walker);

            var byAlias = scopeChain[0].ByAlias;

            InspectDistinctJoinFanout(node, byAlias, scopeChain, walker);
        }

        private void InspectTableValuedParameters(IList<ProcedureParameter> parameters)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.DataType is not UserDataTypeReference userType
                    || catalog.Find(SchemaObjectNameHelper.Qualify(userType.Name)) is not { Kind: CatalogTableKind.TableType })
                {
                    _scalarParameterNames.Add(parameter.VariableName.Value);
                    continue;
                }

                _tableValuedParameterNames.Add(parameter.VariableName.Value);
            }
        }

        internal sealed class ModuleBodyDetector : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ProcedureStatementBodyBase node) => Found = true;

            public override void Visit(ViewStatementBody node) => Found = true;

            public override void Visit(TriggerStatementBody node) => Found = true;
        }

        internal sealed class CteNameCollector(StringComparer identifierComparer) : TSqlFragmentVisitor
        {
            public HashSet<string> Names { get; } = new(identifierComparer);

            public override void ExplicitVisit(CommonTableExpression node)
            {
                Names.Add(node.ExpressionName.Value);
                base.ExplicitVisit(node);
            }
        }

        private void InspectSiteIfNamedTable(TableReference? tableReference)
        {
            if (tableReference is NamedTableReference named)
            {
                InspectUnqualifiedReference(named);
            }
        }

        private void InspectUnqualifiedReference(NamedTableReference named)
        {
            if (insideModule
                || named.SchemaObject.SchemaIdentifier is not null
                || named.SchemaObject.BaseIdentifier.Value.StartsWith('#')
                || cteNames.Contains(named.SchemaObject.BaseIdentifier.Value))
            {
                return;
            }

            var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject));
            var resolved = catalog.Find(qualifiedName);
            if (resolved is not { Kind: CatalogTableKind.Table })
            {
                return;
            }

            Findings.Add(new QueryAntiPatternFinding(
                QueryAntiPatternFindingKind.UnqualifiedTableReference, sourcePath,
                named.StartLine, named.StartColumn,
                $"'{named.SchemaObject.BaseIdentifier.Value}' resolves to '{qualifiedName}' with no explicit schema qualifier at this reference.",
                FindingConfidence.Medium));
        }

        private void InspectMultiRowInsertIgnoreDupKeySequence(IList<TSqlStatement> statements)
        {
            for (var i = 0; i < statements.Count; i++)
            {
                if (statements[i] is not InsertStatement node
                    || !SourceCanDropDuplicateKeys(node.InsertSpecification)
                    || node.InsertSpecification.Target is not NamedTableReference named)
                {
                    continue;
                }

                var qualifiedName = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject));
                var resolved = catalog.Find(qualifiedName);
                if (resolved is not { Kind: CatalogTableKind.Table })
                {
                    continue;
                }

                var hazardIndex = resolved.Indexes.FirstOrDefault(ix => ix.IsUnique && ix.IgnoreDupKey && !ix.IsDisabled);
                if (hazardIndex is null)
                {
                    continue;
                }

                if (i + 1 < statements.Count && NextStatementGuardsRowCount(statements[i + 1]))
                {
                    continue;
                }

                Findings.Add(new QueryAntiPatternFinding(
                    QueryAntiPatternFindingKind.MultiRowInsertIgnoreDupKeyDrop, sourcePath,
                    node.StartLine, node.StartColumn,
                    $"INSERT into '{qualifiedName}' - unique index '{hazardIndex.Name}' has IGNORE_DUP_KEY=ON, so a row whose key duplicates an existing (or an earlier row in this same batch's) value is silently skipped instead of raising an error.",
                    FindingConfidence.High,
                    TableQualifiedName: qualifiedName,
                    IndexName: hazardIndex.Name));
            }
        }

        private static bool SourceCanDropDuplicateKeys(InsertSpecification specification)
        {
            if (specification.OutputClause is not null || specification.OutputIntoClause is not null)
            {
                return false;
            }

            switch (specification.InsertSource)
            {
                case ValuesInsertSource { RowValues.Count: > 1 }:
                case ExecuteInsertSource:
                    return true;
                case SelectInsertSource { Select: QuerySpecification { FromClause: not null } query }
                    when !ProducesOneRow(query):
                    var anti = new AntiJoinFinder();
                    query.Accept(anti);
                    return !anti.Found;
                default:
                    return false;
            }
        }

        private static bool ProducesOneRow(QuerySpecification query) =>
            query.TopRowFilter is { Percent: false, Expression: IntegerLiteral { Value: "1" } or ParenthesisExpression { Expression: IntegerLiteral { Value: "1" } } }
            || query.FromClause is { TableReferences: [InlineDerivedTable { RowValues.Count: 1 }] };

        private sealed class AntiJoinFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(BooleanNotExpression node) => Found = true;

            public override void Visit(InPredicate node)
            {
                if (node.NotDefined)
                {
                    Found = true;
                }
            }

            public override void Visit(BooleanIsNullExpression node) => Found = true;

            public override void Visit(BinaryQueryExpression node)
            {
                if (node.BinaryQueryExpressionType != BinaryQueryExpressionType.Union)
                {
                    Found = true;
                }
            }
        }

        private static bool NextStatementGuardsRowCount(TSqlStatement statement)
        {
            var collector = new RowCountReferenceCollector();
            statement.Accept(collector);
            return collector.Found;
        }

        private sealed class RowCountReferenceCollector : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(GlobalVariableExpression node)
            {
                if (string.Equals(node.Name, "@@ROWCOUNT", StringComparison.OrdinalIgnoreCase))
                {
                    Found = true;
                }

                base.ExplicitVisit(node);
            }
        }

        private static IEnumerable<NamedTableReference> CollectNamedTableReferences(TableReference tableReference)
        {
            switch (tableReference)
            {
                case NamedTableReference named:
                    yield return named;
                    break;

                case QualifiedJoin join:
                    foreach (var t in CollectNamedTableReferences(join.FirstTableReference))
                    {
                        yield return t;
                    }

                    foreach (var t in CollectNamedTableReferences(join.SecondTableReference))
                    {
                        yield return t;
                    }

                    break;

                case UnqualifiedJoin unqualified:
                    foreach (var t in CollectNamedTableReferences(unqualified.FirstTableReference))
                    {
                        yield return t;
                    }

                    foreach (var t in CollectNamedTableReferences(unqualified.SecondTableReference))
                    {
                        yield return t;
                    }

                    break;

                case JoinParenthesisTableReference parenthesis:
                    foreach (var t in CollectNamedTableReferences(parenthesis.Join))
                    {
                        yield return t;
                    }

                    break;
            }
        }

        private void InspectMergeHazards(MergeSpecification spec)
        {
            InspectMergeMissingHoldlock(spec);
        }

        private bool _serializableIsolationSet;

        public void OnEnterSetTransactionIsolationLevelStatement(SetTransactionIsolationLevelStatement node, ModuleWalker walker) =>
            _serializableIsolationSet = node.Level == IsolationLevel.Serializable;

        private void InspectMergeMissingHoldlock(MergeSpecification spec)
        {
            if (_serializableIsolationSet
                || spec.Target is not NamedTableReference targetRef
                || SchemaObjectNameHelper.IsLocalTempName(targetRef.SchemaObject.BaseIdentifier.Value)
                || !spec.ActionClauses.Any(clause => clause.Action is InsertMergeAction))
            {
                return;
            }

            var hintKinds = targetRef.TableHints.Select(h => h.HintKind).ToHashSet();
            if (hintKinds.Overlaps([TableHintKind.HoldLock, TableHintKind.Serializable, TableHintKind.TabLock, TableHintKind.TabLockX]))
            {
                return;
            }

            if (!MatchKeyIsNotEnforcedUnique(spec, targetRef))
            {
                return;
            }

            Findings.Add(new QueryAntiPatternFinding(
                QueryAntiPatternFindingKind.MergeMissingHoldlock, sourcePath,
                spec.StartLine, spec.StartColumn,
                "MERGE target carries no HOLDLOCK, SERIALIZABLE, TABLOCK or TABLOCKX hint (UPDLOCK or XLOCK alone does not close the race) - two concurrent sessions can both take the WHEN NOT MATCHED branch under READ COMMITTED and both insert the same key, because no unique index on the matched columns rejects the second row.",
                FindingConfidence.Medium));
        }

        private bool MatchKeyIsNotEnforcedUnique(MergeSpecification spec, NamedTableReference targetRef)
        {
            if (catalog.Find(SchemaObjectNameHelper.Qualify(targetRef.SchemaObject)) is not { } table)
            {
                return false;
            }

            var targetNames = new List<string> { targetRef.SchemaObject.BaseIdentifier.Value };
            if (spec.TableAlias is { } alias)
            {
                targetNames.Add(alias.Value);
            }

            var matchedColumns = new HashSet<string>(catalog.IdentifierComparer);
            var collector = new MatchColumnCollector(targetNames, catalog.IdentifierComparer, matchedColumns);
            spec.SearchCondition.Accept(collector);
            if (collector.HasUnqualifiedColumn || matchedColumns.Count == 0)
            {
                return false;
            }

            return !table.Indexes.Any(index =>
                index.IsUnique && SeekPrefixWalker.SeeksEveryKey(index, matchedColumns.Contains));
        }

        private sealed class MatchColumnCollector(List<string> targetNames, StringComparer comparer, HashSet<string> matchedColumns) : TSqlFragmentVisitor
        {
            public bool HasUnqualifiedColumn { get; private set; }

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                var identifiers = node.MultiPartIdentifier?.Identifiers;
                if (identifiers is null || identifiers.Count == 0)
                {
                    return;
                }

                if (identifiers.Count == 1)
                {
                    HasUnqualifiedColumn = true;
                    return;
                }

                if (targetNames.Contains(identifiers[^2].Value, comparer))
                {
                    matchedColumns.Add(identifiers[^1].Value);
                }
            }
        }

        private void InspectStaleTableVariableInLoop(WhileStatement node)
        {
            var writtenVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var readSites = new List<(VariableTableReference Reference, int? HintedLevel, bool HintedOff, bool HintedOn)>();

            var env = _environment ??= OptimizerEnvironment.From(catalog);
            var temps = new TempTableUseCollector();
            node.Statement.Accept(temps);
            var collector = new LoopWriteAndReadCollector(
                readSites,
                writtenVariables,
                _tableVariableNames,
                temps.Written,
                env.IgnoresStatementPins,
                env.GlobalTraceFlags?.Contains(11041) == true,
                env.EngineMajorVersion);
            node.Statement.Accept(collector);

            foreach (var read in readSites
                .Where(site => writtenVariables.Contains(site.Reference.Variable.Name)
                    && !TableVariableEstimateIsFixed(site.HintedLevel ?? catalog.CompatibilityLevel, site.HintedOff, site.HintedOn))
                .Select(site => site.Reference))
            {
                Findings.Add(new QueryAntiPatternFinding(
                    QueryAntiPatternFindingKind.TableVariableStaleEstimateInLoop, sourcePath,
                    read.StartLine, read.StartColumn,
                    $"{read.Variable.Name} read inside a WHILE loop that also writes to it",
                    FindingConfidence.Medium));
            }
        }

        private static IEnumerable<VariableTableReference> CollectVariableTableReferences(TableReference tableReference)
        {
            switch (tableReference)
            {
                case VariableTableReference variableRef:
                    yield return variableRef;
                    break;

                case QualifiedJoin join:
                    foreach (var v in CollectVariableTableReferences(join.FirstTableReference))
                    {
                        yield return v;
                    }

                    foreach (var v in CollectVariableTableReferences(join.SecondTableReference))
                    {
                        yield return v;
                    }

                    break;

                case UnqualifiedJoin unqualified:
                    foreach (var v in CollectVariableTableReferences(unqualified.FirstTableReference))
                    {
                        yield return v;
                    }

                    foreach (var v in CollectVariableTableReferences(unqualified.SecondTableReference))
                    {
                        yield return v;
                    }

                    break;

                case JoinParenthesisTableReference parenthesis:
                    foreach (var v in CollectVariableTableReferences(parenthesis.Join))
                    {
                        yield return v;
                    }

                    break;
            }
        }

        private sealed class LoopWriteAndReadCollector(
            List<(VariableTableReference Reference, int? HintedLevel, bool HintedOff, bool HintedOn)> readSites,
            HashSet<string> writtenVariables,
            HashSet<string> knownTableVariables,
            HashSet<string> writtenTempTables,
            bool ignoresStatementPins,
            bool levelHintDisabled,
            int? engineMajorVersion) : TSqlFragmentVisitor
        {
            private int _recompileDepth;
            private int? _hintedLevel;

            private bool _hintedOff;

            private bool _hintedOn;

            public override void ExplicitVisit(WhileStatement node)
            {
                _ = node;
            }

            public override void ExplicitVisit(FromClause node)
            {
                if (_recompileDepth == 0)
                {
                    foreach (var tableReference in node.TableReferences)
                    {
                        foreach (var variableRef in CollectVariableTableReferences(tableReference)
                            .Where(v => knownTableVariables.Contains(v.Variable.Name)))
                        {
                            readSites.Add((variableRef, _hintedLevel, _hintedOff, _hintedOn));
                        }
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectStatement node) => VisitWithRecompileScope(node, () => base.ExplicitVisit(node));

            public override void ExplicitVisit(InsertStatement node) => VisitWithRecompileScope(node, () =>
            {
                RecordWrite(node.InsertSpecification.Target, null);
                base.ExplicitVisit(node);
            });

            public override void ExplicitVisit(UpdateStatement node) => VisitWithRecompileScope(node, () =>
            {
                RecordWrite(node.UpdateSpecification.Target, node.UpdateSpecification.OutputIntoClause);
                base.ExplicitVisit(node);
            });

            public override void ExplicitVisit(DeleteStatement node) => VisitWithRecompileScope(node, () =>
            {
                RecordWrite(node.DeleteSpecification.Target, node.DeleteSpecification.OutputIntoClause);
                base.ExplicitVisit(node);
            });

            public override void ExplicitVisit(MergeStatement node) => VisitWithRecompileScope(node, () =>
            {
                RecordWrite(node.MergeSpecification.Target, node.MergeSpecification.OutputIntoClause);
                base.ExplicitVisit(node);
            });

            private void VisitWithRecompileScope(StatementWithCtesAndXmlNamespaces statement, Action visit)
            {
                var recompiles = HasOptionRecompile(statement) || ReferencesAny(statement, writtenTempTables);
                if (recompiles)
                {
                    _recompileDepth++;
                }

                var enclosingLevel = _hintedLevel;
                var enclosingOff = _hintedOff;
                var enclosingOn = _hintedOn;
                if (!ignoresStatementPins)
                {
                    _hintedLevel = (!levelHintDisabled ? StatementHints.CompatibilityLevelOverride(statement.OptimizerHints, engineMajorVersion) : null) ?? enclosingLevel;
                    _hintedOff = enclosingOff || StatementHints.UsesHint(statement.OptimizerHints, "DISABLE_DEFERRED_COMPILATION_TV");
                    _hintedOn = enclosingOn || HintsDeferredCompilationOn(statement);
                }
                visit();
                _hintedLevel = enclosingLevel;
                _hintedOff = enclosingOff;
                _hintedOn = enclosingOn;
                if (recompiles)
                {
                    _recompileDepth--;
                }
            }

            private void RecordWrite(TableReference target, OutputIntoClause? outputInto)
            {
                if (target is VariableTableReference targetVariable)
                {
                    writtenVariables.Add(targetVariable.Variable.Name);
                }

                if (outputInto?.IntoTable is VariableTableReference outputVariable)
                {
                    writtenVariables.Add(outputVariable.Variable.Name);
                }
            }
        }

        private void InspectRbarSingleRowLoopDml(WhileStatement node)
        {
            var assignedVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dmlSites = new List<(WhereClause? Where, int Line, int Column, TableReference? Target)>();
            var collector = new LoopDmlAndAssignmentCollector(dmlSites, assignedVariables);
            node.Statement.Accept(collector);

            foreach (var (where, line, column, target) in dmlSites)
            {
                if (VariableKeyedEqualities(where, assignedVariables) is { } equalities
                    && ComparedColumnsIdentifyOneRow(target, equalities.Columns))
                {
                    Findings.Add(new QueryAntiPatternFinding(
                        QueryAntiPatternFindingKind.RbarSingleRowLoopDml, sourcePath, line, column,
                        equalities.Detail, FindingConfidence.Medium));
                }
            }
        }

        private bool ComparedColumnsIdentifyOneRow(TableReference? target, HashSet<string> columns) =>
            target is NamedTableReference named
            && catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { } table
            && table.Indexes.Any(index => index.IsUnique && SeekPrefixWalker.SeeksEveryKey(index, columns.Contains));

        private (HashSet<string> Columns, string Detail)? VariableKeyedEqualities(WhereClause? where, HashSet<string> loopVariables)
        {
            var columns = new HashSet<string>(catalog.IdentifierComparer);
            var keyed = new List<string>();
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(where?.SearchCondition))
            {
                if (conjunct is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } comparison
                    || (comparison.FirstExpression as ColumnReferenceExpression ?? comparison.SecondExpression as ColumnReferenceExpression)
                        is not { MultiPartIdentifier.Identifiers: [.., { Value: { } column }] } reference)
                {
                    return null;
                }

                var value = ReferenceEquals(reference, comparison.FirstExpression) ? comparison.SecondExpression : comparison.FirstExpression;
                if (value is not (VariableReference or Literal))
                {
                    return null;
                }

                columns.Add(column);
                if (value is VariableReference variable && loopVariables.Contains(variable.Name))
                {
                    keyed.Add($"{column} = {variable.Name}");
                }
            }

            return keyed.Count == 0 ? null : (columns, string.Join(" AND ", keyed));
        }

        private sealed class LoopDmlAndAssignmentCollector(
            List<(WhereClause? Where, int Line, int Column, TableReference? Target)> dmlSites,
            HashSet<string> assignedVariables) : TSqlFragmentVisitor
        {
            private int _queriesOverTables;

            public override void ExplicitVisit(WhileStatement node)
            {
                _ = node;
            }

            public override void ExplicitVisit(UpdateStatement node)
            {
                dmlSites.Add((node.UpdateSpecification.WhereClause, node.StartLine, node.StartColumn, node.UpdateSpecification.Target));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(DeleteStatement node)
            {
                dmlSites.Add((node.DeleteSpecification.WhereClause, node.StartLine, node.StartColumn, node.DeleteSpecification.Target));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QuerySpecification node)
            {
                var readsRows = node.FromClause is not null ? 1 : 0;
                _queriesOverTables += readsRows;
                base.ExplicitVisit(node);
                _queriesOverTables -= readsRows;
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                if (node.CursorDefinition is null && node.Expression is { } value && CanVary(value, node.AssignmentKind))
                {
                    assignedVariables.Add(node.Variable.Name);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectSetVariable node)
            {
                if (_queriesOverTables > 0 || CanVary(node.Expression, node.AssignmentKind))
                {
                    assignedVariables.Add(node.Variable.Name);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FetchCursorStatement node)
            {
                foreach (var v in node.IntoVariables)
                {
                    assignedVariables.Add(v.Name);
                }

                base.ExplicitVisit(node);
            }

            private static bool CanVary(ScalarExpression value, AssignmentKind kind)
            {
                var finder = new VaryingTermFinder();
                value.Accept(finder);
                return kind != AssignmentKind.Equals || finder.Found;
            }

            private sealed class VaryingTermFinder : TSqlFragmentVisitor
            {
                public bool Found { get; private set; }

                public override void Visit(VariableReference node) => Found = true;

                public override void Visit(ScalarSubquery node) => Found = true;

                public override void Visit(FunctionCall node) => Found = true;
            }
        }

        private void InspectCountStarExistenceSequence(IList<TSqlStatement> statements)
        {
            for (var i = 0; i + 1 < statements.Count; i++)
            {
                if (CountStarAssignedVariable(statements[i]) is not { } variableName
                    || ReadsAtMostOneRow(statements[i]))
                {
                    continue;
                }

                if (IsZeroExistenceComparison(NextStatementPredicate(statements[i + 1]), variableName)
                    && OnlyEverComparedToZero(variableName, statements, i + 2))
                {
                    Findings.Add(new QueryAntiPatternFinding(
                        QueryAntiPatternFindingKind.CountStarVariableExistenceCheck, sourcePath,
                        statements[i].StartLine, statements[i].StartColumn,
                        $"{variableName} = COUNT(*) then compared only to zero in the very next statement",
                        FindingConfidence.High));
                }
            }
        }

        private bool OnlyEverComparedToZero(string variableName, IList<TSqlStatement> statements, int firstLaterIndex)
        {
            if (_currentBatch is null)
            {
                return true;
            }

            var counter = new VariableUseCounter(variableName);
            _currentBatch.Accept(counter);
            if (counter.UseOffsets.Count == 0)
            {
                return true;
            }

            if (counter.HasLabel
                || statements.Skip(firstLaterIndex).FirstOrDefault(s => Overwrites(s, variableName)) is not { } overwrite)
            {
                return false;
            }

            var listEnd = statements[^1].StartOffset + statements[^1].FragmentLength;
            return counter.UseOffsets.TrueForAll(offset => offset >= overwrite.StartOffset && offset < listEnd);
        }

        private static bool Overwrites(TSqlStatement statement, string variableName)
        {
            var assigned = statement switch
            {
                SelectStatement { QueryExpression: QuerySpecification { GroupByClause: not null } or QuerySpecification { HavingClause: not null } } => null,
                SetVariableStatement { AssignmentKind: AssignmentKind.Equals, Expression: Literal } set => set.Variable.Name,
                _ => CountStarAssignedVariable(statement),
            };

            if (!string.Equals(assigned, variableName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var counter = new VariableUseCounter(variableName);
            statement.Accept(counter);
            return counter.UseOffsets.Count == 0;
        }

        private sealed class VariableUseCounter(string variableName) : TSqlFragmentVisitor
        {
            public List<int> UseOffsets { get; } = [];

            public bool HasLabel { get; private set; }

            public override void ExplicitVisit(LabelStatement node) => HasLabel = true;

            public override void ExplicitVisit(VariableReference node)
            {
                if (string.Equals(node.Name, variableName, StringComparison.OrdinalIgnoreCase))
                {
                    UseOffsets.Add(node.StartOffset);
                }
            }

            public override void ExplicitVisit(SelectSetVariable node) => node.Expression?.Accept(this);

            public override void ExplicitVisit(SetVariableStatement node) => node.Expression?.Accept(this);

            public override void ExplicitVisit(ProcedureParameter node)
            {
                if (node.Modifier == ParameterModifier.Output
                    && string.Equals(node.VariableName.Value, variableName, StringComparison.OrdinalIgnoreCase))
                {
                    UseOffsets.Add(node.StartOffset);
                }
            }

            public override void ExplicitVisit(IfStatement node)
            {
                VisitPredicate(node.Predicate);
                node.ThenStatement?.Accept(this);
                node.ElseStatement?.Accept(this);
            }

            public override void ExplicitVisit(WhileStatement node)
            {
                VisitPredicate(node.Predicate);
                node.Statement?.Accept(this);
            }

            private void VisitPredicate(BooleanExpression predicate)
            {
                if (!IsZeroExistenceComparison(predicate, variableName))
                {
                    predicate.Accept(this);
                }
            }
        }

        private bool ReadsAtMostOneRow(TSqlStatement statement)
        {
            var specification = statement switch
            {
                SelectStatement { QueryExpression: QuerySpecification select } => select,
                SetVariableStatement set => CountingSubquery(set.Expression),
                _ => null,
            };

            return specification is { FromClause: not null } && SingleRowKeyPinning.QueryReadsAtMostOneRow(specification, catalog);
        }

        private static string? CountStarAssignedVariable(TSqlStatement statement) => statement switch
        {
            SelectStatement { QueryExpression: QuerySpecification { SelectElements: [SelectSetVariable { AssignmentKind: AssignmentKind.Equals } setVar] } }
                when IsCountOfRows(setVar.Expression) => setVar.Variable.Name,
            SetVariableStatement { AssignmentKind: AssignmentKind.Equals } set
                when CountingSubquery(set.Expression) is not null => set.Variable.Name,
            _ => null,
        };

        private static QuerySpecification? CountingSubquery(ScalarExpression? expression) =>
            expression is ScalarSubquery
            {
                QueryExpression: QuerySpecification
                {
                    SelectElements: [SelectScalarExpression element], GroupByClause: null, HavingClause: null,
                } specification,
            }
            && IsCountOfRows(element.Expression)
                ? specification
                : null;

        private static bool IsCountOfRows(ScalarExpression? expression) =>
            expression is FunctionCall { Parameters: [var argument], OverClause: null } call
            && CountStarFunctionNames.Contains(call.FunctionName.Value)
            && argument is ColumnReferenceExpression { ColumnType: ColumnType.Wildcard } or IntegerLiteral { Value: "1" };

        private static BooleanExpression? NextStatementPredicate(TSqlStatement statement) => statement switch
        {
            IfStatement ifStatement => ifStatement.Predicate,
            WhileStatement whileStatement => whileStatement.Predicate,
            _ => null,
        };

        private static bool IsZeroExistenceComparison(BooleanExpression? expression, string variableName)
        {
            if (expression is not BooleanComparisonExpression cmp)
            {
                return false;
            }

            var (literal, comparisonType) = cmp.FirstExpression switch
            {
                VariableReference v when string.Equals(v.Name, variableName, StringComparison.OrdinalIgnoreCase)
                    && cmp.SecondExpression is IntegerLiteral secondLiteral
                    => (secondLiteral, cmp.ComparisonType),
                IntegerLiteral firstLiteral when cmp.SecondExpression is VariableReference v
                    && string.Equals(v.Name, variableName, StringComparison.OrdinalIgnoreCase)
                    => (firstLiteral, Flip(cmp.ComparisonType)),
                _ => (null, cmp.ComparisonType),
            };

            if (literal is null)
            {
                return false;
            }

            return (comparisonType, literal.Value) switch
            {
                (BooleanComparisonType.GreaterThan, "0") => true,
                (BooleanComparisonType.GreaterThanOrEqualTo, "1") => true,
                (BooleanComparisonType.Equals, "0") => true,
                (BooleanComparisonType.LessThan, "1") => true,
                (BooleanComparisonType.LessThanOrEqualTo, "0") => true,
                (BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation, "0") => true,
                _ => false,
            };
        }

        private static BooleanComparisonType Flip(BooleanComparisonType type) => type switch
        {
            BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
            BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
            BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
            BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
            _ => type,
        };

        private List<string> JoinColumnsQualifiedBy(QualifiedJoin join, string joinedAlias) =>
            PredicateTreeWalker.FlattenAnd(join.SearchCondition)
                .OfType<BooleanComparisonExpression>()
                .Where(c => c.ComparisonType == BooleanComparisonType.Equals)
                .SelectMany(c => new[] { c.FirstExpression, c.SecondExpression })
                .Select(e => ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(e, joinedAlias, catalog.IdentifierComparer))
                .OfType<string>()
                .Distinct(catalog.IdentifierComparer)
                .ToList();

        private bool Projects(QuerySpecification node, string alias, string column) =>
            node.SelectElements.Any(element => element switch
            {
                SelectStarExpression star => star.Qualifier is null
                    || catalog.IdentifierComparer.Equals(star.Qualifier.Identifiers[^1].Value, alias),
                SelectScalarExpression scalar => ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(scalar.Expression, alias, catalog.IdentifierComparer)
                    is { } name && catalog.IdentifierComparer.Equals(name, column),
                _ => false,
            });

        private List<string> PinnedColumnsQualifiedBy(QuerySpecification node, string joinedAlias) =>
            node.WhereClause is { SearchCondition: { } whereCondition }
                ? PredicateTreeWalker.FlattenAnd(whereCondition)
                    .OfType<BooleanComparisonExpression>()
                    .Where(c => c.ComparisonType == BooleanComparisonType.Equals)
                    .Select(c => (c.FirstExpression, c.SecondExpression) switch
                    {
                        (var column, Literal or VariableReference) => ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(column, joinedAlias, catalog.IdentifierComparer),
                        (Literal or VariableReference, var column) => ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(column, joinedAlias, catalog.IdentifierComparer),
                        _ => null,
                    })
                    .OfType<string>()
                    .ToList()
                : [];

        private void InspectFirstTableFanout(QuerySpecification node, IReadOnlyDictionary<string, ScopeEntry> byAlias)
        {
            if (node.FromClause?.TableReferences is not
                    [QualifiedJoin { QualifiedJoinType: QualifiedJoinType.Inner, FirstTableReference: NamedTableReference first } join]
                || AliasOf(first) is not { } firstAlias
                || AliasOf(join.SecondTableReference) is not { } otherAlias
                || !byAlias.TryGetValue(firstAlias, out var entry)
                || entry.IsViewLayer || entry.Relation.QualifiedName is not { } qualifiedName
                || catalog.Find(qualifiedName) is not { Kind: CatalogTableKind.Table } table
                || !node.SelectElements.All(element => IsColumnQualifiedBy(element, otherAlias)))
            {
                return;
            }

            var joinColumns = JoinColumnsQualifiedBy(join, firstAlias);
            var pinnedColumns = PinnedColumnsQualifiedBy(node, firstAlias);
            if (joinColumns.Count == 0 || table.Indexes.Any(index =>
                    index.IsUnique
                    && SeekPrefixWalker.SeeksEveryKey(index, key => joinColumns.Contains(key, catalog.IdentifierComparer)
                        || pinnedColumns.Contains(key, catalog.IdentifierComparer))))
            {
                return;
            }

            AddDistinctFanout(join, qualifiedName, joinColumns);
        }

        private bool IsColumnQualifiedBy(SelectElement element, string alias) =>
            element is SelectScalarExpression { Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var qualifier, _] } }
            && catalog.IdentifierComparer.Equals(qualifier.Value, alias);

        private void AddDistinctFanout(QualifiedJoin join, string qualifiedName, List<string> joinColumns) =>
            Findings.Add(new QueryAntiPatternFinding(
                QueryAntiPatternFindingKind.DistinctMaskingJoinFanout, sourcePath,
                join.StartLine, join.StartColumn,
                $"SELECT DISTINCT joins {qualifiedName} on columns not backed by a unique index ({string.Join(", ", joinColumns)})",
                FindingConfidence.Medium));

        private void InspectJoinedTableFanout(QuerySpecification node, IReadOnlyDictionary<string, ScopeEntry> byAlias, QualifiedJoin join)
        {
            var joinedAlias = AliasOf(join.SecondTableReference);
            if (joinedAlias is null || !byAlias.TryGetValue(joinedAlias, out var joinedEntry)
                || joinedEntry.IsViewLayer || joinedEntry.Relation.QualifiedName is not { } joinedQualifiedName
                || catalog.Find(joinedQualifiedName) is not { } joinedTable)
            {
                return;
            }

            var joinColumns = JoinColumnsQualifiedBy(join, joinedAlias);
            if (joinColumns.Count == 0)
            {
                return;
            }

            var pinnedColumns = PinnedColumnsQualifiedBy(node, joinedAlias);
            var isProvablyUnique = joinedTable.Indexes.Any(ix =>
                ix.IsUnique
                && SeekPrefixWalker.SeeksEveryKey(ix, kc => joinColumns.Contains(kc, catalog.IdentifierComparer)
                    || pinnedColumns.Contains(kc, catalog.IdentifierComparer)
                    || Projects(node, joinedAlias, kc)));
            if (!isProvablyUnique)
            {
                AddDistinctFanout(join, joinedQualifiedName, joinColumns);
            }
        }

        private void InspectDistinctJoinFanout(QuerySpecification node, IReadOnlyDictionary<string, ScopeEntry> byAlias, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.UniqueRowFilter != UniqueRowFilter.Distinct || node.FromClause is null)
            {
                return;
            }

            if (PredicateSurvivalAnalyzer.IsUnsatisfiable(node.WhereClause?.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var findingsBefore = Findings.Count;
            foreach (var join in node.FromClause.TableReferences.SelectMany(PredicateTreeWalker.FlattenJoinNodes))
            {
                InspectJoinedTableFanout(node, byAlias, join);
            }

            if (Findings.Count == findingsBefore)
            {
                InspectFirstTableFanout(node, byAlias);
            }
        }
    }

}
