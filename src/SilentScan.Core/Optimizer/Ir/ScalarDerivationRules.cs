namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int UnrecordedCatalogBuiltin = 0x29c;

    private sealed class Rules(ScalarDerivation owner, BoundExpression node, RuleOperator expression, IReadOnlyList<RuleOperand> operands)
        : OperatorRuleDerivation(expression, operands, owner.Errors)
    {
        private readonly RuleOperator ruleOperator = expression;

        private const int Utf8CodePage = 65001;

        private const int DoubleByteWidth = 2;

        private const int Utf8Width = 8;

        private int catalogCollationBuiltin = UnrecordedCatalogBuiltin;

        protected override bool AnsiNullsOn => owner.Settings.AnsiNullsOn;

        protected override bool AnsiPaddingOn => owner.Settings.AnsiPaddingOn;

        protected override int CompatibilityLevel => owner.Settings.CompatibilityLevel;

        protected override bool SessionAllowsVectorComparison => throw new NotSupportedException("vector comparison setting");

        protected override int DefaultCollationWord => owner._session.DefaultCollationWord;

        protected override IImplicitConversionEnvironment CompileTimeEnvironment => owner._session;

        protected override bool UsesCorrectConversionSemantics => owner.Settings.UsesCorrectDateTimeConversion;

        protected override bool IsNativeCompiledModule => owner.Settings.NativelyCompiledModule;

        protected override bool ExpressionIsFoldable => throw new NotSupportedException("expression foldability");

        protected override bool QueryKeepsDateDifferenceConversion => throw new NotSupportedException("date difference conversion switch");

        protected override bool TaskContextFlagSet => throw new NotSupportedException("task context flag");

        protected override bool FileStreamAgentMode => throw new NotSupportedException("file stream agent mode");

        protected override bool PhysicalPathTraceEnabled => throw new NotSupportedException("physical path trace flag");

        protected override bool FileStreamAvailable => throw new NotSupportedException("file stream availability");

        protected override (bool HasColumnMarker, uint ColumnCount)? TriggerTarget => throw new NotSupportedException("trigger target table");

        protected override int CatalogCollationSetting => owner.Settings.CatalogCollationType;

        protected override bool CatalogCollationCompareForced
        {
            get
            {
                if (owner.Settings.ContainedDatabase)
                {
                    throw new NotSupportedException("forced catalog collation comparison");
                }

                return false;
            }
        }

        protected override bool IsFabricDatabase => owner.Settings.FabricDatabase;

        protected override bool DatabaseCollationMatchesServer => throw new NotSupportedException("server collation");

        protected override int CatalogCollationFromContext => throw new NotSupportedException("catalog collation of the context");

        protected override int CatalogCollationBuiltin
        {
            get => catalogCollationBuiltin;
            set => catalogCollationBuiltin = value;
        }

        protected override bool UnistrCodePageCheckEnabled => throw new NotSupportedException("UNISTR code page switch");

        protected override bool RegexpMaxReplacementEnabled => throw new NotSupportedException("regular expression replacement switch");

        protected override bool RegexpUtf8CollationRewriteEnabled => throw new NotSupportedException("regular expression collation switch");

        protected override bool JsonContainsPatternToNationalEnabled => throw new NotSupportedException("JSON pattern switch");

        protected override bool JsonValueReturningEnabled => throw new NotSupportedException("JSON returning clause switch");

        protected override int AggregateKindCode => ruleOperator.Kind;

        protected override int AggregateKind => ruleOperator.Kind;

        protected override int MaxBytesPerCharacter(int collationWord) => owner._session.CodePageOfCollation(collationWord) switch
        {
            Utf8CodePage => Utf8Width,
            932 or 936 or 949 or 950 => DoubleByteWidth,
            0 => throw new NotSupportedException("bytes per character of a Unicode-only collation"),
            _ => 1,
        };

        protected override TypeInfo SystemType(int userTypeId) => throw new NotSupportedException($"system type {userTypeId}");

        protected override bool DominantTypeExists(IReadOnlyList<AlgTypeInfo> candidates, bool raise) =>
            DominantType.Derive(candidates, new RuleConstant?[candidates.Count], DominantOperator.LagLead, false, raise, owner.Errors, out _);

        protected override IConversionTargetEnvironment ConversionEnvironment(int? operandIndex) => owner._session;

        protected override bool AggregateAnswers(int question) => ruleOperator.Kind == question;

        protected override bool TryCastOperand(int index, AlgTypeInfo target, bool raise) =>
            owner.CastChild(node, index, new CastTarget(target.Type, 0, target.CharacterFlag, 0), raise);

        protected override uint LineNumber => node.Operator.LineNumber;

        protected override string OperatorName => node.Operator is BoundIntrinsic intrinsic ? intrinsic.Entry.Name : base.OperatorName;
    }
}
