using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;

internal static class PathInventory
{
    public static IEnumerable<string> Describe(Target target,HashSet<string> traces)
    {
        foreach(var node in target.Syntax.DescendantNodesAndSelf(n=>n==target.Syntax || n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
        {
            SyntaxNode site=node;
            string[] decisions;
            switch(node)
            {
                case IfStatementSyntax condition:site=condition.Condition;decisions=["True","False"];break;
                case ConditionalExpressionSyntax or ConditionalAccessExpressionSyntax or CatchFilterClauseSyntax:decisions=["True","False"];break;
                case BinaryExpressionSyntax op when op.IsKind(SyntaxKind.CoalesceExpression) || op.IsKind(SyntaxKind.LogicalAndExpression) || op.IsKind(SyntaxKind.LogicalOrExpression):
                    decisions=["True","False"];break;
                case SwitchStatementSyntax sw:
                    decisions=sw.Sections.Select(s=>s.SpanStart.ToString()).Concat(sw.Sections.Any(s=>s.Labels.Any(l=>l is DefaultSwitchLabelSyntax))?[]:new[]{"unmatched"}).ToArray();break;
                case SwitchExpressionSyntax sw: decisions=sw.Arms.Select(s=>s.SpanStart.ToString()).ToArray();break;
                case WhileStatementSyntax or ForStatementSyntax or ForEachStatementSyntax:decisions=["0","1","2+"];break;
                case DoStatementSyntax:decisions=["1","2+"];break;
                case ThrowStatementSyntax or ThrowExpressionSyntax:decisions=["throw"];break;
                case BreakStatementSyntax:decisions=["break"];break;
                case ContinueStatementSyntax:decisions=["continue"];break;
                case FinallyClauseSyntax:decisions=["finally"];break;
                case CatchClauseSyntax:decisions=["entered"];break;
                default:continue;
            }
            var outcomes=traces.Where(s=>s.StartsWith(site.SpanStart+"=")).Select(s=>s[(s.IndexOf('=')+1)..]).ToHashSet();
            var missing=decisions.Where(d=>d switch{"2+"=>!outcomes.Any(v=>int.TryParse(v,out var n)&&n>=2),"entered"=>outcomes.Count==0,_=>!outcomes.Contains(d)}).ToList();
            static string Label(SyntaxNode n,string value)
            {
                var nodes=n switch{SwitchStatementSyntax stmt=>stmt.Sections.Cast<SyntaxNode>(),SwitchExpressionSyntax expr=>expr.Arms.Cast<SyntaxNode>(),_=>[]};
                return nodes.FirstOrDefault(x=>x.SpanStart.ToString()==value) switch {SwitchSectionSyntax sec=>sec.Labels[0].ToString(),SwitchExpressionArmSyntax arm=>arm.Pattern.ToString(),_=>value};
            }
            yield return $"{target.Method.Name} · line {site.GetLocation().GetLineSpan().StartLinePosition.Line+1} · {node.Kind()} · inferred {decisions.Length-missing.Count}/{decisions.Length} outcomes" +
                (missing.Count==0?".":". Needs evidence for "+string.Join(", ",missing.Select(v=>Label(node,v)))+".");
        }
    }
}
