using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class BinderCollationNameTests
{
    private sealed class Host : ICollationHost
    {
        public byte Utf8FeatureByte { get; init; } = 1;

        public byte GlobalTraceByte { get; init; }

        public byte ModernJapaneseFeatureByte { get; init; } = 1;

        public int Converted { get; init; } = 1;

        public int Lead { get; init; } = 1;

        public int Error { get; init; }

        public List<(int CodePage, byte Value)> LeadTests { get; } = [];

        public int ConvertProbeCharacter(int codePage) => Converted;

        public int TestLeadByte(int codePage, byte value)
        {
            LeadTests.Add((codePage, value));
            return Lead;
        }

        public int LastSystemError() => Error;
    }

    private static uint Word(string name) =>
        CollationWords.TryGet(name, out var word) ? unchecked((uint)word) : throw new InvalidOperationException(name);

    private static IEnumerable<string> AllNames()
    {
        using var stream = typeof(CollationWords).Assembly.GetManifestResourceStream("SilentScan.Core.Optimizer.Ir.CollationWords.csv")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            yield return line[..line.IndexOf(',', StringComparison.Ordinal)];
        }
    }

    [Fact]
    public void EveryCataloguedNameComesBackFromItsWord()
    {
        var host = new Host();
        var wrong = AllNames()
            .Select(name => (name, actual: CollationNames.NameOf(Word(name), 0x100, host)?.Text))
            .Where(pair => !string.Equals(pair.name, pair.actual, StringComparison.OrdinalIgnoreCase))
            .Select(pair => $"{pair.name} {Word(pair.name):x} -> {pair.actual}")
            .ToList();

        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void VersionLimit(byte version, bool expected) => Assert.Equal(expected, CollationNames.IsKnownVersion(version));

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(0, 0, false)]
    [InlineData(1, 0x7f, true)]
    [InlineData(1, 0x80, false)]
    public void Utf8Switch(byte feature, byte trace, bool expected) =>
        Assert.Equal(expected, CollationNames.Utf8CollationsEnabled(new Host { Utf8FeatureByte = feature, GlobalTraceByte = trace }));

    [Fact]
    public void JapaneseSwitch()
    {
        Assert.True(CollationNames.ModernJapaneseCollationsEnabled(new Host()));
        Assert.False(CollationNames.ModernJapaneseCollationsEnabled(new Host { ModernJapaneseFeatureByte = 0 }));
    }

    [Theory]
    [InlineData(0x180u, true)]
    [InlineData(0x100u, false)]
    [InlineData(0x80u, false)]
    public void Version160Bits(uint word, bool expected) => Assert.Equal(expected, CollationNames.IsValidVersion160(word));

    [Theory]
    [InlineData(0x8u, true)]
    [InlineData(0x64u, true)]
    [InlineData(0x65u, false)]
    [InlineData(0x10008u, true)]
    [InlineData(0x10c08u, false)]
    [InlineData(0x808u, true)]
    [InlineData(0xc08u, true)]
    [InlineData(0x1808u, false)]
    [InlineData(0x5c08u, false)]
    [InlineData(0x308u, false)]
    [InlineData(0x508u, false)]
    [InlineData(0xa0008u, false)]
    [InlineData(0x1000008u, false)]
    [InlineData(0x34000008u, true)]
    [InlineData(0x60010u, false)]
    [InlineData(0x70010u, true)]
    [InlineData(0x80008u, false)]
    [InlineData(0x80588u, true)]
    [InlineData(0x80488u, false)]
    [InlineData(0x80508u, false)]
    [InlineData(0x60710u, true)]
    [InlineData(0x60610u, false)]
    public void Validity(uint word, bool expected) => Assert.Equal(expected, CollationNames.IsValid(word, false, new Host()));

    [Fact]
    public void Utf8NeedsSupplementaryOrLatinBinaryTwo()
    {
        var host = new Host();

        Assert.False(CollationNames.IsValid(0x88, false, host));
        Assert.True(CollationNames.IsValid(0x40888, false, host));
        Assert.False(CollationNames.IsValid(0x20888, false, host));
        Assert.False(CollationNames.IsValid(0x40887, false, host));
        Assert.True(CollationNames.IsValid(0x40188, false, host));
        Assert.False(CollationNames.IsValid(0x40888, false, new Host { Utf8FeatureByte = 0 }));
    }

    [Fact]
    public void JapaneseVersionNeedsTheSwitch() =>
        Assert.False(CollationNames.IsValid(0x70010, false, new Host { ModernJapaneseFeatureByte = 0 }));

    [Fact]
    public void CodePageCheckUsesTheOperatingSystem()
    {
        var failing = new Host { Converted = 0, Lead = 0, Error = 87 };
        var otherFailure = new Host { Converted = 0, Lead = 0, Error = 5 };

        Assert.False(CollationNames.IsCodePageSupported(0x409, failing));
        Assert.True(CollationNames.IsCodePageSupported(0x409, otherFailure));
        Assert.True(CollationNames.IsCodePageSupported(0x409, new Host { Error = 87 }));
        Assert.False(CollationNames.IsValid(0x409, true, failing));
        Assert.True(CollationNames.IsValid(0x409, false, failing));
    }

    [Theory]
    [InlineData(16u, 932, 0x81)]
    [InlineData(17u, 949, 0x81)]
    [InlineData(36u, 936, 0xa1)]
    [InlineData(3u, 950, 0xa1)]
    public void DoubleByteCodePagesTestALeadByte(uint index, int codePage, int value)
    {
        var host = new Host();

        Assert.True(CollationNames.IsCodePageSupported(index, host));
        Assert.Equal((codePage, (byte)value), Assert.Single(host.LeadTests));
        Assert.False(CollationNames.IsCodePageSupported(index, new Host { Converted = 0, Error = 87 }));
        Assert.False(CollationNames.IsCodePageSupported(index, new Host { Lead = 0, Error = 87 }));
        Assert.True(CollationNames.IsCodePageSupported(index, new Host { Lead = 0, Error = 5 }));
    }

    [Fact]
    public void CodePointNameNeedsItsFullLength()
    {
        Assert.Equal(new CollationName("UNICODE_CODEPOINT", 34), CollationNames.NonStandardName(0xc08, 34));
        Assert.Null(CollationNames.NonStandardName(0xc08, 33));
    }

    [Theory]
    [InlineData(0x34000008u, "Compatibility_52_409_0")]
    [InlineData(0x3400f208u, "Compatibility_52_409_3000b")]
    [InlineData(0x34002008u, "Compatibility_52_409_2")]
    [InlineData(0x34010008u, "Compatibility_52_8200_0")]
    [InlineData(0x34000808u, "Compatibility_52_8200_0")]
    public void CompatibilityNames(uint word, string expected)
    {
        Assert.Equal(expected, CollationNames.NonStandardName(word, 0x100)?.Text);
        Assert.Null(CollationNames.NonStandardName(word, (expected.Length * 2) - 1));
    }

    [Fact]
    public void ShortNameSuffixesAndCapacity()
    {
        Assert.Equal("Latin1_General", CollationNames.WindowsShortName(8, 0, 15));
        Assert.Null(CollationNames.WindowsShortName(8, 0, 14));
        Assert.Equal("Latin1_General_90", CollationNames.WindowsShortName(8, 1, 64));
        Assert.Equal("Latin1_General_100", CollationNames.WindowsShortName(8, 2, 64));
        Assert.Equal("Latin1_General_140", CollationNames.WindowsShortName(8, 3, 64));
        Assert.Equal("Latin1_General_160", CollationNames.WindowsShortName(8, 4, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollationNames.WindowsShortName(101, 0, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollationNames.WindowsShortName(0, 0, 64));
    }

    [Fact]
    public void CapacityIsCountedInBytes()
    {
        var host = new Host();
        var windows = Word("Latin1_General_CI_AS");
        var sql = Word("SQL_Latin1_General_CP1_CI_AS");
        var binary = Word("SQL_Latin1_General_CP850_BIN2");

        Assert.Equal(40, CollationNames.NameOf(windows, 42, host)?.ByteLength);
        Assert.Null(CollationNames.NameOf(windows, 41, host));
        Assert.NotNull(CollationNames.NameOf(sql, 56, host));
        Assert.Null(CollationNames.NameOf(sql, 55, host));
        Assert.NotNull(CollationNames.NameOf(binary, 58, host));
        Assert.Null(CollationNames.NameOf(binary, 57, host));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollationNames.NameOf(windows, -1, host));
    }

    [Fact]
    public void ConflictNamesFallBackToUnknown()
    {
        var names = new CollationConflictNames(Word("Latin1_General_CI_AS"), 0x465, new Host());

        Assert.Equal("Latin1_General_CI_AS", names.First);
        Assert.Equal("unknown collation", names.Second);
        Assert.Same(names.First, names.First);
    }
}
