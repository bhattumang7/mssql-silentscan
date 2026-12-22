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
