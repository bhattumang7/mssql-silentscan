namespace SilentScan.Core.Optimizer.Ir;

public abstract class CompileErrorHandlers(HandlerContext context)
{
    private const int EncryptionClass = 0x14c;

    private const int EncryptionInvalidationState = 0x4c;

    private const uint SilentRaiseFlag = 0x2000000;

    private const uint SilentOnceFlag = 1;

    private const uint RecordedResetFlag = 0x1000000;

    private const uint MarkTaskFlag = 0x8000;

    private const uint UpgradeFlag = 0x80000;

    private const byte BuildingPlanFlag = 8;

    private const byte CompileErrorBit = 0x10;

    private const byte FatalSeverity = 0x19;

    public HandlerContext Context { get; } = context;

    public HandlerTrace Trace { get; } = new();

    protected abstract bool CompileContextPrefersContinuation();

    protected abstract bool StatementTargetHasProperty(int propertyId);

    protected abstract bool TakeOfflineSucceeds();

    protected abstract bool ResyncObjectFirstCheck();

    protected abstract bool ResyncObjectSecondCheck();

    protected abstract bool RepresentationAllowsResync();

    protected virtual bool TakesDatabaseOffline(int errorClass, int state, int severity, int argument) => false;

    private CompileErrorState Errors => Context.Errors;

    private HandlerSession Session => Context.Session;

    private CompileRepresentation Representation => Context.Representation;

    public HandlerAnswer AnswerWhileCompiling(EngineError error)
    {
        var (errorClass, state, severity, argument) = Parts(error);
        if (errorClass == 0x29 && state == 0x31)
        {
            return HandlerAnswer.NextHandler;
        }

        if (errorClass == 0x24 && state == 0x62)
        {
            Errors.Action = 2;
            return HandlerAnswer.Raise;
        }

        if (errorClass == EncryptionClass && state == EncryptionInvalidationState)
        {
            Errors.EncryptionInvalidation = true;
            InvalidatePlans();
            return HandlerAnswer.ReturnToRaiser;
        }

        if ((Errors.Flags & SilentRaiseFlag) != 0)
        {
            Errors.Flags &= ~SilentRaiseFlag;
            return HandlerAnswer.Raise;
        }

        if (IsRetriableMetadataChange(errorClass, state) && Errors.Action == 0)
        {
            return HandlerAnswer.Raise;
        }

        if (!IsHandledWhileCompiling(errorClass, state) || (severity != FatalSeverity && severity >= 0x14))
        {
            return AnswerByDefault(error);
        }

        if (severity == FatalSeverity)
        {
            return RaiseWithRecordedAction();
        }

        var statement = Context.CurrentStatement;
        if (statement is { HasStatement: true } && Delays(statement) && IsDeferrable(errorClass, state))
        {
            Trace.ContainmentChecked = true;
            if (errorClass != 2 || state != 8 || argument != 0)
            {
                statement.StatementFlags |= 0x10;
            }
        }
        else
        {
            if (Errors.Flag232 == 0 || errorClass != 3 || ((uint)(state - 8) > 1 && state != 0xf))
            {
                Representation.Source.CompileFlags |= CompileErrorBit;
            }

            if (statement is not null)
            {
                SetError(statement);
                statement.ErrorFlags |= 2;
            }

            if (Representation.Source.JumpsToCatch() && severity > 0xa)
            {
                Errors.Action = (byte)((Session.TransactionAbortOn ? 1 : 0) + 4);
                if (!Representation.Source.DerivesProperties())
                {
                    Print((ushort)error.Number, severity, argument);
                }

                return HandlerAnswer.Raise;
            }

            if (!InUpgrade() && !Representation.Source.DerivesProperties())
            {
                Print((ushort)error.Number, severity, argument);
            }
        }

        if ((Representation.BuildFlags & BuildingPlanFlag) != 0)
        {
            return RaiseWithRecordedAction();
        }

        if (errorClass != 4)
        {
            return HandlerAnswer.ReturnToRaiser;
        }

        return state == 0x1b || (uint)(state - 0x38) <= 1 ? RaiseWithRecordedAction() : HandlerAnswer.ReturnToRaiser;
    }

