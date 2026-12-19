using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;

namespace SilentScan.Verify.Oracle;

public enum EngineVerdict
{
    Confirmed,

    Refuted,

    NotDecided,
}

public sealed record EngineVerification
{
    internal EngineVerification(EngineVerdict verdict, string detail, bool engineRefusal = false)
    {
        Verdict = verdict;
        Detail = detail;
        EngineRefusal = engineRefusal;
    }

    public EngineVerdict Verdict { get; }

    public string Detail { get; }

    public bool EngineRefusal { get; }
}

public enum Difference
{
    ResultEmptied,

    ResultChanged,

    NullAppeared,

    FailureSuppressed,

    PlanChanged,

    EstimatesChanged,

    PlanTextChanged,

    ParallelismChanged,

    ResultUnchanged,

    WorktableReadsAppeared,
}

public interface ITouch
{
}

public sealed record TouchedObject(string? Schema, string Name) : ITouch;

public sealed record TouchedExpression(string Text, bool EveryOccurrence = false) : ITouch;

public delegate Task<int> PerturbationStep(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken);

[VerifierSupport]
public sealed record PerturbationOptions(
    string? AfterStatementQuery = null, bool TouchesReadAfterCondition = false, bool PlanCompiledInModule = false,
    Func<string, string?>? AppliedStatement = null, Func<string, bool>? JudgedStatement = null, Func<string, string>? StatementRewrite = null,
    PlanClaim? Claim = null, bool Autocommit = false);

public sealed class Perturbation
{
    public Perturbation(
        IReadOnlyList<ITouch> touches,
        Difference expected,
        PerturbationStep removeCondition,
        PerturbationStep applyCondition,
        Func<SqlException, bool> engineRefusalRefutes,
        Func<string, string?>? baselineStatement = null,
        PerturbationOptions? options = null)
    {
        PlanCompiledInModule = options?.PlanCompiledInModule ?? false;
        Claim = options?.Claim;
        Autocommit = options?.Autocommit ?? false;
        AfterStatementQuery = options?.AfterStatementQuery;
        TouchesReadAfterCondition = options?.TouchesReadAfterCondition ?? false;
        BaselineStatement = baselineStatement;
        AppliedStatement = options?.AppliedStatement;
        JudgedStatement = options?.JudgedStatement;
        StatementRewrite = options?.StatementRewrite;
        Touches = touches;
        Expected = expected;
        RemoveCondition = removeCondition;
        ApplyCondition = applyCondition;
        EngineRefusalRefutes = engineRefusalRefutes;
    }

    private Perturbation(string notApplicableReason)
    {
        Touches = [];
        RemoveCondition = static (_, _, _) => Task.FromResult(0);
        ApplyCondition = static (_, _, _) => Task.FromResult(0);
        EngineRefusalRefutes = static _ => false;
        NotApplicableReason = notApplicableReason;
    }

    public IReadOnlyList<ITouch> Touches { get; }

    public Difference Expected { get; }

    public PerturbationStep RemoveCondition { get; }

    public PerturbationStep ApplyCondition { get; }

    public Func<SqlException, bool> EngineRefusalRefutes { get; }

    public Func<string, string?>? BaselineStatement { get; }

    public Func<string, string?>? AppliedStatement { get; }

    public Func<string, bool>? JudgedStatement { get; }

    public Func<string, string>? StatementRewrite { get; }

    public string? AfterStatementQuery { get; }

    public bool TouchesReadAfterCondition { get; }

    public bool PlanCompiledInModule { get; }

    public PlanClaim? Claim { get; }

    public bool Autocommit { get; }

    public string? NotApplicableReason { get; }

    public static Perturbation NotApplicable(string reason) => new(reason);
}

public interface IRuleVerifier
{
    string RuleId { get; }

    Type FindingType { get; }

    bool Judges(IFinding finding);

    Task<EngineVerification> VerifyAsync(
        SqlServerOptions options, string database, IFinding finding, string statement, CancellationToken cancellationToken = default);
}

