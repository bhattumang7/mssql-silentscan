namespace SilentScan.Core.Optimizer.Ir;

public sealed class ComputedValueReference : ValueReference
{
    public const byte ComputedKind = 1;

    public IEqualityComparer<string>? Names { get; set; }

    public override IEqualityComparer<string> NameComparer => Names ?? base.NameComparer;

    public ComputedValueReference(string name, int collationWord, bool explicitlyNamed)
        : base(name, collationWord) => NameOrigin = explicitlyNamed ? ExplicitNameBit : (byte)0;

    public const byte ExplicitNameBit = 8;

    public override byte Kind => ComputedKind;

    public byte NameOrigin { get; set; }

    public byte ElementFlags { get; set; }

    public bool IsMutator { get; set; }

    public int ColumnFlags { get; set; }

    public IReadOnlyList<string>? Qualifier { get; set; }

    public BoundExpression? Element { get; set; }

    public bool InnerSideMarked { get; private set; }

    public override byte TypeByte =>
        Element?.Children[0]?.Operator.Type.Xvt ?? base.TypeByte;

    public override void MarkNullExtended() => InnerSideMarked = true;
}

public abstract class ProjectElementOperator : BoundOperator
{
    public const int ProjectElementClassNo = 0x8a;

    protected ProjectElementOperator(object arena, uint lineNumber, ComputedValueReference value)
        : base(arena, EmptyType, 0, lineNumber) => Value = value;

    public override int ClassNo => ProjectElementClassNo;

    public ComputedValueReference Value { get; }
}

public interface IProjectElementEnvironment : ILineContextSource
{
    ProjectElementOperator CreateProjectElement(object arena, ComputedValueReference value, uint lineNumber);

    bool DerivedMarkOf(ValueReference reference);

    uint NextColumnNumber();
}

public static class ProjectElementBinding
{
    private const byte DerivedKind = 3;

    private const byte DerivedElementBit = 1;

    private const byte BoundWhileParsingBit = 0x10;

    private const byte ParsingStatementBit = 2;

    private const int ParsingMode = 2;

    private const int InheritedNameMask = unchecked((int)0xfffbffff);

    private const int LongestPrefixedName = 4;

    public static ValueReference? SimpleColumn(BoundExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.Operator.ClassNo != ScalarClassNo.Identifier)
        {
            return null;
        }

        var value = ((IdentifierOperator)expression.Operator).Value;
        return value.Kind == ValueReferenceKind.Variable ? null : value;
    }

    public static bool IsBoundWhileParsing(LineNumberContext context) =>
        context.HasContextObject && context.ContextByteA1 != 0
        && (context.StatementByte20 & ParsingStatementBit) != 0 && context.StatementMode == ParsingMode;

    public static BoundExpression Generate(object arena, string name, BoundExpression? expression, int collationWord, IProjectElementEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(environment);
        var explicitlyNamed = name.Length != 0;
        var column = expression is null ? null : SimpleColumn(expression);
        var columnFlags = 0;
        if (!explicitlyNamed && column is not null)
        {
            name = column.Name;
            if (column.Kind == ValueReferenceKind.FixedColumn)
            {
                columnFlags = ((FixedColumnValueReference)column).ColumnWord;
            }
            else if (column.Kind == ValueReferenceKind.MultiPartColumn)
            {
                name = ((MultiPartValueReference)column).Parts[^1];
            }
        }

        var value = new ComputedValueReference(name, collationWord, explicitlyNamed);
        if (IsBoundWhileParsing(environment.LineContext))
        {
            value.NameFlags |= BoundWhileParsingBit;
        }

        return Finish(arena, expression, value, columnFlags, environment);
    }

    public static void Decorate(ProjectElementOperator element, BoundExpression node, IProjectElementEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(environment);
        var value = element.Value;
        var child = node.Children[0] ?? throw new ArgumentException("The element has no expression.", nameof(node));
        var column = SimpleColumn(child);
        if (column is null || (column.Kind == DerivedKind && environment.DerivedMarkOf(column)))
        {
            value.ElementFlags |= DerivedElementBit;
        }

        value.Number = environment.NextColumnNumber();
        UpdateColumnName(value);
    }

    public static void UpdateColumnName(ComputedValueReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var child = value.Element?.Children[0] ?? throw new ArgumentException("The column has no element expression.", nameof(value));
        var column = SimpleColumn(child);
        if ((value.ColumnFlags & InheritedNameMask) != 0 && column is not null)
        {
            value.Name = column.Name;
        }

        if ((value.NameOrigin & ComputedValueReference.ExplicitNameBit) == 0 && column is null
            && child.Operator.ClassNo != ScalarClassNo.Constant)
        {
            value.Name = "";
        }
    }

    private static BoundExpression Finish(object arena, BoundExpression? expression, ComputedValueReference value, int columnFlags, IProjectElementEnvironment environment)
    {
        if (expression is not null && SimpleColumn(expression) is { } column)
        {
            if (column.Kind == ValueReferenceKind.FixedColumn)
            {
                value.Qualifier = ((FixedColumnValueReference)column).ObjectName;
            }
            else if (column.Kind == ValueReferenceKind.MultiPartColumn)
            {
                value.Qualifier = PrefixOf(((MultiPartValueReference)column).Parts);
            }
        }

        value.ColumnFlags = columnFlags;
        var element = environment.CreateProjectElement(arena, value, environment.LineContext.Read());
        var node = new BoundExpression(element, expression);
        value.Element = node;
        return node;
    }

    private static IReadOnlyList<string>? PrefixOf(IReadOnlyList<string> parts) =>
        parts.Count > LongestPrefixedName ? null : [.. parts.Take(parts.Count - 1)];
}