    public CaughtError SettleRaisedError(int number, CatchSite site)
    {
        var errorClass = number / 100;
        var state = number - (errorClass * 100);
        if (IsRetriableMetadataChange(errorClass, state) && Errors.Action == 0)
        {
            return new CaughtError { RecompileRequested = true };
        }

        var keepsResult = errorClass == 0x1d && number - 0xb54 == 6;
        var owner = site.Owner;
        var caught = new CaughtError
        {
            EndsBatchCompile = true,
            CompileSucceeds = keepsResult,
            PassedOn = errorClass == 0x29 && number - 0x1004 == 0x31,
        };

        if (owner.Level == 0 && !owner.IsAutoParameterized() && site.CompileRequest == 0xd0)
        {
            caught = caught with { RowsetOption = ((owner.State224 & 0xff) >> 7) != 0 };
        }

        if (!keepsResult && (Errors.Action > 2 || (owner.IsAutoParameterized() && (owner.CompileFlags & 8) == 0)))
        {
            Errors.Flags |= SilentRaiseFlag;
            return caught with { Rethrown = true };
        }

        if ((owner.CompileFlags & 8) != 0 && !owner.IsAutoParameterized())
        {
            Representation.Source.CompileFlags |= CompileErrorBit;
        }

        Errors.Action = 0;
        Errors.Flags &= ~SilentRaiseFlag;
        return caught;
    }

    public static bool IsHandledWhileCompiling(int errorClass, int state) => errorClass switch
    {
        0x01 or 0x03 or 0x04 or 0x0a or 0x11 or 0x13 or 0x14 or 0x15 or 0x19 => true,
        0x29 or 0x2c or 0x2d or 0x35 or 0x47 or 0x4f or 0x51 or 0x54 => true,
        0x59 or 0x60 or 0x61 or 0x63 or 0x6a or 0x6b or 0x70 or 0x74 or 0x75 => true,
        0x77 or 0x7b or 0x8b or 0xa2 or 0x118 or 0x14d or 0x161 or 0x1ef => true,
        0x02 => state != 0x11,
        0x1b => state != 0x42,
        0x30 => state is 0x3c or 0x3d,
        0x4c or 0x12c => state is 0x60 or 0x4e,
        0x73 => (uint)(state - 0x21) <= 1,
        _ => false,
    };

    public static bool IsDeferrable(int errorClass, int state) => errorClass switch
    {
        2 => state == 8,
        0x29 => state == 0x15,
        0x30 => (uint)(state - 0x3c) <= 1,
        3 => state == 0x2a,
        0x35 => state == 0xd,
        _ => false,
    };

    public bool IsRetriableMetadataChange(int errorClass, int state)
    {
        var first = errorClass == 0x27 && state == 0x3d;
        var second = errorClass == 0x72 && state == 0x30;
        if (!first && !second)
        {
            return false;
        }

        var flags = Representation.RetryFlags;
        if ((flags & 0x20) == 0)
        {
            return false;
        }

        return second || (flags & 0x80) != 0;
    }

