namespace SilentScan.Core.Optimizer.Ir;

public sealed class EngineErrorException : Exception
{
    public EngineErrorException()
    {
    }

    public EngineErrorException(string message)
        : base(message)
    {
    }

    public EngineErrorException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public EngineErrorException(int number)
        : base($"{number}") => Number = number;

    public int Number { get; }
}

public static class BoundClassCode
{
    public const int Convert = 0x60;

    public const int Xml = 0x77;

    public const int Get = 0xcc;

    public const int Select = 0xcd;

    public const int Project = 0xce;

    public const int OrderBy = 0xd0;

    public const int Join = 0xdc;

    public const int FullOuterJoin = 0xdd;

    public const int LeftOuterJoin = 0xde;

    public const int RightOuterJoin = 0xdf;

    public const int Apply = 0xe2;

    public const int FromList = 0xe3;

    public const int ViewAnchor = 0xef;

    public const int Top = 0xd2;

    public const int GroupBy = 0xd3;

    public const int Update = 0xf0;

    public const int Delete = 0xf2;

    public const int UpdateQuery = 0xf8;

    public const int DeleteQuery = 0xfa;

    public const int SelectQuery = 0xf7;

    public const int QuerySpecification = 0x103;

    public const int ElementList = 0x89;

    public const int StarElement = 0x80;

    public const int DerivedTable = 0xf4;

    public const int Union = 0xd8;

    public const int IntersectExcept = 0xd9;

    public const int UnionAll = 0xda;

    public const int MergeQuery = 0xf9;

    public const int ConstantList = 0x8c;

    public const int ExpressionList = 0x8e;
}

public abstract class ConstantOperator : BoundOperator
{
    private const byte ConstructedState = 1;

    protected ConstantOperator(object arena, TypeInfo type, uint lineNumber)
        : base(arena, type, ConstructedState, lineNumber)
    {
    }

    public override int ClassNo => ScalarClassNo.Constant;

    public bool ProducedByFold { get; set; }
}

public abstract class ConvertOperator : BoundOperator
{
    private const byte ConstructedState = 1;

    protected ConvertOperator(object arena, TypeInfo target, uint flags, int style, uint lineNumber)
        : base(arena, target, ConstructedState, lineNumber)
    {
        Style = style;
        RecordsColumnSource = (flags & 0x10) != 0;
        Option41 = (flags & 0x20) != 0;
        Option43 = (flags & 0x01) != 0;
        Option44 = (flags & 0x02) != 0;
        Option45 = (flags & 0x04) != 0;
        Option46 = (flags & 0x08) != 0;
    }

    public override int ClassNo => BoundClassCode.Convert;

    public int Style { get; private set; }

    public void SetStyle(int style) => Style = style;

    public bool Option41 { get; }

    public bool RecordsColumnSource { get; }

    public bool Option43 { get; }

    public bool Option44 { get; }

    public bool Option45 { get; }

    public bool Option46 { get; }

    public bool Option4C { get; set; } = true;

    public int SourceDatabaseId { get; set; }

    public int SourceObjectId { get; set; }

    public int SourceColumnId { get; set; } = -1;

    public bool MarksFoldedConstantNotNull { get; set; }

    public bool KeepsColumnType { get; set; }
}
public sealed class StatementErrorState
{
    public bool Failed { get; set; }

    public bool LinkedFailed { get; set; }

    public bool HadError => Failed || LinkedFailed;
}
