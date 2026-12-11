using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class AmbiguousDateLiteralConversionScanner
{
    [GeneratedRegex(@"^(\d{1,2})([/.\-])(\d{1,2})\2(\d{2}|\d{4})(?:\s+\d{1,2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:\s*[AaPp][Mm])?)?$")]
    private static partial Regex AmbiguousDatePattern { get; }

    [GeneratedRegex(@"^\d{4}([/.\-])(\d{1,2})\1(\d{1,2})(?:\s+\d{1,2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:\s*[AaPp][Mm])?)?$")]
    private static partial Regex AmbiguousYearFirstDatePattern { get; }

    internal static bool IsAmbiguousDateLiteral(string text)
    {
        var match = AmbiguousDatePattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        var first = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var second = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);

        if (first is < 1 or > 12 || second is < 1 or > 12)
        {
            return false;
        }

        return first != second || IsReadYearFirstAsAnotherDay(match.Groups[4].Value, first);
    }

    private static bool IsReadYearFirstAsAnotherDay(string year, int monthAndDay)
    {
        if (year.Length != 2)
        {
            return false;
        }

        var last = int.Parse(year, System.Globalization.CultureInfo.InvariantCulture);
        return last is >= 1 and <= 28 && last != monthAndDay;
    }

    internal static bool IsAmbiguousYearFirstDateLiteral(string text)
    {
        var match = AmbiguousYearFirstDatePattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        var month = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var day = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);

        return month is >= 1 and <= 12 && day is >= 1 and <= 12 && month != day;
    }

    public static IReadOnlyList<AmbiguousDateLiteralConversionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var effectiveCatalog = catalog ?? new DatabaseCatalog();
        var rule = CreateRule(parseResult.SourcePath, effectiveCatalog);
        var walker = new ModuleWalker(parseResult.SourcePath, effectiveCatalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<AmbiguousDateLiteralConversionFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private static readonly HashSet<string> DateArgumentFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "YEAR", "MONTH", "DAY", "EOMONTH",
    };

    private static readonly HashSet<string> DateTimeArgumentFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATEADD", "ISDATE",
    };

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        private static readonly SqlType LegacyDateTime = new(SqlTypeCategory.DateTime);

        private static readonly SqlType AnyDate = new(SqlTypeCategory.DateTime2);

        private readonly HashSet<(int Line, int Column)> _reported = [];

        public List<AmbiguousDateLiteralConversionFinding> Findings { get; } = [];

        private bool _sessionFormatPinned;

        public new void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            base.OnEnterProcedureOrFunctionBody(node, walker);
            _sessionFormatPinned = false;
        }

        public new void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker)
        {
            base.OnEnterTSqlBatch(node, walker);
            _sessionFormatPinned = false;
        }

        public void OnEnterSetCommandStatement(SetCommandStatement node, ModuleWalker walker)
        {
            if (node.Commands.OfType<GeneralSetCommand>().Any(c => c.CommandType is GeneralSetCommandType.DateFormat or GeneralSetCommandType.Language))
            {
                _sessionFormatPinned = true;
            }
        }

        public void OnEnterCastCall(CastCall node, ModuleWalker walker) =>
            Inspect(Resolve(node.DataType), node.Parameter);

        public void OnEnterTryCastCall(TryCastCall node, ModuleWalker walker) =>
            Inspect(Resolve(node.DataType), node.Parameter);

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker)
        {
            if (node.Style is null)
            {
                Inspect(Resolve(node.DataType), node.Parameter);
            }
        }

        public void OnEnterTryConvertCall(TryConvertCall node, ModuleWalker walker)
        {
            if (node.Style is null)
            {
                Inspect(Resolve(node.DataType), node.Parameter);
            }
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            var name = node.FunctionName.Value;
            var target = DateTimeArgumentFunctions.Contains(name) ? LegacyDateTime : null;
            target ??= DateArgumentFunctions.Contains(name) ? AnyDate : null;
            if (node.CallTarget is not null || target is null)
            {
                return;
            }

            foreach (var argument in node.Parameters)
            {
                Inspect(target, argument);
            }
        }

        public new void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            base.OnEnterDeclareVariableStatement(node, walker);
            foreach (var declaration in node.Declarations.Where(d => d.Value is not null))
            {
                Inspect(VariableTypes.GetValueOrDefault(declaration.VariableName.Value), declaration.Value);
            }
        }

        public void OnEnterSetVariableStatement(SetVariableStatement node, ModuleWalker walker)
        {
            if (node.Expression is { } expression)
            {
                Inspect(VariableTypes.GetValueOrDefault(node.Variable.Name), expression);
            }
        }

        public void OnEnterSelectSetVariable(SelectSetVariable node, ModuleWalker walker) =>
            Inspect(VariableTypes.GetValueOrDefault(node.Variable.Name), node.Expression);

        public void OnEnterExecuteStatement(ExecuteStatement node, ModuleWalker walker)
        {
            if (node.ExecuteSpecification?.ExecutableEntity is not ExecutableProcedureReference { ProcedureReference.ProcedureReference.Name: { } name } procedure
                || !Catalog.TryGetProcedureParameters(Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(name)), out var formals))
            {
                return;
            }

            for (var position = 0; position < procedure.Parameters.Count; position++)
            {
                var argument = procedure.Parameters[position];
                var formal = argument.Variable is { } named
                    ? formals.FirstOrDefault(f => Catalog.IdentifierComparer.Equals(f.Name, named.Name))
                    : formals.ElementAtOrDefault(position);
                Inspect(formal?.Type, argument.ParameterValue);
            }
        }

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            InspectAgainstVariable(node.FirstExpression, node.SecondExpression);
            InspectAgainstVariable(node.SecondExpression, node.FirstExpression);
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectPredicate(condition, chain, walker));

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectPredicate(condition, chain, walker));

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            InspectLeaves(node, scopeChain, walker);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, (condition, chain) => InspectPredicate(condition, chain, walker));
            foreach (var clause in node.UpdateSpecification.SetClauses.OfType<AssignmentSetClause>())
            {
                if (clause.Column is { } column)
                {
                    Inspect(TypeOf(column, scopeChain, walker), clause.NewValue);
                }
            }
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker)
        {
            var specification = node.InsertSpecification;
            if (specification.InsertSource is not ValuesInsertSource values
                || DmlWriteTargetResolver.FindTable(specification.Target, walker.CurrentProcScope, Catalog) is not { } table)
            {
                return;
            }

            var columns = DmlWriteTargetResolver.InsertColumns(specification.Columns, table, Catalog.IdentifierComparer);
            foreach (var columnValues in values.RowValues.Select(row => row.ColumnValues))
            {
                for (var i = 0; i < Math.Min(columnValues.Count, columns.Count); i++)
                {
                    Inspect(columns[i]?.Type, columnValues[i]);
                }
            }
        }

        private void InspectAgainstVariable(ScalarExpression operand, ScalarExpression other)
        {
            if (operand is VariableReference variable)
            {
                Inspect(VariableTypes.GetValueOrDefault(variable.Name), other);
            }
        }

        private void InspectPredicate(BooleanExpression condition, ScopeChain scopeChain, ModuleWalker walker) =>
            InspectLeaves(condition, scopeChain, walker);

        private void InspectLeaves(TSqlFragment condition, ScopeChain scopeChain, ModuleWalker walker)
        {
            var collector = new PredicateLeafCollector();
            condition.Accept(collector);
            foreach (var leaf in collector.Leaves)
            {
                switch (leaf)
                {
                    case BooleanComparisonExpression comparison:
                        InspectComparedValues(comparison.FirstExpression, [comparison.SecondExpression], scopeChain, walker);
                        InspectComparedValues(comparison.SecondExpression, [comparison.FirstExpression], scopeChain, walker);
                        break;
                    case BooleanTernaryExpression ternary:
                        InspectComparedValues(ternary.FirstExpression, [ternary.SecondExpression, ternary.ThirdExpression], scopeChain, walker);
                        break;
                    case InPredicate { Subquery: null } inList:
                        InspectComparedValues(inList.Expression, inList.Values, scopeChain, walker);
                        break;
                }
            }
        }

        private void InspectComparedValues(ScalarExpression operand, IEnumerable<ScalarExpression> others, ScopeChain scopeChain, ModuleWalker walker)
        {
            var literals = others.Where(other => other is StringLiteral).ToList();
            if (literals.Count == 0 || operand is StringLiteral)
            {
                return;
            }

            var type = TypeOf(operand, scopeChain, walker);
            literals.ForEach(literal => Inspect(type, literal));
        }

        private SqlType? TypeOf(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker) =>
            ScalarExpressionResolver.ResolveScalarType(
                expression, scopeChain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, Catalog.TypeAliases, Catalog, VariableTypes));

        private SqlType? Resolve(DataTypeReference dataType) =>
            SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, Catalog.TypeAliases);

        private void Inspect(SqlType? target, ScalarExpression? value)
        {
            if (target is not { Category: SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset }
                || value is not StringLiteral stringLiteral
                || _sessionFormatPinned)
            {
                return;
            }

            var isAmbiguous = IsAmbiguousDateLiteral(stringLiteral.Value)
                || (target.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime && IsAmbiguousYearFirstDateLiteral(stringLiteral.Value));

            if (isAmbiguous && _reported.Add((stringLiteral.StartLine, stringLiteral.StartColumn)))
            {
                Findings.Add(new AmbiguousDateLiteralConversionFinding(
                    stringLiteral.Value, sourcePath, stringLiteral.StartLine, stringLiteral.StartColumn));
            }
        }
    }
}
