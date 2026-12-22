using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record BoundOutputColumn(string Name, TypeInfo Type);

public sealed class SelectFrame(NameLookupScope? outer)
{
    public NameLookupScope? Outer { get; } = outer;

    public ColumnNameSpace? NameSpace { get; set; }

    public int State { get; set; }

    public byte Byte54 { get; set; }

    public byte Byte55 { get; set; }

    public byte Byte56 { get; set; }

    public BoundExpression? Grouping { get; set; }
}

public sealed class SelectBinder : IGroupingEnvironment
{
    private const int InvalidColumn = 207;

    private const int AmbiguousColumn = 209;

    private const int DistinctTypeError = 421;

    private const int DistinctCollationError = 446;

    private const byte ImplicitLabel = 2;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    private const int SelectClause = 2;

    private const int HavingClause = 7;

    private readonly BindSession session;

    private readonly BindColumnSession lookup;

    private readonly ScalarDerivation derivation;

    private int clause = SelectClause;

    private BoundExpression? activeGrouping;

    private readonly TableBinding? enclosing;

    public SelectBinder(BindSession session, TableBinding? enclosing = null)
    {
        this.enclosing = enclosing;
        ArgumentNullException.ThrowIfNull(session);
        this.session = session;
        lookup = BindColumnSession.For(session);
        derivation = new ScalarDerivation(session);
    }

    private readonly QueryBindState query = new() { ClassNo = BoundClassCode.SelectQuery };

    public object Arena => derivation.Arena;

    public bool UdfInliningGroupByFixActive => false;

    public bool SessionGroupByFixBit => false;

    public IReadOnlyList<BoundOutputColumn> Bind(BoundExpression tree)
    {
        var frame = new SelectFrame(null);
        BindOperator(tree, frame);
        if (HasErrors)
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }

