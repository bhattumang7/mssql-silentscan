using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Catalog;

public static class ScalarUdfInlineabilityScanner
{
    private static readonly HashSet<string> TimeDependentIntrinsics = new(StringComparer.OrdinalIgnoreCase)
    {
        "GETDATE", "GETUTCDATE", "SYSDATETIME", "SYSUTCDATETIME", "SYSDATETIMEOFFSET", "GET_TRANSMISSION_STATUS",
        "ROWCOUNT_BIG", "SCOPE_IDENTITY",
    };

    private static readonly HashSet<string> TimeDependentOdbcFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CURDATE", "CURTIME", "NOW",
    };

    private static readonly HashSet<ParameterlessCallType> TimeDependentParameterlessCalls =
    [
        ParameterlessCallType.CurrentTimestamp, ParameterlessCallType.CurrentDate,
    ];

    private static readonly HashSet<string> XmlInstanceMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "value", "query", "exist",
    };

    private static readonly HashSet<string> NonInlineableGlobalVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "@@DBTS", "@@ROWCOUNT", "@@ERROR", "@@NESTLEVEL", "@@PROCID",
        "@@CONNECTIONS", "@@CPU_BUSY", "@@IDLE", "@@IO_BUSY", "@@MAX_CONNECTIONS", "@@PACKET_ERRORS", "@@PACK_RECEIVED", "@@PACK_SENT", "@@TIMETICKS", "@@TOTAL_ERRORS", "@@TOTAL_READ", "@@TOTAL_WRITE",
    };

    private static readonly HashSet<string> CrossDbMetadataBuiltins = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATABASEPROPERTYEX", "SCHEMA_NAME", "STATS_DATE", "USER_NAME", "OBJECTPROPERTY", "SERVERPROPERTY",
        "OBJECT_ID", "DB_NAME", "PARSENAME", "IS_MEMBER", "COL_NAME", "TYPE_ID", "INDEXPROPERTY",
        "DB_ID", "TYPE_NAME", "SCHEMA_ID", "OBJECT_SCHEMA_NAME", "HAS_DBACCESS", "OBJECTPROPERTYEX",
        "TYPEPROPERTY", "OBJECT_NAME", "SUSER_NAME",
    };

    public static bool ContainsCrossDbMetadataBuiltin(StatementList? body)
    {
        if (body is null)
        {
            return false;
        }

        var finder = new CrossDbBuiltinFinder();
        body.Accept(finder);
        return finder.Found;
    }

    private sealed class CrossDbBuiltinFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is null && CrossDbMetadataBuiltins.Contains(node.FunctionName.Value))
            {
                Found = true;
            }

            base.ExplicitVisit(node);
        }
    }

    internal const string TimeDependentBlockerPrefix = "time-dependent intrinsic";

    private static readonly ConditionalWeakTable<DatabaseCatalog, List<(string Caller, string Callee)>> CallGraphsByCatalog = [];

    public static (string? Blocker, int TableReferenceCount) FindBlocker(
        StatementList? body, string ownQualifiedName, DatabaseCatalog catalog,
        IList<ProcedureParameter>? parameters = null, IList<FunctionOption>? options = null)
    {
        var visitor = new Visitor(ownQualifiedName, catalog);
        body?.Accept(visitor);
        var blocker = PreferredBlocker(visitor.Blocker, catalog, parameters, options);
        return (blocker, visitor.TableReferenceCount);
    }

    private static string? PreferredBlocker(string? bodyBlocker, DatabaseCatalog catalog, IList<ProcedureParameter>? parameters, IList<FunctionOption>? options)
    {
        if (bodyBlocker is not null && bodyBlocker.StartsWith(TimeDependentBlockerPrefix, StringComparison.Ordinal))
        {
            return bodyBlocker;
        }

        return DeclarationBlocker(catalog, parameters, options) ?? bodyBlocker;
    }

    private static string? DeclarationBlocker(DatabaseCatalog catalog, IList<ProcedureParameter>? parameters, IList<FunctionOption>? options)
    {
        if (parameters is not null)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.DataType is UserDataTypeReference userType
                    && catalog.Find(SchemaObjectNameHelper.Qualify(userType.Name)) is { Kind: CatalogTableKind.TableType })
                {
                    return $"table-valued parameter {parameter.VariableName.Value}";
                }
            }
        }

        if (options is not null)
        {
            if (options.Any(option => option.OptionKind == FunctionOptionKind.ExecuteAs))
            {
                return "EXECUTE AS clause";
            }

            if (options.OfType<InlineFunctionOption>().Any(option => option.OptionState == OptionState.Off))
            {
                return "WITH INLINE = OFF";
            }
        }

        return null;
    }

    private sealed class Visitor(string ownQualifiedName, DatabaseCatalog catalog) : TSqlFragmentVisitor
    {
        private const int MaxConditionalReEvaluations = 10;

        private const long MaxCumulativeConditionalReEvalScore = 1024;

        private readonly Stack<Dictionary<string, int>> _conditionalBlockCounts = new();

        private long _totalConditionalReEvalScore;

        private int _returnStatementCount;

        private int _conditionalDepth;

        public string? Blocker { get; private set; }

        public int TableReferenceCount { get; private set; }

        public override void ExplicitVisit(IfStatement node)
        {
            node.Predicate?.Accept(this);
            VisitConditionalBranch(node.ThenStatement);
            VisitConditionalBranch(node.ElseStatement);
        }

        public override void ExplicitVisit(WhileStatement node)
        {
            Report("WHILE loop");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(TryCatchStatement node)
        {
            Report("TRY/CATCH");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeclareTableVariableStatement node)
        {
            Report("table variable declaration");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecuteStatement node)
        {
            Report("EXECUTE statement");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeclareCursorStatement node)
        {
            Report("cursor declaration");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ReturnStatement node)
        {
            _returnStatementCount++;
            if (_returnStatementCount > 1)
            {
                Report("multiple RETURN statements");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(GoToStatement node)
        {
            Report("GOTO statement");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(LabelStatement node)
        {
            Report("GOTO statement");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            TableReferenceCount++;

            if (node.SchemaObject.BaseIdentifier.Value.StartsWith('#'))
            {
                Report("temporary table reference");
            }

            if (node.TableSampleClause is not null)
            {
                Report("TABLESAMPLE clause");
            }

            if (catalog.IdentifierComparer.Equals(node.SchemaObject.SchemaIdentifier?.Value, "sys"))
            {
                Report("system catalog access (sys." + node.SchemaObject.BaseIdentifier.Value + ")");
            }

            if (catalog.IdentifierComparer.Equals(node.SchemaObject.DatabaseIdentifier?.Value, "tempdb"))
            {
                Report("permanent table reference in tempdb");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(TemporalClause node)
        {
            if ((node.StartTime is not null && node.StartTime is not StringLiteral)
                || (node.EndTime is not null && node.EndTime is not StringLiteral))
            {
                Report("FOR SYSTEM_TIME with non-literal argument");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(PartitionFunctionCall node)
        {
            Report("$PARTITION function");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStatement node)
        {
            if (node.WithCtesAndXmlNamespaces is not null)
            {
                Report("CTE (WITH clause)");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            if (node.FromClause is not null)
            {
                foreach (var element in node.SelectElements)
                {
                    if (element is SelectSetVariable { Expression: { } expression } setVariable
                        && (setVariable.AssignmentKind != AssignmentKind.Equals
                            || ReferencesVariable(expression, setVariable.Variable.Name)))
                    {
                        Report("SELECT accumulator assignment reading its own variable");
                        break;
                    }
                }
            }
            else if (_conditionalDepth > 0)
            {
                foreach (var element in node.SelectElements)
                {
                    if (element is SelectSetVariable { Expression: { } expression } setVariable)
                    {
                        CountConditionalVariableReEvaluation(setVariable.Variable?.Name, expression, setVariable.AssignmentKind);
                    }
                }
            }

            if (node.UniqueRowFilter == UniqueRowFilter.Distinct && node.SelectElements.OfType<SelectSetVariable>().Count() >= 2)
            {
                Report("SELECT DISTINCT with multiple variable assignments");
            }

            if (node.OrderByClause is not null && node.TopRowFilter is null && node.OffsetClause is null)
            {
                Report("ORDER BY without TOP");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (IsXmlMethodCall(node, catalog))
            {
                Report($"XML data-type method .{node.FunctionName.Value}()");
            }
            else if (node.CallTarget is MultiPartIdentifierCallTarget)
            {
                var qualifiedName = SchemaObjectNameHelper.QualifyFunctionCall(node);
                if (catalog.IdentifierComparer.Equals(qualifiedName, ownQualifiedName))
                {
                    Report("recursive self-reference");
                }
                else
                {
                    if (catalog.TryGetScalarUdfInfo(qualifiedName, out var calleeInfo)
                        && (calleeInfo is { InlineabilityBlocker: { Length: > 0 } } or { EngineIsInlineable: false }))
                    {
                        Report($"references non-inlineable UDF {qualifiedName}");
                    }

                    RecordCallAndCheckForMutualRecursion(qualifiedName);
                }
            }
            else if (node.FunctionName is { Value: { } aggName } && string.Equals(aggName, "STRING_AGG", StringComparison.OrdinalIgnoreCase))
            {
                Report("STRING_AGG()");
            }
            else if (node.FunctionName is { Value: { } functionName } && TimeDependentIntrinsics.Contains(functionName))
            {
                Report($"time-dependent intrinsic {functionName.ToUpperInvariant()}()");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(AtTimeZoneCall node)
        {
            Report("time-dependent intrinsic AT TIME ZONE");
            base.ExplicitVisit(node);
        }

        private bool IsXmlMethodCall(FunctionCall node, DatabaseCatalog currentCatalog)
        {
            if (node.FunctionName is not { Value: { } methodName } || !XmlInstanceMethods.Contains(methodName))
            {
                return false;
            }

            if (node.CallTarget is ExpressionCallTarget)
            {
                return true;
            }

            if (node.CallTarget is MultiPartIdentifierCallTarget mp)
            {
                var qualifiedName = SchemaObjectNameHelper.QualifyFunctionCall(node);
                if (currentCatalog.IdentifierComparer.Equals(qualifiedName, ownQualifiedName)
                    || currentCatalog.TryGetScalarUdfInfo(qualifiedName, out _))
                {
                    return false;
                }

                return mp.MultiPartIdentifier.Identifiers.Count >= 2
                    || (node.Parameters.Count is 1 or 2 && node.Parameters.All(p => p is StringLiteral));
            }

            return false;
        }

        public override void ExplicitVisit(OdbcFunctionCall node)
        {
            if (node.Name?.Value is { } odbcName && TimeDependentOdbcFunctions.Contains(odbcName))
            {
                Report($"time-dependent intrinsic {odbcName.ToUpperInvariant()}()");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ParameterlessCall node)
        {
            if (TimeDependentParameterlessCalls.Contains(node.ParameterlessCallType))
            {
                Report($"time-dependent intrinsic {node.ParameterlessCallType switch
                {
                    ParameterlessCallType.CurrentTimestamp => "CURRENT_TIMESTAMP",
                    ParameterlessCallType.CurrentDate => "CURRENT_DATE",
                    _ => node.ParameterlessCallType.ToString(),
                }}");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(VariableMethodCallTableReference node)
        {
            Report("XML data-type method .nodes()");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SetVariableStatement node)
        {
            if (node.FunctionCallExists && string.Equals(node.Identifier?.Value, "modify", StringComparison.OrdinalIgnoreCase))
            {
                Report("XML data-type method .modify()");
            }

            if (_conditionalDepth > 0)
            {
                CountConditionalVariableReEvaluation(node.Variable?.Name, node.Expression, node.AssignmentKind);
            }

            base.ExplicitVisit(node);
        }

        private void CountConditionalVariableReEvaluation(string? varName, ScalarExpression? expr, AssignmentKind assignmentKind)
        {
            if (varName is null || expr is null || _conditionalBlockCounts.Count == 0
                || (assignmentKind == AssignmentKind.Equals && !ReferencesVariable(expr, varName)))
            {
                return;
            }

            var blockCounts = _conditionalBlockCounts.Peek();
            var count = blockCounts.GetValueOrDefault(varName) + 1;
            blockCounts[varName] = count;
            if (count > MaxConditionalReEvaluations)
            {
                Report($"conditional variable re-evaluation threshold exceeded on {varName}");
            }
        }

        public override void ExplicitVisit(GlobalVariableExpression node)
        {
            if (node.Name is { } name && NonInlineableGlobalVariables.Contains(name))
            {
                Report(name.ToUpperInvariant());
            }

            base.ExplicitVisit(node);
        }

        private void VisitConditionalBranch(TSqlStatement? branch)
        {
            if (branch is null)
            {
                return;
            }

            _conditionalDepth++;
            _conditionalBlockCounts.Push(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
            try
            {
                branch.Accept(this);
            }
            finally
            {
                var blockCounts = _conditionalBlockCounts.Pop();
                _conditionalDepth--;
                foreach (var count in blockCounts.Values)
                {
                    _totalConditionalReEvalScore += (1L << Math.Min(count, MaxConditionalReEvaluations + 1)) - 1;
                }

                if (_totalConditionalReEvalScore > MaxCumulativeConditionalReEvalScore)
                {
                    Report("conditional variable re-evaluation threshold exceeded");
                }
            }
        }

        private static bool ReferencesVariable(ScalarExpression expression, string variableName)
        {
            var finder = new VariableReferenceFinder(variableName);
            expression.Accept(finder);
            return finder.Found;
        }

        private sealed class VariableReferenceFinder(string variableName) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(VariableReference node)
            {
                if (string.Equals(node.Name, variableName, StringComparison.OrdinalIgnoreCase))
                {
                    Found = true;
                }

                base.ExplicitVisit(node);
            }
        }

        private void RecordCallAndCheckForMutualRecursion(string calleeQualifiedName)
        {
            var edges = CallGraphEdges(catalog);
            edges.Add((ownQualifiedName, calleeQualifiedName));

            if (CanReach(edges, calleeQualifiedName, ownQualifiedName, catalog.IdentifierComparer))
            {
                Report($"mutual recursion through {calleeQualifiedName}");
            }
        }

        private static List<(string Caller, string Callee)> CallGraphEdges(DatabaseCatalog catalog) =>
            CallGraphsByCatalog.GetValue(catalog, static _ => []);

        private static bool CanReach(List<(string Caller, string Callee)> edges, string from, string to, StringComparer comparer)
        {
            var visited = new HashSet<string>(comparer) { from };
            var stack = new Stack<string>();
            stack.Push(from);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (comparer.Equals(current, to))
                {
                    return true;
                }

                foreach (var edge in edges.Where(edge => comparer.Equals(edge.Caller, current) && visited.Add(edge.Callee)))
                {
                    stack.Push(edge.Callee);
                }
            }

            return false;
        }

        private void Report(string reason) => Blocker ??= reason;
    }

    internal static IReadOnlyList<(string Caller, string Callee)> GetCallEdges(DatabaseCatalog catalog) =>
        CallGraphsByCatalog.TryGetValue(catalog, out var edges) ? [.. edges] : [];
}