    public HandlerAnswer AnswerByDefault(EngineError error)
    {
        if (!Context.HasExecutionContext || !Context.HasErrorState)
        {
            return HandlerAnswer.Raise;
        }

        var representation = Context.RepresentationActive ? Representation : null;
        var hasStatementObject = Context.RepresentationActive && Context.HasStatementObject;
        var (errorClass, state, severity, argument) = Parts(error);
        var print = severity != FatalSeverity;

        if (errorClass == EncryptionClass && state == EncryptionInvalidationState)
        {
            Errors.EncryptionInvalidation = true;
            if (representation is not null)
            {
                InvalidatePlans();
            }

            return HandlerAnswer.ReturnToRaiser;
        }

        if ((Errors.Flags & SilentRaiseFlag) != 0)
        {
            Errors.Flags &= ~SilentRaiseFlag;
            return HandlerAnswer.Raise;
        }

        if (errorClass == 0xdc && state == 0x12)
        {
            return HandlerAnswer.Raise;
        }

        if ((Errors.Flags & SilentOnceFlag) != 0)
        {
            Errors.Flags &= ~SilentOnceFlag;
            return HandlerAnswer.Raise;
        }

        var recorded = Errors.Action;
        var reset = false;
        if (recorded != 0 && Session.TaskMode != 1 && (Errors.Flags & RecordedResetFlag) != 0)
        {
            Errors.Flags &= ~SilentRaiseFlag;
            Errors.Action = 0;
            reset = true;
        }

        Trace.ResetsErrorLine = true;

        if (Session.TaskMode != 1
            && Session.SubprocessManagerExists
            && errorClass == 0x24
            && (state == 2 || state == 0x11)
            && Session.WorstSubprocessError is { } worst)
        {
            errorClass = worst / 100;
            state = worst - (errorClass * 100);
            severity = FatalSeverity;
        }

        var action = 0;
        var number = NumberOf(errorClass, state);
        var selected = SelectBySetOptions(number, errorClass, state, ref print);
        if (selected != 0)
        {
            action = selected;
        }
        else
        {
            if (Session.CheckDepth > 0
                && !Session.CheckRemapDisabled
                && !Session.ConsistencyCheckRunning
                && (errorClass == 6 || errorClass == 8 || errorClass == 0x47))
            {
                errorClass = 6;
                state = 1;
                severity = 0xc;
                action = 6;
            }
            else
            {
                if (errorClass == 0x56 && state is 0x34 or 0x2b)
                {
                    return PrintAndRaise(state, severity, argument, print);
                }

                if (errorClass == 0x54 && state is 0x1a or 0x1d && Errors.Flag230 != 0)
                {
                    return HandlerAnswer.Raise;
                }

                action = ChooseByClass(errorClass, state, severity, argument, representation, hasStatementObject);
            }

            number = NumberOf(errorClass, state);
            if (Session.RankedNumberOption && number != 0x9d05 && RankedAtSeven(number, severity) && action < 7)
            {
                action = 7;
            }

            if (TakesDatabaseOffline(errorClass, state, severity, argument))
            {
                action = 9;
            }
        }

        if (action == 0)
        {
            action = (severity == 0x15 ? 1 : 0) + 7;
        }

        if ((Errors.Flag24C & 1) != 0 && (uint)(action - 2) <= 1)
        {
            action = 4;
        }

        if (reset)
        {
            var floors = ErrorActionTables.ActionFloorByRecorded;
            if (recorded >= floors.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(error), recorded, "The recorded action is outside the floor table.");
            }

            action = Math.Max(action, floors[recorded]);
        }