        return ((SelectQueryOperator)tree.Operator).Output;
    }

    public void Report(EngineError raised) => session.Report(raised);

    public GroupingBindScope? ScopeOf(ValueReference reference) =>
        activeGrouping is null || reference is not TableColumnValueReference ? null : new GroupingBindScope { ClauseKind = clause, GroupingExpression = activeGrouping };

    public IReadOnlyList<ValueReference>? GroupByListOf(BoundOperator groupBy) => [.. ((GroupByOperator)groupBy).Grouping];

    public ValueReference? FindInProjectList(BoundExpression projectList, BoundExpression expression) =>
        throw new NotSupportedException(nameof(FindInProjectList));

    public bool AlgebraicallyMatches(BoundExpression expression, BoundExpression candidate) =>
        ProjectElementBinding.SimpleColumn(expression) is { } left
        && ProjectElementBinding.SimpleColumn(candidate) is { } right
        && ReferenceEquals(left, right);

    public bool ChecksGroupingBelow(BoundOperator child) => child is not BoundAggregate;

    public string ObjectNameOf(ValueReference reference)
    {
        var table = (reference as TableColumnValueReference)?.Table ?? throw new NotSupportedException(nameof(ObjectNameOf));
        if (table.GetExposedName() is not { } name)
        {
            return table.DisplayName;
        }

        return string.IsNullOrEmpty(name.Schema) ? name.ObjectName ?? string.Empty : $"{name.Schema}.{name.ObjectName}";
    }

    internal void BindOperator(BoundExpression node, SelectFrame frame) =>
        ((RelationalOperator)node.Operator).Bind(node, this, frame);

    internal void BindGet(BoundExpression node, GetOperator operation, SelectFrame frame)
    {
        var table = new TableBinding
        {
            ParsedName = operation.Name,
            ReferenceName = new BindName(operation.Name.ObjectName!, operation.Name.Count),
            DisplayName = operation.Name.ObjectName!,
            ErrorLine = (int)operation.LineNumber,
            Enclosing = enclosing,
        };
        var access = session.Catalog.Access ?? throw new NotSupportedException("binding without catalog access");
        new BoundTableMetadataBinder(operation.QualifiedName, session, lookup).Bind(table, query, new TableBindSession(), session);
        StopOnFatal();
        if (table.Found is null)
        {
            throw new NotSupportedException("binding after a missing table");
        }

        operation.Table = table;
        if (table.TypeCode == TableObjectKinds.View)
        {
            BindView(node, operation, table, query, access, frame);
            return;
        }

        if (table.TypeCode != TableObjectKinds.UserTable)
        {
            throw new NotSupportedException($"table source of type {table.TypeCode}");
        }

        frame.NameSpace = new BoundTableNameSpace(lookup, table) { Alias = operation.Correlation };
    }

    private void BindView(BoundExpression node, GetOperator operation, TableBinding table, QueryBindState query, ICatalogAccess access, SelectFrame frame)
    {
        var binder = new BoundViewReferenceBinder(session, operation.QualifiedName, new SelectBinder(session, table));
        table.ColumnCount = 0;
        var resolution = binder.Resolve(new ViewAnchorState { Table = table }, query, access, new ViewBindSession(), session);
        StopOnFatal();
        var body = binder.Body;
        if (!resolution.Succeeded || body is null)
        {
            throw new NotSupportedException($"recompilation of view {operation.QualifiedName}");
        }

        throw new NotSupportedException("view name space construction");
    }

    internal QueryBindState QueryState => query;

    internal void ValidateNamespace(ColumnNameSpace? space)
    {
        if (space is null && HasErrors)
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }
    }

    internal JoinNameSpace JoinSpaces(ColumnNameSpace? left, ColumnNameSpace? right, BoundJoinType type) =>
        new(lookup, left ?? throw new NotSupportedException("join of a missing name space"), right ?? throw new NotSupportedException("join of a missing name space"), (int)type);

    internal NameLookupScope CorrelatedScope(SelectFrame frame, byte flags57) =>
        new() { Session = lookup, NameSpace = frame.NameSpace, Parent = frame.Outer, Flags57 = flags57 };

    internal void CheckGroupingAt(BoundExpression predicate, SelectFrame frame)
    {
        if (frame.Grouping is { } grouping)
        {
            CheckGrouping([predicate], grouping, frame.State);
        }
    }

    internal IEqualityComparer<string> ColumnNames => lookup.CurrentDatabaseNames;

    internal ValueReference BindElement(BoundExpression element, SelectFrame frame)
    {
        var expression = element.Children[0]!;
        var value = ((SelectElementOperator)element.Operator).Value;
        BindScalar(expression, frame, true);
        value.Element = element;
        ((ComputedValueReference)value).Names = ColumnNames;
        if (frame.Grouping is { } grouping)
        {
            CheckGrouping([expression], grouping, SelectClause);
        }

        return value;
    }

    internal QuerySpecificationNameSpace SelectListSpace(ColumnHash columns, IReadOnlyList<ValueReference> values) => new(lookup, columns, values);

    internal BoundExpression GenDistinct(BoundExpression input, IReadOnlyList<ValueReference> columns)
    {
        foreach (var column in columns.Cast<ComputedValueReference>())
        {
            var expression = column.Element!.Children[0]!;
            var type = expression.Operator.Type;
            if (ComparableTypes.IsComparable(type, session.Settings.ComparesVectorsUnderInternalSecurity, _ => true))
            {
                continue;
            }

            var number = TypeComparabilityCheck.IsCharacter(type) ? DistinctCollationError : DistinctTypeError;
            Report(new EngineError(number, ErrorSeverity, 1, column.Name) { Line = expression.Operator.LineNumber });
        }

        var distinct = new GroupByOperator(Arena, BoundClassCode.GroupBy, input.Operator.LineNumber);
        foreach (var column in columns)
        {
            distinct.Grouping.Add(column);
        }

        return new BoundExpression(distinct, input);
    }

    private void CheckGrouping(IEnumerable<BoundExpression> expressions, BoundExpression grouping, int kind)
    {
        clause = kind;
        activeGrouping = grouping;
        foreach (var expression in expressions.Where(expression => ChecksGroupingBelow(expression.Operator)))
        {
            GroupingChecks.ReportErrors(expression, this);
        }

        activeGrouping = null;
    }

    internal void BindPredicate(BoundExpression predicate, SelectFrame frame)
    {
        BindScalar(predicate, frame, true);
    }

    internal void BindScalar(BoundExpression expression, SelectFrame frame, bool derive)
    {
        Resolve(expression, frame);
        if (!derive || HasErrors)
        {
            return;
        }

        if (!ScalarTreeTypeDerivation.Derive(expression, derivation, false, true))
        {
            if (!HasErrors)
            {
                throw new NotSupportedException("type derivation failed without an error");
            }

            return;
        }

        RefuseFolding(expression);
    }

    private static void RefuseFolding(BoundExpression expression)
    {
        if (expression.Children.Length > 0 && expression.Operator is not BoundAggregate
            && expression.Children.All(child => child?.Operator is BoundConstant))
        {
            throw new NotSupportedException("constant folding");
        }

        foreach (var child in expression.Children)
        {
            if (child is not null)
            {
                RefuseFolding(child);
            }
        }
    }

    private void Resolve(BoundExpression expression, SelectFrame frame)
    {
        foreach (var child in expression.Children)
        {
            if (child is not null)
            {
                Resolve(child, frame);
            }
        }

        if (expression.Operator is not IdentifierOperator { Value: MultiPartValueReference name } identifier)
        {
            return;
        }

        var parts = name.Parts;
        if (parts.Count > 3)
        {
            throw new NotSupportedException("column name with a database or property part");
        }

        ObjectNameParts? prefix = parts.Count == 1
            ? null
            : new ObjectNameParts(null, null, parts.Count == 3 ? parts[0] : null, parts[^2], parts.Count - 1);
        var scope = new NameLookupScope { Session = lookup, NameSpace = frame.NameSpace, Parent = frame.Outer };
        var result = new LookupResult();
        switch (scope.LookupColumn(ColumnAttributes.None, new ColumnQualifier(0, 0, prefix, 0, 0, 0, 0), parts[^1], result))
        {
            case ColumnLookupStatus.Found:
                var column = result.RequireColumn() as TableColumnValueReference
                    ?? throw new NotSupportedException("column that is not a table column");
                identifier.Value = column;
                identifier.SetType(column.Type);
                identifier.Coercibility = ImplicitLabel;
                break;
            case ColumnLookupStatus.Missing:
                Fail(InvalidColumn, identifier.LineNumber, parts[^1]);
                break;
            case ColumnLookupStatus.Ambiguous:
                Fail(AmbiguousColumn, identifier.LineNumber, parts[^1]);
                break;
            default:
                throw new NotSupportedException("multi-part name that no table prefix matches");
        }
    }

    private void Fail(int number, uint line, params object[] arguments)
    {
        session.Report(new EngineError(number, ErrorSeverity, 1, arguments) { Line = line });
    }

    internal bool HasErrors => session.Errors.Raised.Count > 0;

    private void StopOnFatal()
    {
        if (session.Errors.Raised.Any(raised => raised.Severity >= FatalSeverity))
        {
            throw new EngineErrorException(session.Errors.Raised[0].Number);
        }
    }
}