public abstract class RuleVerifier<TFinding> : IRuleVerifier
    where TFinding : class, IFinding
{
    private const string NullCell = "<null>";

    private const string StatementSavepoint = "silentscan_judged_statement";

    public abstract string RuleId { get; }

    public Type FindingType => typeof(TFinding);

    protected abstract Perturbation Describe(TFinding finding);

    protected virtual string RuleIdOf(TFinding finding) =>
        typeof(TFinding).GetProperty("RuleId")?.GetValue(finding) as string
        ?? throw new InvalidOperationException($"{typeof(TFinding).Name} has no RuleId property; {GetType().Name} must override RuleIdOf.");

    public bool Judges(IFinding finding) =>
        finding is TFinding typed && string.Equals(RuleIdOf(typed), RuleId, StringComparison.Ordinal);

    public async Task<EngineVerification> VerifyAsync(
        SqlServerOptions options, string database, TFinding finding, string statement, CancellationToken cancellationToken = default)
    {
        var perturbation = Describe(finding);
        if (perturbation.NotApplicableReason is { } reason)
        {
            return NotDecided(reason);
        }

        await using var connection = new SqlConnection(options.BuildConnectionString(database));
        await connection.OpenAsync(cancellationToken);
        await HarnessDatabaseGuard.RequireAsync(connection, cancellationToken);

        try
        {
            if (UnreadTouch(statement, perturbation.Touches) is { } missing)
            {
                return NotDecided($"The statement does not contain exactly one {missing}, so the claim cannot be observed through it.");
            }

            var objects = perturbation.Touches.OfType<TouchedObject>().ToList();
            if (objects.Count > 0 && !perturbation.TouchesReadAfterCondition && !await PlanReadsEveryObjectAsync(connection, PlanText(statement), objects, cancellationToken))
            {
                return NotDecided($"The statement's plan does not read {string.Join(", ", objects.Select(NameOf))}, so the claim cannot be observed through it.");
            }

            if (perturbation.Autocommit)
            {
                return await JudgeAutocommitAsync(connection, statement, perturbation, cancellationToken);
            }

            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            try
            {
                return await JudgeAsync(connection, transaction, statement, perturbation, cancellationToken);
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }
        catch (SqlException ex)
        {
            return NotDecided($"The judged statement or its setup could not run: {ex.Message}");
        }
    }

    Task<EngineVerification> IRuleVerifier.VerifyAsync(
        SqlServerOptions options, string database, IFinding finding, string statement, CancellationToken cancellationToken) =>
        VerifyAsync(options, database, (TFinding)finding, statement, cancellationToken);

    private static async Task<EngineVerification> JudgeAutocommitAsync(
        SqlConnection connection, string statement, Perturbation perturbation, CancellationToken cancellationToken)
    {
        if (perturbation.BaselineStatement?.Invoke(statement) is not { } baselineStatement || perturbation.AppliedStatement?.Invoke(statement) is not { } applied)
        {
            return NotDecided("A claim observed outside a transaction needs both statements.");
        }

        _ = await perturbation.RemoveCondition(connection, null!, cancellationToken);
        try
        {
            var baseline = await RowsOfAsync(connection, baselineStatement, cancellationToken);
            return Classify(perturbation, baseline, await RowsOfAsync(connection, applied, cancellationToken));
        }
        finally
        {
            _ = await perturbation.ApplyCondition(connection, null!, CancellationToken.None);
        }
    }

    private static async Task<Observation> RowsOfAsync(SqlConnection connection, string statement, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(statement, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lastResult = new List<string>();
        do
        {
            var rows = new List<string>();
            await ReadRowsAsync(reader, string.Empty, rows, cancellationToken);
            lastResult = reader.FieldCount > 0 ? rows : lastResult;
        }
        while (await reader.NextResultAsync(cancellationToken));

        return new Observation(lastResult, 0);
    }

    private static async Task<EngineVerification> JudgeAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, Perturbation perturbation, CancellationToken cancellationToken)
    {
        _ = await perturbation.RemoveCondition(connection, transaction, cancellationToken);

        var baselineStatement = perturbation.BaselineStatement is { } rewrite ? rewrite(statement) : statement;
        if (baselineStatement is null)
        {
            return NotDecided("The statement has no single place where the condition can be removed, so there is nothing to compare it with.");
        }

        if (perturbation.BaselineStatement is not null && string.Equals(baselineStatement, statement, StringComparison.Ordinal))
        {
            return NotDecided("The rewrite left the statement as it was, so the condition was never removed.");
        }

        var observe = new Observe(perturbation.Expected, perturbation.AfterStatementQuery, perturbation.PlanCompiledInModule, perturbation.Claim);
        var baseline = await ObserveOnceAsync(connection, transaction, baselineStatement, observe, cancellationToken);
        var control = await ObserveOnceAsync(connection, transaction, baselineStatement, observe, cancellationToken);
        if (!baseline.SameAs(control))
        {
            return NotDecided("The statement returns different results on its own, with nothing changed, so a difference cannot be credited to the condition.");
        }

        int changed;
        try
        {
            changed = await perturbation.ApplyCondition(connection, transaction, cancellationToken);
        }
        catch (SqlException ex) when (perturbation.EngineRefusalRefutes(ex))
        {
            return new EngineVerification(EngineVerdict.Refuted, $"The engine refused the condition the claim depends on: {ex.Message}", engineRefusal: true);
        }

        if (changed == 0 && perturbation.BaselineStatement is null)
        {
            return NotDecided("The condition changed no rows, so nothing was put in place to observe.");
        }

        if (perturbation.TouchesReadAfterCondition
            && await TouchedObjectsUnreadAsync(connection, transaction, statement, perturbation, cancellationToken) is { } unread)
        {
            return unread;
        }

        var applied = AppliedStatementOf(perturbation, statement);
        if (applied is null)
        {
            return NotDecided("The statement cannot be rewritten to apply the condition.");
        }

        Observation perturbed;
        try
        {
            perturbed = await ObserveOnceAsync(connection, transaction, applied, observe, cancellationToken);
        }
        catch (SqlException ex) when (perturbation.EngineRefusalRefutes(ex))
        {
            return new EngineVerification(EngineVerdict.Refuted, $"The engine refused the changed statement the claim depends on: {ex.Message}", engineRefusal: true);
        }

        return Classify(perturbation, baseline, perturbed);
    }

    private static async Task<EngineVerification?> TouchedObjectsUnreadAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, Perturbation perturbation, CancellationToken cancellationToken)
    {
        var touched = perturbation.Touches.OfType<TouchedObject>().ToList();
        var planXml = perturbation.PlanCompiledInModule
            ? await ModulePlanOfAsync(connection, transaction, statement, cancellationToken)
            : await PlanOfAsync(connection, transaction, PlanText(statement), cancellationToken);
        return planXml is null || !PlanReadsObjects(planXml, touched)
            ? NotDecided($"Even with the condition applied the statement's plan does not read {string.Join(", ", touched.Select(NameOf))}, so the claim cannot be observed through it.")
            : null;
    }

    private static bool IsPlanComparison(Difference expected) =>
        expected is Difference.PlanChanged or Difference.EstimatesChanged or Difference.PlanTextChanged or Difference.ParallelismChanged;

    private static EngineVerification ClassifyParallelism(Perturbation perturbation, Observation baseline, Observation perturbed) =>
        baseline.Statements is null || perturbed.Statements is null
            ? NotDecided("The engine returned no plan for the statement.")
            : StatementParallelism.Judge(baseline.Statements, perturbed.Statements, perturbation.JudgedStatement, perturbation.StatementRewrite);

    private static string? AppliedStatementOf(Perturbation perturbation, string statement) =>
        perturbation.AppliedStatement is { } derive ? derive(statement) : statement;

    private static EngineVerification Classify(Perturbation perturbation, Observation baseline, Observation perturbed)
    {
        var expected = perturbation.Expected;
        if (expected == Difference.FailureSuppressed)
        {
            return ClassifyFailure(baseline, perturbed);
        }

        if (expected == Difference.ParallelismChanged)
        {
            return ClassifyParallelism(perturbation, baseline, perturbed);
        }

        if (IsPlanComparison(expected))
        {
            return ClassifyPlan(perturbation.Claim, baseline, perturbed);
        }

        if (expected == Difference.WorktableReadsAppeared)
        {
            return baseline.RecordsAffected == 0 && perturbed.RecordsAffected > 0
                ? new EngineVerification(EngineVerdict.Confirmed, "Applying the condition made the statement read a tempdb worktable.")
                : new EngineVerification(EngineVerdict.Refuted, "Applying the condition did not make the statement start reading a tempdb worktable.");
        }

        if (expected is Difference.ResultEmptied or Difference.NullAppeared && baseline.IsEmpty)
        {
            return NotDecided("The statement returns nothing even before the condition, so there is nothing for the condition to act on.");
        }

        if (expected == Difference.NullAppeared)
        {
            return perturbed.NullCells > baseline.NullCells
                ? new EngineVerification(EngineVerdict.Confirmed, "Applying the condition turned a value the statement returns into NULL.")
                : new EngineVerification(EngineVerdict.Refuted, "Applying the condition did not turn any value the statement returns into NULL.");
        }

        if (expected == Difference.ResultUnchanged)
        {
            return perturbed.SameAs(baseline)
                ? new EngineVerification(EngineVerdict.Confirmed, "Removing the text the claim says the engine ignores left the statement's result as it was.")
                : new EngineVerification(EngineVerdict.Refuted, "Removing the text the claim says the engine ignores changed the statement's result.");
        }

        if (perturbed.SameAs(baseline))
        {
            return new EngineVerification(EngineVerdict.Refuted, "Applying the condition did not change the statement's result.");
        }

        if (expected == Difference.ResultChanged)
        {
            return new EngineVerification(EngineVerdict.Confirmed, "Applying the condition changed the statement's result.");
        }

        return perturbed.IsEmpty
            ? new EngineVerification(
                EngineVerdict.Confirmed,
                string.Create(CultureInfo.InvariantCulture, $"Applying the condition emptied the statement's result ({baseline.Rows.Count} row(s) and {baseline.RecordsAffected} affected before)."))
            : NotDecided("The condition changed the statement's result, but did not empty it as the claim describes.");
    }

    private static EngineVerification ClassifyPlan(PlanClaim? claim, Observation baseline, Observation perturbed)
    {
        if (claim is not null)
        {
            return ClassifyClaim(claim, baseline, perturbed);
        }

        if (baseline.Plan is null || perturbed.Plan is null)
        {
            return NotDecided("The engine returned no plan for the statement.");
        }

        return string.Equals(baseline.Plan, perturbed.Plan, StringComparison.Ordinal)
            ? new EngineVerification(EngineVerdict.Refuted, "Applying the condition did not change the statement's plan.")
            : new EngineVerification(EngineVerdict.Confirmed, "Applying the condition changed the statement's plan.");
    }

    private static EngineVerification ClassifyClaim(PlanClaim claim, Observation baseline, Observation perturbed)
    {
        if (baseline.View is not { IsEmpty: false } before || perturbed.View is not { IsEmpty: false } after)
        {
            return NotDecided("The engine returned no plan for the statement the claim is about.");
        }

        return claim.Holds(before, after)
            ? new EngineVerification(EngineVerdict.Confirmed, $"Applying the condition showed {claim.Description}.")
            : new EngineVerification(EngineVerdict.Refuted, $"Applying the condition did not show {claim.Description}.");
    }

    private static EngineVerification ClassifyFailure(Observation baseline, Observation perturbed)
    {
        if (baseline.FailureNumber is null)
        {
            return perturbed.FailureNumber is null
                ? new EngineVerification(EngineVerdict.Refuted, "The statement does not fail even without the condition, so nothing is being silently skipped.")
                : NotDecided("The statement succeeds without the condition but fails with it, which is the opposite of what the claim describes.");
        }

        return perturbed.FailureNumber is null
            ? new EngineVerification(EngineVerdict.Confirmed, string.Create(CultureInfo.InvariantCulture, $"Without the condition the statement fails with error {baseline.FailureNumber}; with it the statement succeeds silently."))
            : new EngineVerification(EngineVerdict.Refuted, string.Create(CultureInfo.InvariantCulture, $"The statement still fails with error {perturbed.FailureNumber} when the condition is applied."));
    }

    private sealed record Observe(Difference Expected, string? AfterQuery, bool PlanInModule = false, PlanClaim? Claim = null);

    private static async Task<Observation> ObserveOnceAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, Observe observe, CancellationToken cancellationToken)
    {
        if (observe.Expected == Difference.ParallelismChanged)
        {
            return await ObserveParallelismAsync(connection, transaction, statement, observe, cancellationToken);
        }

        if (IsPlanComparison(observe.Expected))
        {
            return await ObservePlanAsync(connection, transaction, statement, observe, cancellationToken);
        }

        if (observe.Expected == Difference.WorktableReadsAppeared)
        {
            return await ObserveWorktableReadsAsync(connection, transaction, statement, cancellationToken);
        }

        var allowFailure = observe.Expected == Difference.FailureSuppressed;
        await transaction.SaveAsync(StatementSavepoint, cancellationToken);
        try
        {
            await using var command = new SqlCommand(statement, connection, transaction) { CommandTimeout = 120 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<string>();
            do
            {
                await ReadRowsAsync(reader, string.Empty, rows, cancellationToken);
            }
            while (await reader.NextResultAsync(cancellationToken));

            var affected = reader.RecordsAffected;
            await reader.CloseAsync();
            if (observe.AfterQuery is { } after)
            {
                await using var stored = new SqlCommand(after, connection, transaction) { CommandTimeout = 120 };
                await using var storedReader = await stored.ExecuteReaderAsync(cancellationToken);
                await ReadRowsAsync(storedReader, "after:", rows, cancellationToken);
            }

            return new Observation(rows, affected);
        }
        catch (SqlException ex) when (allowFailure)
        {
            return new Observation([], -1, ex.Number);
        }
        finally
        {
            await transaction.RollbackAsync(StatementSavepoint, CancellationToken.None);
        }
    }

    private static async Task<Observation> ObserveWorktableReadsAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, CancellationToken cancellationToken)
    {
        var reads = 0;
        var pattern = VerifierRegex.Create(@"Table 'Worktable'\. Scan count \d+, logical reads (\d+)", RegexOptions.None);
        void Count(object sender, SqlInfoMessageEventArgs args) =>
            reads += pattern.Matches(args.Message).Sum(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));

        await transaction.SaveAsync(StatementSavepoint, cancellationToken);
        connection.InfoMessage += Count;
        try
        {
            await using var command = new SqlCommand(
                "SET STATISTICS IO ON;\n" + statement + "\nSET STATISTICS IO OFF;", connection, transaction) { CommandTimeout = 120 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.NextResultAsync(cancellationToken))
            {
            }

            await reader.CloseAsync();
            return new Observation([], reads > 0 ? 1 : 0);
        }
        finally
        {
            connection.InfoMessage -= Count;
            await transaction.RollbackAsync(StatementSavepoint, CancellationToken.None);
        }
    }

    private static async Task<Observation> ObservePlanAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, Observe observe, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> documents;
        if (observe.PlanInModule)
        {
            documents = await ModulePlansOfAsync(connection, transaction, statement, cancellationToken);
        }
        else
        {
            documents = await PlanOfAsync(connection, transaction, PlanText(statement), cancellationToken) is { } single ? [single] : [];
        }

        if (LastOf(documents) is not { } plan)
        {
            return new Observation([], 0);
        }

        var view = observe.Claim is { } claim
            ? new PlanView(await ClaimedStatementsAsync(connection, transaction, claim, documents, cancellationToken))
            : null;
        var signature = observe.Claim?.Statement is null ? SignatureOf(observe.Expected, plan) : string.Join(";", documents.Select(d => SignatureOf(observe.Expected, d)));
        return new Observation([], 0, null, signature, View: view);
    }

    private static async Task<IReadOnlyList<XElement>> ClaimedStatementsAsync(
        SqlConnection connection, SqlTransaction transaction, PlanClaim claim, IReadOnlyList<string> documents, CancellationToken cancellationToken)
    {
        var parsed = documents.Select(XDocument.Parse).ToList();
        if (claim.Statement is not { } flagged)
        {
            return [.. parsed.Select(d => d.Root!)];
        }

        await using var command = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name));", connection, transaction);
        command.Parameters.AddWithValue("@name", flagged.ModuleQualifiedName);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string definition)
        {
            return [];
        }

        return
        [
            .. parsed.SelectMany(d => d.Descendants())
                .Where(e => e.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal)
                    && (string?)e.Attribute("StatementText") is { } text
                    && PlanClaims.CoversLine(definition, text, flagged.Line)),
        ];
    }

    private static async Task<Observation> ObserveParallelismAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, Observe observe, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> documents;
        if (observe.PlanInModule)
        {
            documents = await ModulePlansOfAsync(connection, transaction, statement, cancellationToken);
        }
        else
        {
            documents = await PlanOfAsync(connection, transaction, PlanText(statement), cancellationToken) is { } plan ? [plan] : [];
        }

        if (documents.Count == 0)
        {
            return new Observation([], 0);
        }

        var statements = StatementParallelism.Read(documents);
        return new Observation([], 0, null, StatementParallelism.Signature(statements), statements);
    }

    private static async Task ReadRowsAsync(SqlDataReader reader, string prefix, List<string> rows, CancellationToken cancellationToken)
    {
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new object?[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(prefix + string.Join('|', values.Select(CellText)));
        }
    }

    private static string? CellText(object? value) => value switch
    {
        DBNull => NullCell,
        DateTime moment => moment.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static string SignatureOf(Difference expected, string planXml) => expected switch
    {
        Difference.EstimatesChanged => EstimateSignature(planXml),
        Difference.PlanTextChanged => PlanTextSignature(planXml),
        _ => PlanSignature(planXml),
    };

    private static string PlanTextSignature(string planXml) =>
        string.Join(
            ";",
            XDocument.Parse(planXml).Descendants().SelectMany(e => e.Attributes()).Where(a => a.Name.LocalName == "ScalarString").Select(a => a.Value));

    private static string EstimateSignature(string planXml) =>
        string.Join(
            ";",
            XDocument.Parse(planXml).Descendants().Where(e => e.Name.LocalName == "RelOp").Select(e =>
                (string?)e.Attribute("PhysicalOp") + "=" + (string?)e.Attribute("EstimateRows")));

    private static string PlanSignature(string planXml) =>
        string.Join(
            ";",
            XDocument.Parse(planXml).Descendants().Where(e => e.Name.LocalName == "RelOp").Select(e =>
                (string?)e.Attribute("PhysicalOp") + ":" + string.Join(",", e.Descendants().Where(o => o.Name.LocalName == "Object").Select(o => (string?)o.Attribute("Table") + "/" + (string?)o.Attribute("Index")))));

    private static async Task<bool> PlanReadsEveryObjectAsync(
        SqlConnection connection, string statement, IReadOnlyList<TouchedObject> touches, CancellationToken cancellationToken)
    {
        var planXml = await PlanOfAsync(connection, null, statement, cancellationToken);
        if (planXml is null)
        {
            return false;
        }

        return PlanReadsObjects(planXml, touches);
    }

    private static bool PlanReadsObjects(string planXml, IReadOnlyList<TouchedObject> touches)
    {
        var objects = XDocument.Parse(planXml).Descendants().Where(e => e.Name.LocalName == "Object").ToList();
        return touches.All(t => objects.Exists(e =>
            string.Equals(Unbracket((string?)e.Attribute("Table")), t.Name, StringComparison.OrdinalIgnoreCase)
            && (t.Schema is null || string.Equals(Unbracket((string?)e.Attribute("Schema")), t.Schema, StringComparison.OrdinalIgnoreCase))));
    }

    private static async Task<string?> ModulePlanOfAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, CancellationToken cancellationToken) =>
        LastOf(await ModulePlansOfAsync(connection, transaction, statement, cancellationToken));

    private static string? LastOf(IReadOnlyList<string> plans) => plans.Count > 0 ? plans[^1] : null;

    private static async Task<IReadOnlyList<string>> ModulePlansOfAsync(
        SqlConnection connection, SqlTransaction transaction, string statement, CancellationToken cancellationToken)
    {
        const string ProbeName = "#silentscan_plan_probe";
        await transaction.SaveAsync(StatementSavepoint, cancellationToken);
        try
        {
            await using (var create = new SqlCommand($"CREATE PROCEDURE {ProbeName} AS BEGIN {statement} END;", connection, transaction))
            {
                await create.ExecuteNonQueryAsync(cancellationToken);
            }

            IReadOnlyList<string> planXml = [];
            await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection, transaction))
            {
                await on.ExecuteNonQueryAsync(cancellationToken);
            }

            try
            {
                await using var run = new SqlCommand($"EXEC {ProbeName};", connection, transaction) { CommandTimeout = 120 };
                planXml = await ReadShowPlansAsync(run, cancellationToken);
            }
            finally
            {
                await using var off = new SqlCommand("SET STATISTICS XML OFF;", connection, transaction);
                await off.ExecuteNonQueryAsync(CancellationToken.None);
            }

            return planXml;
        }
        finally
        {
            await transaction.RollbackAsync(StatementSavepoint, CancellationToken.None);
        }
    }

    private static async Task<string?> PlanOfAsync(
        SqlConnection connection, SqlTransaction? transaction, string statement, CancellationToken cancellationToken)
    {
        await using (var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection, transaction))
        {
            await on.ExecuteNonQueryAsync(cancellationToken);
        }

        string? planXml = null;
        try
        {
            await using var command = new SqlCommand(statement, connection, transaction) { CommandTimeout = 120 };
            planXml = await ReadShowPlanAsync(command, cancellationToken);
        }
        finally
        {
            await using var off = new SqlCommand("SET SHOWPLAN_XML OFF;", connection, transaction);
            await off.ExecuteNonQueryAsync(CancellationToken.None);
        }

        return planXml;
    }

    private static async Task<string?> ReadShowPlanAsync(SqlCommand command, CancellationToken cancellationToken) =>
        LastOf(await ReadShowPlansAsync(command, cancellationToken));

    private static async Task<IReadOnlyList<string>> ReadShowPlansAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var plans = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        do
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string) && reader.GetString(0) is { } value
                    && value.Contains("ShowPlanXML", StringComparison.Ordinal))
                {
                    plans.Add(value);
                }
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        return plans;
    }

    private static string? Unbracket(string? name) => name?.Trim('[', ']');

    private static string? UnreadTouch(string statement, IReadOnlyList<ITouch> touches)
    {
        foreach (var expression in touches.OfType<TouchedExpression>())
        {
            var first = statement.IndexOf(expression.Text, StringComparison.OrdinalIgnoreCase);
            if (first < 0 || (!expression.EveryOccurrence && statement.IndexOf(expression.Text, first + 1, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return $"expression '{expression.Text}'";
            }
        }

        return null;
    }

    private static string PlanText(string statement)
    {
        const string Prefix = "EXEC sp_executesql N'";
        var trimmed = statement.Trim().TrimEnd(';');
        return trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && trimmed[^1] == (char)39
            ? trimmed.Substring(Prefix.Length, trimmed.Length - Prefix.Length - 1).Replace("''", "'", StringComparison.Ordinal)
            : statement;
    }

    private static string NameOf(TouchedObject touched) => touched.Schema is null ? touched.Name : touched.Schema + "." + touched.Name;

    private static EngineVerification NotDecided(string detail) => new(EngineVerdict.NotDecided, detail);

    private sealed record Observation(
        List<string> Rows, int RecordsAffected, int? FailureNumber = null, string? Plan = null, IReadOnlyList<StatementPlan>? Statements = null,
        PlanView? View = null)
    {
        public int NullCells => Rows.Sum(row => row.Split('|').Count(cell => string.Equals(cell, NullCell, StringComparison.Ordinal)));

        public bool IsEmpty => Rows.Count == 0 && RecordsAffected <= 0;

        public bool SameAs(Observation other) =>
            RecordsAffected == other.RecordsAffected && FailureNumber == other.FailureNumber && Plan == other.Plan && Rows.SequenceEqual(other.Rows, StringComparer.Ordinal);
    }
}

public static class RuleVerifierRegistry
{
    private static readonly Lazy<IReadOnlyDictionary<string, IRuleVerifier>> Verifiers = new(Discover);

    public static IReadOnlyDictionary<string, IRuleVerifier> All => Verifiers.Value;

    public static IRuleVerifier? For(string ruleId) => All.TryGetValue(ruleId, out var verifier) ? verifier : null;

    private static Dictionary<string, IRuleVerifier> Discover()
    {
        var verifiers = new Dictionary<string, IRuleVerifier>(StringComparer.Ordinal);
        var candidates = typeof(IRuleVerifier).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsClass: true } && typeof(IRuleVerifier).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null);
        foreach (var type in candidates)
        {
            var verifier = (IRuleVerifier)Activator.CreateInstance(type)!;
            if (!verifiers.TryAdd(verifier.RuleId, verifier))
            {
                throw new InvalidOperationException($"Rule {verifier.RuleId} has more than one verifier: {verifiers[verifier.RuleId].GetType().Name} and {type.Name}.");
            }
        }

        return verifiers;
    }
}
