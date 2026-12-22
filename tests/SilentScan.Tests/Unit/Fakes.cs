using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal sealed class FakeConvertEnvironment : IConvertAndFoldEnvironment, IColumnMetadataSource, IColumnMetadataDatabase, IColumnMetadataObject, IColumnMetadataColumns, IColumnMetadataColumn
{
    public List<string> Calls { get; } = [];

    public List<int> Raised { get; } = [];

    public List<(int First, int Second)> Messages { get; } = [];

    public List<XmlSchemaEntry> Schemas { get; } = [];

    public LineNumberContext LineContext { get; set; }

    public bool ColumnExists { get; set; } = true;

    public TypeInfo ColumnType { get; set; }

    public string ColumnName { get; set; } = "c";

    public StatementErrorState CurrentStatementErrors { get; } = new();

    public bool ContextKeepsVariantConstants { get; set; }

    public bool NativeProcedure { get; set; }

    public bool ExternalEvaluation { get; set; } = true;

    public CompiledFold Compiled { get; set; } = new(null, true);

    public EvaluatedFold Evaluated { get; set; }

    public bool EvaluatesAnyway { get; set; }

    public bool ExecutionLevelIsNativelyCompiled { get; set; }

    public ExecutionLevelStatement ExecutionLevelStatement { get; set; }

    public NativeTargetFacts Target { get; set; }

    public int SourceKind { get; set; }

    public int FinalizedClass { get; set; } = BoundClassCode.Xml;

    public byte FinalizedType { get; set; } = TdsTypeCode.Xml;

    public bool OptionTypesXmlSchemas { get; set; }

    public bool KnownSchema { get; set; }

    public string Name => ColumnName;

    public TypeInfo Type() => ColumnType;

    public IColumnMetadataDatabase? FindDatabase(int databaseId) => this;

    public IColumnMetadataObject? FindObject(int objectId) => this;

    public IColumnMetadataColumns? Columns() => this;

    public IColumnMetadataColumn? FindColumn(int columnId) => ColumnExists ? this : null;

    public IColumnMetadataSource OpenReadOnlyMetadata() => this;

    public bool IsNativelyCompiled(QueryBindState query) => NativeProcedure;

    public NativeTargetFacts NativeTargetOf(QueryBindState query) => Target;

    public bool AllowsExternalEvaluation(BoundExpression expr) => ExternalEvaluation;

    public bool PrepareFold(BoundExpression expr)
    {
        Calls.Add("prepare");
        return true;
    }

    public CompiledFold CompileFold(BoundExpression expr)
    {
        Calls.Add("compile");
        return Compiled;
    }

    public bool EvaluatesWhenNotEvaluable(BoundExpression expr) => EvaluatesAnyway;

    public EvaluatedFold EvaluateFold(BoundExpression expr, bool alternateLargeValueStore)
    {
        Calls.Add("evaluate");
        return Evaluated;
    }

    public BoundExpression GenerateConstant(object? value, TypeInfo type) => new(new FakeConstant(type));

    public void CompleteFold(BoundExpression expr, bool prepared) => Calls.Add("complete");

    public void ReportError(int errorNumber) => Raised.Add(errorNumber);

    public ConvertOperator CreateConvertOperator(object arena, TypeInfo target, uint flags, int style, uint lineNumber) => new FakeConvert(arena, target, flags, style, lineNumber);

    public void ReportErrorWithMessages(int errorNumber, int firstMessage, int secondMessage)
    {
        Raised.Add(errorNumber);
        Messages.Add((firstMessage, secondMessage));
    }

    public int XmlSourceKind(BoundExpression expr) => SourceKind;

    public BoundExpression FinalizeXmlExpression(BoundExpression expr)
    {
        Calls.Add("finalize");
        return new BoundExpression(new FakeOperator(FinalizedClass, new TypeInfo { Xvt = FinalizedType }));
    }

    public BoundExpression TransformPlainConvert(BoundExpression expr)
    {
        Calls.Add("plain");
        return expr;
    }

    public bool ContainsXmlSchema(XmlSchemaEntry entry) => KnownSchema;

    public void AddXmlSchema(XmlSchemaEntry entry) => Schemas.Add(entry);

    public BoundExpression WrapAsXmlSource(TypeInfo target, BoundExpression source)
    {
        Calls.Add("wrap");
        return new BoundExpression(new FakeOperator(BoundClassCode.Xml, target), source);
    }

    public BoundExpression FoldOtherOperator(BoundExpression expr, QueryBindState query)
    {
        Calls.Add("foldOther");
        return expr;
    }
}

internal sealed class FakeOperator : BoundOperator
{
    private readonly int _classNo;

    public FakeOperator(int classNo, TypeInfo type = default)
        : base(Fake.Arena, type, 1, 0) => _classNo = classNo;

    public override int ClassNo => _classNo;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

    public override void AfterCopy(BoundExpression node)
    {
    }
}

internal sealed class FakeConstant : ConstantOperator
{
    public FakeConstant(TypeInfo type)
        : base(Fake.Arena, type, 0) => SetType(type);

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

    public override void AfterCopy(BoundExpression node)
    {
    }
}

internal sealed class FakeConvert : ConvertOperator
{
    public FakeConvert(object arena, TypeInfo target, uint flags = 0, int style = 0, uint lineNumber = 0)
        : base(arena, target, flags, style, lineNumber)
    {
    }

    public FakeConvert(TypeInfo target)
        : this(Fake.Arena, target)
    {
    }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

    public override void AfterCopy(BoundExpression node)
    {
    }
}

internal static class Fake
{
    public static readonly object Arena = new();
}

internal sealed class FakeColumnValue() : ColumnValueReference("c", 0)
{
    public bool Describes { get; init; } = true;

    public override int ColumnId() => 7;

    public override bool DescribesColumn() => Describes;
}
