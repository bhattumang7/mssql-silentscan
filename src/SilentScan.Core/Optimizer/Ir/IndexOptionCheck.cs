using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class IndexOptionCheck(DdlStatementBinder binder, bool createsIndex = false)
{
    private const int OptionAllowedOnlyWithSyntax = 122;

    private const int UnrecognizedOption = 155;

    private const int HashIndexOnlyOption = 10790;

    private const int RowstoreCompressionSetting = 10798;

    private const int ColumnstoreCompressionSetting = 10799;

    private const int ColumnstoreXmlCompression = 16210;

    private const int ColumnstoreUnsupportedOption = 35300;

    private const int ColumnstoreFilestream = 35313;

    private const int ColumnstoreRejectsKeyOption = 35317;

    private const int ColumnstoreRejectsOption = 35318;

    private const int InvalidBucketCount = 41303;

    private const int ResumableNeedsOnline = 11438;

    private const int MaxDurationNeedsResumable = 11431;

    private const int MaxDurationOutOfRange = 11432;

    private const int MaximumDurationMinutes = 10080;

    private const int MaximumBucketCount = 0x40000000;

    private static readonly HashSet<IndexOptionKind> RebuildOptions =
    [
        IndexOptionKind.PadIndex, IndexOptionKind.FillFactor, IndexOptionKind.SortInTempDB, IndexOptionKind.IgnoreDupKey,
        IndexOptionKind.StatisticsNoRecompute, IndexOptionKind.StatisticsIncremental, IndexOptionKind.Online, IndexOptionKind.AllowRowLocks,
        IndexOptionKind.AllowPageLocks, IndexOptionKind.MaxDop, IndexOptionKind.DataCompression, IndexOptionKind.BucketCount,
        IndexOptionKind.XmlCompression, IndexOptionKind.Resumable, IndexOptionKind.MaxDuration,
    ];

    private static readonly HashSet<IndexOptionKind> PartitionRebuildOptions =
    [
        IndexOptionKind.SortInTempDB, IndexOptionKind.MaxDop, IndexOptionKind.DataCompression, IndexOptionKind.XmlCompression,
        IndexOptionKind.Online, IndexOptionKind.Resumable, IndexOptionKind.MaxDuration,
    ];

    private static readonly HashSet<IndexOptionKind> ReorganizeOptions = [IndexOptionKind.LobCompaction, IndexOptionKind.CompressAllRowGroups];

    private static readonly HashSet<IndexOptionKind> SetOptions =
    [
        IndexOptionKind.AllowRowLocks, IndexOptionKind.AllowPageLocks, IndexOptionKind.IgnoreDupKey, IndexOptionKind.StatisticsNoRecompute,
        IndexOptionKind.CompressionDelay, IndexOptionKind.OptimizeForSequentialKey,
    ];

    public bool NamesPartitions { get; private set; }

    public bool KeepsIncrementalStatistics { get; private set; }

    public void CheckWrittenDurations(TSqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var written = new WrittenDurations();
        statement.AcceptChildren(written);
        foreach (var option in written.Options)
        {
            var minutes = Minutes(option);
            if (minutes is < 1 or > MaximumDurationMinutes)
            {
                throw binder.RaiseFromParser(MaxDurationOutOfRange, 1, "MAX_DURATION", minutes, MaximumDurationMinutes + 1);
            }
        }
    }

    public bool Check(IList<IndexOption> options, IndexTypeKind? kind, string indexName, bool namesFileStream = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        var columnstore = kind is IndexTypeKind.ClusteredColumnStore or IndexTypeKind.NonClusteredColumnStore;
        var ignoresDuplicateKey = false;
        var incremental = false;
        foreach (var option in options)
        {
            if (createsIndex && kind == IndexTypeKind.Clustered && option.OptionKind is IndexOptionKind.Resumable or IndexOptionKind.MaxDuration)
            {
                throw DdlStatementBinder.NotPorted("ResumableClusteredIndexFeatureSwitch");
            }

            if (option.OptionKind == IndexOptionKind.FillFactor)
            {
                CheckFillFactor(option, columnstore);
                continue;
            }

            if (columnstore)
            {
                CheckColumnstore(option.OptionKind, indexName);
            }

            CheckOption(option, columnstore, kind == IndexTypeKind.NonClusteredHash);
            if (option is IndexStateOption { OptionKind: IndexOptionKind.IgnoreDupKey } state)
            {
                ignoresDuplicateKey = state.OptionState == OptionState.On;
            }
            else if (option is IndexStateOption { OptionKind: IndexOptionKind.StatisticsIncremental } statistics)
            {
                incremental = statistics.OptionState == OptionState.On;
            }
        }

        if (columnstore && namesFileStream)
        {
            throw binder.RaiseFromParser(ColumnstoreFilestream, 1);
        }

        CheckDependentOptions(options);
        KeepsIncrementalStatistics |= incremental;
        return ignoresDuplicateKey;
    }

    public void CheckAlterIndex(IList<IndexOption> options, AlterIndexType operation, bool singlePartition)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var option in options)
        {
            if (operation == AlterIndexType.Resume)
            {
                if (option.OptionKind == IndexOptionKind.WaitAtLowPriority)
                {
                    throw DdlStatementBinder.NotPorted("IndexLowPriorityWait");
                }

                continue;
            }

            CheckAlterOption(option, operation, singlePartition);
        }

        if (operation == AlterIndexType.Rebuild)
        {
            CheckDependentOptions(options);
        }
    }

    private void CheckAlterOption(IndexOption option, AlterIndexType operation, bool singlePartition)
    {
        var (accepted, statement) = operation switch
        {
            AlterIndexType.Rebuild when singlePartition => (PartitionRebuildOptions, "ALTER INDEX REBUILD PARTITION"),
            AlterIndexType.Rebuild => (RebuildOptions, "ALTER INDEX REBUILD"),
            AlterIndexType.Reorganize => (ReorganizeOptions, "ALTER INDEX REORGANIZE"),
            AlterIndexType.Set => (SetOptions, "ALTER INDEX SET"),
            _ => throw DdlStatementBinder.NotPorted("AlterIndexOptionParse"),
        };
        if (!accepted.Contains(option.OptionKind))
        {
            throw Unrecognized(option, statement);
        }

        CheckSuppressMessages(option);
        if (option.OptionKind == IndexOptionKind.BucketCount)
        {
            CheckBucketCount(option, hash: true);
        }

        CheckLowPriorityWait(option);
    }

    private static void CheckLowPriorityWait(IndexOption option)
    {
        if (option is OnlineIndexOption { LowPriorityLockWaitOption: not null })
        {
            throw DdlStatementBinder.NotPorted("IndexLowPriorityWait");
        }
    }

    private void CheckSuppressMessages(IndexOption option)
    {
        if (option is IgnoreDupKeyIndexOption { SuppressMessagesOption: true, OptionState: not OptionState.On })
        {
            throw binder.RaiseFromParser(OptionAllowedOnlyWithSyntax, 1, "SUPPRESS_MESSAGES", "IGNORE_DUP_KEY = ON");
        }
    }

    private EngineErrorException Unrecognized(IndexOption option, string statement) =>
        binder.RaiseFromParser(UnrecognizedOption, 1, option.ScriptTokenStream[option.FirstTokenIndex].Text, statement);

    private static bool IsOn(IList<IndexOption> options, IndexOptionKind kind) =>
        options.OfType<IndexStateOption>().LastOrDefault(option => option.OptionKind == kind)?.OptionState == OptionState.On;

    private void CheckDependentOptions(IList<IndexOption> options)
    {
        var resumable = IsOn(options, IndexOptionKind.Resumable);
        var online = IsOn(options, IndexOptionKind.Online);
        var sortsInTemporaryDatabase = IsOn(options, IndexOptionKind.SortInTempDB);
        var duration = options.OfType<MaxDurationOption>().LastOrDefault() is { } written ? Minutes(written) : 0;
        foreach (var option in options)
        {
            if (option.OptionKind == IndexOptionKind.Resumable && resumable)
            {
                if (!online)
                {
                    throw binder.RaiseFromParser(ResumableNeedsOnline, 1, "RESUMABLE", "ON", "ONLINE", "OFF");
                }

                if (sortsInTemporaryDatabase)
                {
                    throw binder.RaiseFromParser(ResumableNeedsOnline, 2, "SORT_IN_TEMPDB", "ON", "RESUMABLE", "ON");
                }
            }

            if (option.OptionKind == IndexOptionKind.MaxDuration && duration != 0 && !resumable)
            {
                throw binder.RaiseFromParser(MaxDurationNeedsResumable, 1, "MAX_DURATION", "RESUMABLE", "ON");
            }
        }
    }

    private static int Minutes(MaxDurationOption option) =>
        int.TryParse(option.MaxDuration.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
            ? minutes
            : throw DdlStatementBinder.NotPorted("InlineConstraintParse");

    private void CheckFillFactor(IndexOption option, bool columnstore)
    {
        if (option is not IndexExpressionOption { Expression: IntegerLiteral })
        {
            throw DdlStatementBinder.NotPorted("InlineConstraintParse");
        }

        if (columnstore)
        {
            throw binder.RaiseFromParser(ColumnstoreRejectsKeyOption, 1, "FILLFACTOR", "FILLFACTOR");
        }
    }

    private void CheckColumnstore(IndexOptionKind kind, string indexName)
    {
        switch (kind)
        {
            case IndexOptionKind.PadIndex:
                throw Rejected(ColumnstoreRejectsKeyOption, "PAD_INDEX");
            case IndexOptionKind.SortInTempDB:
                throw Rejected(ColumnstoreRejectsKeyOption, "SORT_IN_TEMPDB");
            case IndexOptionKind.IgnoreDupKey:
                throw Rejected(ColumnstoreRejectsKeyOption, "IGNORE_DUP_KEY");
            case IndexOptionKind.StatisticsNoRecompute:
                throw Rejected(ColumnstoreRejectsKeyOption, "STATISTICS_NORECOMPUTE");
            case IndexOptionKind.StatisticsIncremental:
                throw Rejected(ColumnstoreRejectsKeyOption, "STATISTICS_INCREMENTAL");
            case IndexOptionKind.AllowRowLocks:
                throw Rejected(ColumnstoreRejectsOption, "ALLOW_ROW_LOCKS");
            case IndexOptionKind.AllowPageLocks:
                throw Rejected(ColumnstoreRejectsOption, "ALLOW_PAGE_LOCKS");
            case IndexOptionKind.OptimizeForSequentialKey:
                throw Rejected(ColumnstoreRejectsOption, "OPTIMIZE_FOR_SEQUENTIAL_KEY");
            case IndexOptionKind.BucketCount:
                throw Rejected(ColumnstoreRejectsOption, "BUCKET_COUNT");
            case IndexOptionKind.MaxDuration:
                throw Rejected(ColumnstoreRejectsOption, "MAX_DURATION");
            case IndexOptionKind.Online:
                throw DdlStatementBinder.NotPorted("ColumnstoreOnlineIndexFeatureSwitch");
            case IndexOptionKind.XmlCompression:
                throw binder.RaiseFromParser(ColumnstoreXmlCompression, 1, indexName);
            case IndexOptionKind.FileStreamOn:
                throw binder.RaiseFromParser(ColumnstoreFilestream, 1);
            case IndexOptionKind.OptimizeForArraySearch:
            case IndexOptionKind.VectorMetric:
            case IndexOptionKind.VectorType:
            case IndexOptionKind.MoveTo:
            case IndexOptionKind.WaitAtLowPriority:
                throw binder.RaiseFromParser(ColumnstoreUnsupportedOption, 1);
        }
    }

    private void CheckOption(IndexOption option, bool columnstore, bool hash)
    {
        switch (option.OptionKind)
        {
            case IndexOptionKind.PadIndex:
            case IndexOptionKind.StatisticsNoRecompute:
            case IndexOptionKind.AllowRowLocks:
            case IndexOptionKind.AllowPageLocks:
            case IndexOptionKind.OptimizeForSequentialKey:
            case IndexOptionKind.StatisticsIncremental:
            case IndexOptionKind.Resumable:
            case IndexOptionKind.MaxDuration:
                break;
            case IndexOptionKind.IgnoreDupKey:
                CheckSuppressMessages(option);
                break;
            case IndexOptionKind.CompressionDelay:
                if (!columnstore)
                {
                    throw binder.RaiseFromParser(OptionAllowedOnlyWithSyntax, 1, "COMPRESSION_DELAY", "CREATE or ALTER COLUMNSTORE INDEX");
                }

                break;
            case IndexOptionKind.DataCompression:
                CheckDataCompression(option, columnstore);
                break;
            case IndexOptionKind.XmlCompression:
                NamesPartitions |= option is XmlCompressionOption { PartitionRanges.Count: > 0 };
                break;
            case IndexOptionKind.BucketCount:
                CheckBucketCount(option, hash);
                break;
            case IndexOptionKind.Online or IndexOptionKind.SortInTempDB or IndexOptionKind.DropExisting or IndexOptionKind.MaxDop when createsIndex:
                CheckLowPriorityWait(option);
                break;
            default:
                throw Unrecognized(option, createsIndex ? "CREATE INDEX" : "CREATE TABLE");
        }
    }

    private void CheckDataCompression(IndexOption option, bool columnstore)
    {
        if (option is not DataCompressionOption compression)
        {
            throw DdlStatementBinder.NotPorted("InlineConstraintParse");
        }

        var columnstoreLevel = compression.CompressionLevel is DataCompressionLevel.ColumnStore or DataCompressionLevel.ColumnStoreArchive;
        if (columnstore != columnstoreLevel)
        {
            throw binder.RaiseFromParser(columnstore ? ColumnstoreCompressionSetting : RowstoreCompressionSetting, 1);
        }

        NamesPartitions |= compression.PartitionRanges.Count > 0;
    }

    private void CheckBucketCount(IndexOption option, bool hash)
    {
        if (!hash)
        {
            throw binder.RaiseFromParser(HashIndexOnlyOption, 1, "bucket_count");
        }

        if (option is not IndexExpressionOption { Expression: IntegerLiteral literal }
            || !int.TryParse(literal.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count))
        {
            throw DdlStatementBinder.NotPorted("InlineConstraintParse");
        }

        if (count is <= 0 or > MaximumBucketCount)
        {
            throw binder.RaiseFromParser(InvalidBucketCount, 1, MaximumBucketCount);
        }
    }

    private EngineErrorException Rejected(int number, string option) => binder.RaiseFromParser(number, 1, option, option);

    private sealed class WrittenDurations : TSqlFragmentVisitor
    {
        public List<MaxDurationOption> Options { get; } = [];

        public override void Visit(MaxDurationOption node) => Options.Add(node);
    }
}
