using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public enum ConversionShowplanElementKind
{
    Convert = 9,
    Style = 10,
}

public enum ConversionShowplanFieldKind
{
    Style = 0xb,
    DataType = 0xc,
    Length = 0xd,
    Precision = 0xe,
    Scale = 0xf,
    Implicit = 0x10,
}

public sealed record ConversionShowplanField(ConversionShowplanFieldKind Kind, int Number, string? Text = null, bool SingleByteText = false);

public sealed class ConversionShowplanElement(ConversionShowplanElementKind kind)
{
    public ConversionShowplanElementKind Kind { get; } = kind;

    public List<ConversionShowplanField> Attributes { get; } = [];

    public List<object> Elements { get; } = [];
}

public abstract class ConversionShowplan(TypeDisplayName typeNames)
{
    private const int NameCapacity = 0x301;

    private const int LargeObjectShownLength = 0x7fffffff;

    private const int StyleArgumentCount = 2;

    protected abstract object? RenderArgument(int index);

    public ConversionShowplanElement Build(TypeInfo target, int style, byte explicitMarker, int argumentCount)
    {
        var convert = new ConversionShowplanElement(ConversionShowplanElementKind.Convert);
        var name = typeNames.Format(target, NameCapacity, false, false, false, true, false);
        convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.DataType, name.Length * 2, name, name.All(c => (c & 0xff00) == 0)));
        AddSizeAttributes(convert, target);

        var styleNumber = style;
        if (argumentCount == StyleArgumentCount)
        {
            var styleElement = new ConversionShowplanElement(ConversionShowplanElementKind.Style);
            if (RenderArgument(1) is { } styleChild)
            {
                styleElement.Elements.Add(styleChild);
            }

            convert.Elements.Add(styleElement);
            styleNumber = 0;
        }

        convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Style, styleNumber));
        convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Implicit, explicitMarker == 0 ? 1 : 0));
        if (RenderArgument(0) is { } child)
        {
            convert.Elements.Add(child);
        }

        return convert;
    }

    private static void AddSizeAttributes(ConversionShowplanElement convert, TypeInfo target)
    {
        var ordinal = target.Ordinal ?? -1;
        if (ordinal is >= ConversionTables.Binary and <= ConversionTables.NVarChar)
        {
            var length = target.Length == TypeInfo.UnlimitedLength || ConversionTables.IsLargeObject(ordinal)
                ? LargeObjectShownLength
                : SafeConversion.MaxLength(target);
            convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Length, length));
        }
        else if (ordinal is ConversionTables.Decimal or ConversionTables.Numeric)
        {
            convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Precision, SafeConversion.Precision(target)));
            convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Scale, SafeConversion.Scale(target)));
        }
        else if (ordinal is ConversionTables.Real or ConversionTables.Float)
        {
            convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Precision, SafeConversion.Precision(target)));
        }
        else if (ordinal >= 0 && ConversionTables.IsVariableTime(ordinal))
        {
            convert.Attributes.Add(new ConversionShowplanField(ConversionShowplanFieldKind.Scale, SafeConversion.Scale(target)));
        }
    }
}
