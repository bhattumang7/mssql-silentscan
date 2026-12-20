using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class ClrTableFunctionDataAccessVerifier : RuleVerifier<ForcedSerialFinding>
{
    private const string Loaded = "#silentscan_loaded";

    public override string RuleId => FindingRuleIds.ForcedSerialClrTableFunctionDataAccessRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText is not { Length: > 0 } function)
        {
            return Perturbation.NotApplicable("The finding does not name the function.");
        }

        var name = function[(function.LastIndexOf('.') + 1)..].Trim('[', ']');
        var called = VerifierRegex.Create(@"(?<![\w@$#.])(?:\[?dbo\]?\.)?\[?" + Regex.Escape(name) + @"\]?\s*\([^()]*\)", RegexOptions.IgnoreCase);
        var written = string.Empty;
        return new Perturbation(
            [],
            Difference.PlanChanged,
            async (connection, transaction, cancellationToken) =>
            {
                await using var read = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name));", connection, transaction);
                read.Parameters.AddWithValue("@name", finding.SourcePath);
                if (await read.ExecuteScalarAsync(cancellationToken) is not string definition || called.Match(definition) is not { Success: true } call)
                {
                    return 0;
                }

                await using var load = new SqlCommand("SELECT * INTO " + Loaded + " FROM " + call.Value + ";", connection, transaction);
                await load.ExecuteNonQueryAsync(cancellationToken);
                return await ModuleRecompiler.RecompileAsync(
                    connection, transaction, finding.SourcePath, string.Empty,
                    module =>
                    {
                        written = module;
                        return called.Replace(module, Loaded);
                    },
                    cancellationToken);
            },
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, _ => written, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(
                    (loaded, asWritten) => !loaded.HasNonParallelReason("CouldNotGenerateValidParallelPlan")
                        && asWritten.HasNonParallelReason("CouldNotGenerateValidParallelPlan"),
                    "a serial plan that disappears when the function rows are loaded into a temporary table first",
                    new FlaggedStatement(finding.SourcePath, finding.Line))));
    }
}