        action = AdjustForSession(action, representation);
        var jumps = JumpsToCatchForRecord(representation);
        return Finish(action, jumps, number, severity, argument, print);
    }

    private static int NumberOf(int errorClass, int state) => (ushort)(((ushort)errorClass * 100) + state);

    private void InvalidatePlans() => Trace.PlansInvalidated = ((Errors.InvalidationFlags >> 3) & 1) != 0;

    private void Print(int number, int severity, int argument) => Trace.Printed.Report(new EngineError(number, severity, null, argument));

    private static (int ErrorClass, int State, int Severity, int Argument) Parts(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var severity = error.Severity ?? throw new ArgumentException("The error has no severity.", nameof(error));
        var argument = error.Arguments is [int first, ..] ? first : throw new ArgumentException("The error has no argument.", nameof(error));
        var errorClass = error.Arguments is [_, int major] ? major : error.Number / 100;
        return (errorClass, error.Number - (errorClass * 100), severity, argument);
    }

    private static void SetError(FailingStatement statement)
    {
        if (statement.HasStatement)
        {
            statement.ErrorSinkMarked = true;
        }

        statement.ErrorFlags |= 1;
    }

    private static bool Delays(FailingStatement statement)
    {
        var defers = CompileErrorDeferral.Defers(statement.Deferral, statement.StatementId);
        SetError(statement);
        if (!defers)
        {
            statement.ErrorFlags |= 2;
        }

        return defers;
    }

    private bool InUpgrade() =>
        (Errors.Flags & UpgradeFlag) != 0 || ((Session.ServerStateFlags & 0x20) != 0 && (Session.ServerStateFlags & 0x2000) == 0);

    private HandlerAnswer RaiseWithRecordedAction()
    {
        var source = Representation.Source;
        if (source.JumpsToCatch())
        {
            Errors.Action = (byte)((Session.TransactionAbortOn ? 1 : 0) + 4);
        }
        else if (source.StopsExecution())
        {
            Errors.Action = 6;
        }
        else if (Session.TransactionAbortOn)
        {
            Errors.Action = 7;
        }
        else
        {
            Errors.Action = (byte)((Errors.Flag24C & 1) | 2);
        }

        return HandlerAnswer.Raise;
    }

    private bool Option(uint mask) => (Session.UserOptions & mask) != 0;

    private int SelectBySetOptions(int number, int errorClass, int state, ref bool print)
    {
        var originalPrint = print;
        var selected = 0;
        var strictAction = 0;
        if (number <= 0xf8)
        {
            var listed = number == 0xf8;
            if (!listed)
            {
                var offset = (uint)(number - 0xdc);
                listed = offset <= 0x18 && ErrorActionTables.SetOptionNumbersFrom220[(int)offset] != 0;
            }

            if (!listed)
            {
                return 0;
            }

            strictAction = ArithmeticSettings(errorClass, state, originalPrint, ref print, ref selected);
        }
        else
        {
            switch (number)
            {
                case 0xa44:
                case 0x1fd8:
                    strictAction = 2;
                    break;
                case 0xe27:
                    if (Option(0x1000) || Option(0x10000000))
                    {
                        return 6;
                    }

                    print = false;
                    Trace.TaskMarks |= 0x10;
                    return 1;
                case 0x1fb3:
                case 0x1fc6:
                    strictAction = ArithmeticSettings(errorClass, state, originalPrint, ref print, ref selected);
                    break;
                default:
                    return 0;
            }
        }

        return Option(0x10000000) ? strictAction : selected;
    }

    private int ArithmeticSettings(int errorClass, int state, bool originalPrint, ref bool print, ref int selected)
    {
        if (Option(0x1000) || Option(0x10000000))
        {
            print = originalPrint;
            return 2;
        }

        print = false;
        if (!Option(2))
        {
            Trace.TaskMarks |= errorClass == 0x51 && state == 0x22 ? 8 : 4;
        }

        selected = 1;
        return 2;
    }

    private static bool RankedAtSeven(int number, int severity)
    {
        var high = severity > 0x10 && severity != FatalSeverity;
        var numbers = ErrorActionTables.RankedNumbers;
        var low = 0;
        var upper = numbers.Length;
        do
        {
            var middle = low + ((upper - low) / 2);
            if (numbers[middle] >= number)
            {
                if (numbers[middle] == number)
                {
                    return ErrorActionTables.RankedValues[middle] == 8;
                }

                upper = middle;
            }
            else
            {
                low = middle + 1;
            }
        }
        while (low < upper);

        return high;
    }

    private int AdjustForSession(int action, CompileRepresentation? representation)
    {
        var abortStage = true;
        if (representation is not null && representation.Source.StopsExecution())
        {
            if ((uint)(action - 2) <= 4)
            {
                action = 5;
            }
            else
            {
                abortStage = false;
            }
        }
        else
        {
            if ((Errors.Flags & MarkTaskFlag) != 0 && action == 2)
            {
                Trace.TaskMarks |= 1;
            }
            else
            {
                abortStage = (uint)(action - 2) <= 3;
            }
        }

        if (abortStage && (Session.TransactionAbortOn || (Session.HasSessionTraceFlags && Session.SessionTraceFlag3906)))
        {
            action = 6;
        }

        if (Session.AnalyticsFrontEnd && (uint)(action - 2) <= 3)
        {
            action = 6;
        }

        return action;
    }

    private bool JumpsToCatchForRecord(CompileRepresentation? representation)
    {
        if ((Session.WorkerFlags & 4) != 0)
        {
            if (Errors.AbortDepth is { } depth)
            {
                if (depth > 0)
                {
                    return false;
                }
            }

            if (Session.TransactionManagerAborted)
            {
                return false;
            }
        }

        return representation is not null && representation.Source.JumpsToCatch();
    }

    private HandlerAnswer Finish(int action, bool jumps, int number, int severity, int argument, bool print)
    {
        var storable = Session.TaskMode != 1;
        var inCatch = jumps ? 1 : 0;
        var answer = HandlerAnswer.Raise;
        switch (action)
        {
            case 1:
                answer = HandlerAnswer.ReturnToRaiser;
                break;
            case 2:
                Store(storable, jumps ? 4 : 1);
                break;
            case 3:
                if (storable)
                {
                    if (CompileContextPrefersContinuation() && !Option(0x10000000))
                    {
                        Errors.Action = (byte)(((inCatch ^ 1) * 2) + 5);
                    }
                    else
                    {
                        Errors.Action = (byte)(jumps ? 4 : 1);
                    }
                }

                break;
            case 4:
                Store(storable, inCatch + 3);
                break;
            case 5:
                Store(storable, ((inCatch ^ 1) + 2) * 2);
                break;
            case 6:
                Store(storable, ((inCatch ^ 1) * 2) + 5);
                break;
            case 7:
                Store(storable, 8);
                break;
            case 8:
                Store(Session.CurrentDatabaseId != 0 || storable, 8);
                break;
            case 9:
                if (!TakeOfflineSucceeds())
                {
                    if (print)
                    {
                        Print(number, severity, argument);
                    }

                    Trace.ProcessExits = true;
                    return HandlerAnswer.Raise;
                }

                Errors.Action = 8;
                break;
        }

        if (print)
        {
            Print(number, severity, argument);
        }

        return answer;
    }

    private void Store(bool storable, int value)
    {
        if (storable)
        {
            Errors.Action = (byte)value;
        }
    }

    private static int BySeverity(int severity) => severity <= 0x12 || severity == FatalSeverity ? 6 : 7;

    private static int BelowTwenty(int severity) => severity < 0x14 || severity == FatalSeverity ? 6 : 7;

    private static bool InMask(int state, int first, ulong mask)
    {
        var offset = (uint)(state - first);
        return offset < 64 && ((mask >> (int)offset) & 1) != 0;
    }

    private int AbortOrStop(CompileRepresentation? representation)
    {
        if (representation is not null && representation.Source.StopsExecution())
        {
            return 5;
        }

        return Session.TransactionAbortOn ? 6 : 4;
    }

    private int FromStateCode(byte code, int severity, CompileRepresentation? representation) => code switch
    {
        10 => BySeverity(severity),
        11 => (Session.TransactionAbortOn ? 1 : 0) + 5,
        12 => AbortOrStop(representation),
        13 => CompileContextPrefersContinuation() ? 6 : 2,
        14 => 0,
        _ => code,
    };

    private int Lookup(ReadOnlySpan<byte> table, int first, int state, int otherwise, int severity, CompileRepresentation? representation)
    {
        var offset = (uint)(state - first);
        return offset < (uint)table.Length ? FromStateCode(table[(int)offset], severity, representation) : otherwise;
    }

    private bool Resyncs(CompileRepresentation representation)
    {
        var source = representation.Source;
        if ((source.Flags & 8) != 0)
        {
            return source.CursorKind is { } kind && (uint)(kind - 0x33) <= 3;
        }

        if ((source.Flags & 1) != 0)
        {
            return (ushort)(source.Kind28 - 0x33) <= 3;
        }

        if ((source.Flags & 2) == 0 || !source.HasResyncObject)
        {
            return false;
        }

        if (!ResyncObjectFirstCheck() && !ResyncObjectSecondCheck())
        {
            return false;
        }

        return source.HasResyncObject && RepresentationAllowsResync();
    }

    private int ChooseByClass(int errorClass, int state, int severity, int argument, CompileRepresentation? representation, bool hasStatementObject)
    {
        if ((uint)(errorClass - 1) > 0x1ef)
        {
            return 0;
        }

        switch ((ErrorClassRule)ErrorActionTables.ClassRules[errorClass - 1])
        {
            case ErrorClassRule.ByStateOf36:
                return Lookup(ErrorActionTables.StatesOf36, 1, state, 6, severity, representation);
            case ErrorClassRule.Five:
                return 5;
            case ErrorClassRule.Nothing:
                return 0;
            case ErrorClassRule.ByStateOf12:
                return Lookup(ErrorActionTables.StatesOf12, 2, state, 7, severity, representation);
            case ErrorClassRule.Six:
                return 6;
            case ErrorClassRule.Classes86And87:
                return errorClass == 0x57 && ((state - 1) & ~4) == 0 ? 2 : BySeverity(severity);
            case ErrorClassRule.Class196:
                return severity == 0xa ? 1 : state is 2 or 0x13 ? 6 : 2;
            case ErrorClassRule.Two:
                return 2;
            case ErrorClassRule.Class188:
                return state == 0x37 ? 2 : 6;
            case ErrorClassRule.Classes1And465:
                return state == 0x22 ? 2 : AbortOrStop(representation);
            case ErrorClassRule.Class17:
                return state is 1 or 0x15 or 0x5c or 0x19 ? 6 : 0;
            case ErrorClassRule.Class119:
                return (uint)(state - 6) <= 1 ? 2 : 0;
            case ErrorClassRule.Class19:
                return InMask(state, 0xa, 0x81f8409df9224813) || (uint)(state - 0x52) <= 2 || state == 0x4b ? 6 : 0;
            case ErrorClassRule.Class106:
                return state is 0x11 or 0x21
                    || ((state - 0x24) & ~4) == 0
                    || InMask(state, 0x25, 0x101020000001)
                    || InMask(state, 0, 0xe47c000000000000)
                    || state == 0x3c
                    ? 6
                    : 0;
            case ErrorClassRule.Class49:
            {
                var chosen = state is 0x5c or 0x5f or 0x16 or 0x1c ? 2 : 0;
                if (((state - 0x21) & ~3) != 0 || state == 0x23)
                {
                    return chosen;
                }

                return 6;
            }

            case ErrorClassRule.Classes24And34And57And59:
                if (errorClass == 0x3b)
                {
                    return state == 1 ? 6 : 0;
                }

                return errorClass == 0x22 && (uint)(state - 0x40) <= 1 ? 6 : 0;
            case ErrorClassRule.Classes21And45:
                if (((state - 8) & ~2) == 0 || state == 0x5a || state == 1)
                {
                    return 2;
                }

                return severity == 0xa ? 1 : BySeverity(severity);
            case ErrorClassRule.StateOneOrNinety:
                return state is 0x5a or 1 ? 2 : severity == 0xa ? 1 : BySeverity(severity);
            case ErrorClassRule.WarningOrSeverity:
                return severity == 0xa ? 1 : BySeverity(severity);
            case ErrorClassRule.ByStateOf156:
                return Lookup(ErrorActionTables.StatesOf156, 0, state, 0, severity, representation);
            case ErrorClassRule.Class66:
                return severity == 0xa ? 1 : severity <= 0x12 ? 2 : BelowTwenty(severity);
            case ErrorClassRule.SeverityBelowTwenty:
                return BelowTwenty(severity);
            case ErrorClassRule.Class193:
                return severity == 0xa ? 1 : severity == 0x10 ? 2 : BySeverity(severity);
            case ErrorClassRule.Class63:
                return state == 2 ? 5 : severity == 0xa ? 1 : BelowTwenty(severity);
            case ErrorClassRule.WarningOrBelowTwenty:
                return severity == 0xa ? 1 : BelowTwenty(severity);
            case ErrorClassRule.Class15:
                return state == 1 ? 6 : BySeverity(severity);
            case ErrorClassRule.ByStateOf4:
                return Lookup(ErrorActionTables.StatesOf4, 7, state, 0, severity, representation);
            case ErrorClassRule.AbortOrStop:
                return AbortOrStop(representation);
            case ErrorClassRule.ByStateOf39:
                return Lookup(ErrorActionTables.StatesOf39, 1, state, BySeverity(severity), severity, representation);
            case ErrorClassRule.Class113:
                return state is 0xd or 0xe ? 2 : BySeverity(severity);
            case ErrorClassRule.Severity:
                return BySeverity(severity);
            case ErrorClassRule.Class33:
                return state is 0xd or 0xe ? 8 : 7;
            case ErrorClassRule.Class35:
                return state == 5 ? 2 : 0;
            case ErrorClassRule.Class58:
                return state == 0xc ? 2 : 6;
            case ErrorClassRule.Class26:
                return state is 1 or 0x1b ? 2 : 6;
            case ErrorClassRule.Class64:
                return state == 1 ? 2 : 0;
            case ErrorClassRule.Class71:
                if (hasStatementObject && Context.StatementObjectHasTarget
                    && (StatementTargetHasProperty(0xc8) || StatementTargetHasProperty(0xc9)))
                {
                    return 6;
                }

                if (((state - 0x17) & ~2) == 0)
                {
                    return 2;
                }

                return state is 0x22 or 0x2b ? 6 : severity <= 0x12 ? 2 : 6;
            case ErrorClassRule.SeverityAboveEighteen:
                return severity > 0x12 ? 6 : 2;
            case ErrorClassRule.ByStateOf27:
                return Lookup(ErrorActionTables.StatesOf27, 0, state, 0, severity, representation);
            case ErrorClassRule.ByStateOf40:
                return Lookup(ErrorActionTables.StatesOf40, 3, state, BySeverity(severity), severity, representation);
            case ErrorClassRule.ByStateOf5:
                return Lookup(ErrorActionTables.StatesOf5, 0, state, BySeverity(severity), severity, representation);
            case ErrorClassRule.Class169:
                if (severity > 0x12)
                {
                    if (severity != FatalSeverity)
                    {
                        return 7;
                    }
                }
                else if (severity == 0xa && (uint)state <= 0x3d && InMask(state, 0, 0x2120000000000000))
                {
                    return 1;
                }

                return representation is not null && Resyncs(representation) ? 6 : 2;
            case ErrorClassRule.Class2:
                if ((uint)(state - 0x1d) <= 1)
                {
                    return 3;
                }

                if (state == 0x4a || ((uint)state <= 0x1a && ((0x64dc002u >> state) & 1) != 0))
                {
                    return 2;
                }

                return state is 0x11 or 0x3e or 0x61 ? 6 : BySeverity(severity);
            case ErrorClassRule.Class85:
                return state == 0x19 ? 5 : state == 0x1a ? 7 : BySeverity(severity);
            case ErrorClassRule.Class81:
                return InMask(state, 0x2e, 0x600040001) ? 2 : BySeverity(severity);
            case ErrorClassRule.WarningOneElseSix:
                return severity == 0xa ? 1 : 6;
            case ErrorClassRule.Class72:
                return severity <= 0x12 || severity == FatalSeverity ? 2 : 7;
            case ErrorClassRule.Class29:
                return Lookup(ErrorActionTables.StatesOf29, 2, state, 0, severity, representation);
            case ErrorClassRule.Class8:
                if (state >= 0x355)
                {
                    return state == 0x355 ? 6 : 0;
                }

                return Lookup(ErrorActionTables.StatesOf8, 1, state, 0, severity, representation);
            case ErrorClassRule.Classes62And65And98And102And103:
                if (errorClass == 0x41 && state == 0x31)
                {
                    return CompileContextPrefersContinuation() ? 6 : 2;
                }

                return severity <= 0x12 ? 2 : (severity == 0x14 ? 1 : 0) + 6;
            case ErrorClassRule.Class84:
            case ErrorClassRule.ByDatabaseStatus:
                return ByDatabaseStatus(severity);
            case ErrorClassRule.Class151:
                return InMask(state, 0x39, 0x48000000005) ? 6 : 2;
            case ErrorClassRule.Class152:
                return state == 0x4a ? 6 : 2;
            case ErrorClassRule.Class153:
                return state == 0x39 ? 6 : 2;
            case ErrorClassRule.Class154:
                return InMask(state, 0, 0x200000000000058) ? 6 : 2;
            case ErrorClassRule.Class155:
                return InMask(state, 0, 0x620060000) || (uint)(state - 0x59) <= 2 ? 6 : 2;
            case ErrorClassRule.Class373:
                return state is 0x24 or 0x4a ? 6 : 2;
            case ErrorClassRule.Class180:
                return ((state - 0x3a) & ~2) == 0 ? 2 : 0;
            case ErrorClassRule.ByStateOf184:
                return Lookup(ErrorActionTables.StatesOf184, 1, state, 0, severity, representation);
            case ErrorClassRule.Class450:
                return state == 0x16 ? 2 : BelowTwenty(severity);
            case ErrorClassRule.Class109:
                return state <= 0x3c ? 6 : (state <= 0x50 ? 1 : 0) + 1;
            case ErrorClassRule.Classes123And413And418:
                return severity == 0xa ? 1 : severity == 0x15 ? 8 : 6;
            case ErrorClassRule.ByStateOf139:
                return Lookup(ErrorActionTables.StatesOf139, 0x1f, state, 2, severity, representation);
            case ErrorClassRule.Classes390And391:
                if (errorClass == 0x187)
                {
                    return state == 0x1b ? 1 : 2;
                }

                return errorClass == 0x186 && state == 0x1d && severity <= 0xa ? 1 : 2;
            case ErrorClassRule.WarningOneElseTwo:
                return (severity != 0xa ? 1 : 0) + 1;
            case ErrorClassRule.Class228:
                return InMask(state, 0x2d, 0x4200004000001) ? 6 : 0;
            case ErrorClassRule.Class227:
                return state == 1 || InMask(state, 0x22, 0x280040000200007) ? 6 : 0;
            case ErrorClassRule.Class226:
                return InMask(state, 0, 0x847fdffbfbe) || state == 0x61 ? 6 : 0;
            case ErrorClassRule.Class47:
                return state == 0xd && severity == 0x10 && (uint)(argument - 1) <= 1 ? 6 : 0;
            case ErrorClassRule.Class211:
                return state == 5 ? 6 : 0;
            case ErrorClassRule.Classes223And224And245:
                return (severity == 0x14 ? 1 : 0) + 6;
            case ErrorClassRule.Class278:
                return state == 4 ? 2 : 0;
            case ErrorClassRule.Class174:
                return state == 0x29 ? 2 : 0;
            case ErrorClassRule.Unlisted:
                return 0;
            default:
                throw new InvalidOperationException("The class rule table holds a rule that does not exist.");
        }
    }

    private int ByDatabaseStatus(int severity)
    {
        if (severity <= 0x14)
        {
            return 2;
        }

        return Session.CurrentDatabaseStatus is { } status && (ushort)(status - 1) <= 1 ? 6 : 8;
    }

    private HandlerAnswer PrintAndRaise(int state, int severity, int argument, bool print)
    {
        if (print)
        {
            Print((ushort)(state + 0x2198), severity, argument);
        }

        return HandlerAnswer.Raise;
    }
}
