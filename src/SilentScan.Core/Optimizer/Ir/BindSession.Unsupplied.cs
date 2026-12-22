namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BindSession
{
    public bool ContextKeepsVariantConstants => throw Unsupported(nameof(ContextKeepsVariantConstants));

    public bool CorrectConversionSemantics => throw Unsupported(nameof(CorrectConversionSemantics));

    public bool ChildColumnBlocksDrop => throw Unsupported(nameof(ChildColumnBlocksDrop));

    public bool OptionTypesXmlSchemas => throw Unsupported(nameof(OptionTypesXmlSchemas));

    public bool QueryRestrictsEncryptedTargets => throw Unsupported(nameof(QueryRestrictsEncryptedTargets));

    public bool LargeLiteralOptionOn => throw Unsupported(nameof(LargeLiteralOptionOn));

    public bool RemoteFlagOn => throw Unsupported(nameof(RemoteFlagOn));

    public bool UdfInliningGroupByFixActive => throw Unsupported(nameof(UdfInliningGroupByFixActive));

    public bool SessionGroupByFixBit => throw Unsupported(nameof(SessionGroupByFixBit));

    public bool StatementIsInCreate => throw Unsupported(nameof(StatementIsInCreate));

    public int QueryClassNo => throw Unsupported(nameof(QueryClassNo));

    public ExecutionLevelStatement ExecutionLevelStatement => throw Unsupported(nameof(ExecutionLevelStatement));

    public SetOptionState Options => throw Unsupported(nameof(Options));

    public object? CurrentScope => throw Unsupported(nameof(CurrentScope));

    public bool AllowsExternalEvaluation(BoundExpression expr) => throw Unsupported(nameof(AllowsExternalEvaluation));

    public bool PrepareFold(BoundExpression expr) => throw Unsupported(nameof(PrepareFold));

    public CompiledFold CompileFold(BoundExpression expr) => throw Unsupported(nameof(CompileFold));

    public bool EvaluatesWhenNotEvaluable(BoundExpression expr) => throw Unsupported(nameof(EvaluatesWhenNotEvaluable));

    public EvaluatedFold EvaluateFold(BoundExpression expr, bool alternateLargeValueStore) => throw Unsupported(nameof(EvaluateFold));

    public BoundExpression GenerateConstant(object? value, TypeInfo type) => throw Unsupported(nameof(GenerateConstant));

    public void CompleteFold(BoundExpression expr, bool prepared) => throw Unsupported(nameof(CompleteFold));

    public NativeTargetFacts NativeTargetOf(QueryBindState query) => throw Unsupported(nameof(NativeTargetOf));

    public BoundExpression FoldOtherOperator(BoundExpression expr, QueryBindState query) => throw Unsupported(nameof(FoldOtherOperator));

    public ConvertOperator CreateConvertOperator(object arena, TypeInfo target, uint flags, int style, uint lineNumber) => throw Unsupported(nameof(CreateConvertOperator));

    public BoundExpression TransformPlainConvert(BoundExpression expr) => throw Unsupported(nameof(TransformPlainConvert));

    public int XmlSourceKind(BoundExpression expr) => throw Unsupported(nameof(XmlSourceKind));

    public BoundExpression FinalizeXmlExpression(BoundExpression expr) => throw Unsupported(nameof(FinalizeXmlExpression));

    public BoundExpression WrapAsXmlSource(TypeInfo target, BoundExpression source) => throw Unsupported(nameof(WrapAsXmlSource));

    public bool IsEqualForConversion(TypeInfo child, TypeInfo target) => throw Unsupported(nameof(IsEqualForConversion));

    public bool CharacterCollationsDiffer(TypeInfo first, TypeInfo second) => throw Unsupported(nameof(CharacterCollationsDiffer));

    public bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding) => throw Unsupported(nameof(NeedsConversion));

    public bool UdtNeedsTwoSteps(TypeInfo source, TypeInfo target) => throw Unsupported(nameof(UdtNeedsTwoSteps));

    public void NegateConstant(BoundOperator constant) => throw Unsupported(nameof(NegateConstant));

    public BoundExpression BuildConversion(BoundExpression source, CastInsertion plan) => throw Unsupported(nameof(BuildConversion));

    public BoundExpression BuildArithmetic(object arena, BoundExpression target, BoundExpression source, int arithmeticOperator, int lineNumber) => throw Unsupported(nameof(BuildArithmetic));

    public string ComposeName(IReadOnlyList<string> parts) => throw Unsupported(nameof(ComposeName));

    public void InitializeRemoteReference(RemoteTableValueReference copy) => throw Unsupported(nameof(InitializeRemoteReference));

    public void ApplyRemoteColumnType(RemoteTableValueReference copy, RemoteTableValueReference source) => throw Unsupported(nameof(ApplyRemoteColumnType));

    public void SetDerivedTableName(RemoteTableValueReference copy, string name) => throw Unsupported(nameof(SetDerivedTableName));

    public bool RemoteSourceNeedsExtraStep(RemoteTableValueReference source) => throw Unsupported(nameof(RemoteSourceNeedsExtraStep));

    public void ApplyRemoteExtraStep(RemoteTableValueReference copy) => throw Unsupported(nameof(ApplyRemoteExtraStep));

    public bool MatchesAnyTree(BoundOperator pattern) => throw Unsupported(nameof(MatchesAnyTree));

    public bool MatchesAnyOperator(BoundOperator pattern) => throw Unsupported(nameof(MatchesAnyOperator));

    public bool MatchesRemainingChildren(BoundOperator patternChild) => throw Unsupported(nameof(MatchesRemainingChildren));

    public bool MatchesOperator(BoundOperator pattern, BoundOperator candidate) => throw Unsupported(nameof(MatchesOperator));

    public byte ComparedByte(BoundOperator subject) => throw Unsupported(nameof(ComparedByte));

    public object? SharedKeyOf(BoundExpression node) => throw Unsupported(nameof(SharedKeyOf));

    public bool EqualsExactly(BoundOperator first, BoundOperator second) => throw Unsupported(nameof(EqualsExactly));

    public GroupingBindScope? ScopeOf(ValueReference reference) => throw Unsupported(nameof(ScopeOf));

    public IReadOnlyList<ValueReference>? GroupByListOf(BoundOperator groupBy) => throw Unsupported(nameof(GroupByListOf));

    public ValueReference? FindInProjectList(BoundExpression projectList, BoundExpression expression) => throw Unsupported(nameof(FindInProjectList));

    public bool AlgebraicallyMatches(BoundExpression expression, BoundExpression candidate) => throw Unsupported(nameof(AlgebraicallyMatches));

    public bool ChecksGroupingBelow(BoundOperator child) => throw Unsupported(nameof(ChecksGroupingBelow));

    public string ObjectNameOf(ValueReference reference) => throw Unsupported(nameof(ObjectNameOf));

    public ValueReference RegistrationKeyOf(ValueReference reference) => throw Unsupported(nameof(RegistrationKeyOf));

    public void MarkRepeated(ValueReference reference) => throw Unsupported(nameof(MarkRepeated));

    public ProjectElementOperator CreateProjectElement(object arena, ComputedValueReference value, uint lineNumber) => throw Unsupported(nameof(CreateProjectElement));

    public bool DerivedMarkOf(ValueReference reference) => throw Unsupported(nameof(DerivedMarkOf));

    public uint NextColumnNumber() => throw Unsupported(nameof(NextColumnNumber));

    public ValueReference? CreateReferenceColumn(QueryOperatorState query, ValueReference? column) => throw Unsupported(nameof(CreateReferenceColumn));

    public BoundExpression BuildProjectElement(QueryOperatorState query, ValueReference? column) => throw Unsupported(nameof(BuildProjectElement));

    public ValueReference? ElementColumn(BoundExpression element) => throw Unsupported(nameof(ElementColumn));

    public BoundOperator CreateProjectList(object arena) => throw Unsupported(nameof(CreateProjectList));

    public BoundExpression BuildProject(object arena, BoundExpression input, BoundExpression projectList, bool flag) => throw Unsupported(nameof(BuildProject));

    public void CheckTracePermission(string command, int mode) => throw Unsupported(nameof(CheckTracePermission));

    public void ExpandQueryTree(AlgebrizedStatementQuery query, BoundExpression expr) => throw Unsupported(nameof(ExpandQueryTree));

    public IAlgebrizationBindContext CreateBindContext(AlgebrizedStatementQuery query, object? sequenceContext) => throw Unsupported(nameof(CreateBindContext));

    public bool ContainsGraphMatch(BoundExpression expr, IAlgebrizationBindContext context) => throw Unsupported(nameof(ContainsGraphMatch));

    public BoundExpression BindTree(BoundExpression expr, IAlgebrizationBindContext context) => throw Unsupported(nameof(BindTree));

    public void AddQueryHint(object target, uint hint) => throw Unsupported(nameof(AddQueryHint));

    public void CheckNativeTree(BoundExpression expr, AlgebrizedStatementQuery query) => throw Unsupported(nameof(CheckNativeTree));

    public void CheckInliningThresholds(AlgebrizedStatementQuery query, BoundExpression expr) => throw Unsupported(nameof(CheckInliningThresholds));

    public bool ReadsSecurityPolicy(AlgebrizedStatementQuery query) => throw Unsupported(nameof(ReadsSecurityPolicy));

    public void ApplyDataMasking(AlgebrizedStatementQuery query, BoundExpression expr, IAlgebrizationBindContext context, bool securityPolicy, string level) => throw Unsupported(nameof(ApplyDataMasking));

    public void DeduceEncryptionTypes(BoundExpression expr, object sources) => throw Unsupported(nameof(DeduceEncryptionTypes));

    public void LoadRemoteStatistics(AlgebrizedStatementQuery query) => throw Unsupported(nameof(LoadRemoteStatistics));

    public IReadOnlyList<object> CopySortColumns(IReadOnlyList<object> sortColumns, object arena) => throw Unsupported(nameof(CopySortColumns));

    public BoundExpression BuildBigIntZero(object arena) => throw Unsupported(nameof(BuildBigIntZero));

    public BoundExpression BindOperator(BoundExpression expr, int mode) => throw Unsupported(nameof(BindOperator));

    public bool StampsFirstInput(BoundOperator op) => throw Unsupported(nameof(StampsFirstInput));

    public IScopeStampTarget? FirstInput(BoundOperator op) => throw Unsupported(nameof(FirstInput));
}
