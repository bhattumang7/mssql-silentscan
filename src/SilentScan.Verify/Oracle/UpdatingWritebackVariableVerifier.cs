using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class UpdatingWritebackVariableVerifier : RuleVerifier<ForcedSerialFinding>
{
    public override string RuleId => FindingRuleIds.ForcedSerialUpdatingWritebackVariableRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText is not { Length: > 1 } variable)
        {
            return Perturbation.NotApplicable("The finding does not carry the assigned variable.");
        }

        var name = Regex.Escape(variable);
        var read = Regex.Escape(finding.ReadVariable ?? variable);
        var assignsItself = VerifierRegex.Create(@"(?<![\w@$#])" + name + @"\s*(?:[-+*/%&|^])?=[^;]*?(?<![\w@$#])" + read + @"(?![\w@$#])|(?<![\w@$#])" + name + @"\s*[-+*/%&|^]=", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var compound = VerifierRegex.Create(@"(?<![\w@$#])(" + name + @")\s*[-+*/%&|^]=", RegexOptions.IgnoreCase);
        var readOfItself = VerifierRegex.Create(@"(?<=(?<![\w@$#])" + name + @"\s*=[^;]*?)(?<![\w@$#])" + read + @"(?![\w@$#])", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        Func<string, string> withoutSelfRead = text => compound.IsMatch(text) ? compound.Replace(text, "$1 =", 1) : readOfItself.Replace(text, "0", 1);
        return new Perturbation(
            [],
            Difference.ParallelismChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection,
                transaction,
                finding.SourcePath,
                string.Empty,
                definition => withoutSelfRead(definition),
                cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                JudgedStatement: assignsItself.IsMatch,
                StatementRewrite: withoutSelfRead));
    }
}
