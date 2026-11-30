using SilentScan.Core.Common;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class ProcCallArgumentMismatchScanner
{
    public static IReadOnlyList<ProcCallArgumentMismatchFinding> Scan(ProcCallGraph graph)
    {
        var findings = new List<ProcCallArgumentMismatchFinding>();

        foreach (var edge in graph.Edges)
        {
            foreach (var argument in edge.Arguments)
            {
                AddIfNarrowing(findings, edge, argument, graph);
            }
        }

        return
        [
            .. findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];
    }

    private static void AddIfNarrowing(List<ProcCallArgumentMismatchFinding> findings, ProcCallEdge edge, ProcCallArgument argument, ProcCallGraph graph)
    {
        if (argument.CallerVariableWasAssignedBeforeCall
            && argument.CallerArgumentType is { } callerType
            && argument.FormalParameterType is { } formalType
            && WriteLossClassifier.Classify(formalType, callerType, argument.CallerArgumentExpression, isVariableTarget: true, defaultCollation: graph.DefaultCollation, compatibilityLevel: graph.CompatibilityLevel) is { } passedInKind
            && !(edge.NumericRoundAbortOn && WriteLossClassifier.RaisesUnderNumericRoundAbort(passedInKind, formalType, callerType)))
        {
            findings.Add(new ProcCallArgumentMismatchFinding(
                edge.CallerScopeQualifiedName, edge.CalleeQualifiedName, argument.FormalParameterName,
                DisplayFor(argument), callerType.ToString(), formalType.ToString(), passedInKind, IsOutputWriteback: false,
                edge.CallSite.SourcePath, edge.CallSite.Line, edge.CallSite.Column,
                ConfidenceFor(argument)));
        }

        if (argument.FormalParameterIsOutput && argument.CallSiteHasOutputKeyword
            && argument.CallerVariableName is { } callerVariableName
            && argument.CallerArgumentType is { } outputCallerType
            && argument.FormalParameterType is { } outputFormalType
            && WriteLossClassifier.Classify(outputCallerType, outputFormalType, sourceExpression: null, isVariableTarget: true, defaultCollation: graph.DefaultCollation, compatibilityLevel: graph.CompatibilityLevel) is { } passedBackKind
            && !(edge.NumericRoundAbortOn && WriteLossClassifier.RaisesUnderNumericRoundAbort(passedBackKind, outputCallerType, outputFormalType)))
        {
            findings.Add(new ProcCallArgumentMismatchFinding(
                edge.CallerScopeQualifiedName, edge.CalleeQualifiedName, argument.FormalParameterName,
                callerVariableName, outputCallerType.ToString(), outputFormalType.ToString(), passedBackKind, IsOutputWriteback: true,
                edge.CallSite.SourcePath, edge.CallSite.Line, edge.CallSite.Column));
        }
    }

    private static string DisplayFor(ProcCallArgument argument) =>
        argument.CallerVariableName
        ?? (argument.CallerArgumentExpression is { } expression ? FragmentTextRenderer.Render(expression) : argument.FormalParameterName);

    private static FindingConfidence ConfidenceFor(ProcCallArgument argument) =>
        argument.CallerFlowApproximate ? FindingConfidence.Medium : FindingConfidence.High;
}
