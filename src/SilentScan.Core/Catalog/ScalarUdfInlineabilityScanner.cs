using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Catalog;

public static class ScalarUdfInlineabilityScanner
{
    private static readonly HashSet<string> TimeDependentIntrinsics = new(StringComparer.OrdinalIgnoreCase)
    {
        "GETDATE", "GETUTCDATE", "SYSDATETIME", "SYSUTCDATETIME", "SYSDATETIMEOFFSET", "GET_TRANSMISSION_STATUS",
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

    private static readonly ConditionalWeakTable<DatabaseCatalog, List<(string Caller, string Callee)>> CallGraphsByCatalog = [];

    public static (string? Blocker, int TableReferenceCount) FindBlocker(
        StatementList? body, string ownQualifiedName, DatabaseCatalog catalog,
        IList<ProcedureParameter>? parameters = null, IList<FunctionOption>? options = null)
    {
        if (parameters is not null)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.DataType is UserDataTypeReference userType
                    && catalog.Find(SchemaObjectNameHelper.Qualify(userType.Name)) is { Kind: CatalogTableKind.TableType })
                {
                    return ($"table-valued parameter {parameter.VariableName.Value}", 0);
                }
            }
        }

        if (options is not null)
        {
            if (options.Any(option => option.OptionKind == FunctionOptionKind.ExecuteAs))
            {
                return ("EXECUTE AS clause", 0);
            }

            if (options.OfType<InlineFunctionOption>().Any(option => option.OptionState == OptionState.Off))
            {
                return ("WITH INLINE = OFF", 0);
            }
        }

        if (body is null)
        {
            return (null, 0);
        }

        var visitor = new Visitor(ownQualifiedName, catalog);
        body.Accept(visitor);
        return (visitor.Blocker, visitor.TableReferenceCount);
    }

    private sealed class Visitor(string ownQualifiedName, DatabaseCatalog catalog) : TSqlFragmentVisitor
    {
        private const int MaxConditionalReEvaluations = 10;

        private readonly Dictionary<string, int> _conditionalReEvalCounts = new(StringComparer.OrdinalIgnoreCase);

        private int _returnStatementCount;

        private int _conditionalDepth;

        public string? Blocker { get; private set; }

        public int TableReferenceCount { get; private set; }

        public override void ExplicitVisit(IfStatement node)
        {
            node.Predicate?.Accept(this);
            _conditionalDepth++;
            try
            {
                node.ThenStatement?.Accept(this);
                node.ElseStatement?.Accept(this);
            }
            finally
            {
                _conditionalDepth--;
            }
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

            if (node.OrderByClause is not null && node.TopRowFilter is null && node.OffsetClause is null)
            {
                Report("ORDER BY without TOP");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget)
            {
                var qualifiedName = SchemaObjectNameHelper.QualifyFunctionCall(node);
                if (catalog.IdentifierComparer.Equals(qualifiedName, ownQualifiedName))
                {
                    Report("recursive self-reference");
                }
                else if (catalog.TryGetScalarUdfInfo(qualifiedName, out var calleeInfo))
                {
                    if (calleeInfo is { InlineabilityBlocker: { Length: > 0 } } or { EngineIsInlineable: false })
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
            else if (node.CallTarget is ExpressionCallTarget
                && node.FunctionName is { Value: { } xmlMethodName } && XmlInstanceMethods.Contains(xmlMethodName))
            {
                Report($"XML data-type method .{xmlMethodName}()");
            }
            else if (node.FunctionName is { Value: { } functionName } && TimeDependentIntrinsics.Contains(functionName))
            {
                Report($"time-dependent intrinsic {functionName.ToUpperInvariant()}()");
            }

            base.ExplicitVisit(node);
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

            if (_conditionalDepth > 0 && node.Variable?.Name is { } varName && node.Expression is { } expr
                && (node.AssignmentKind != AssignmentKind.Equals || ReferencesVariable(expr, varName)))
            {
                var count = _conditionalReEvalCounts.GetValueOrDefault(varName) + 1;
                _conditionalReEvalCounts[varName] = count;
                if (count > MaxConditionalReEvaluations)
                {
                    Report($"conditional variable re-evaluation threshold exceeded on {varName}");
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(GlobalVariableExpression node)
        {
            if (node.Name is { } name && NonInlineableGlobalVariables.Contains(name))
            {
                Report(name.ToUpperInvariant());
            }

            base.ExplicitVisit(node);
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
}
