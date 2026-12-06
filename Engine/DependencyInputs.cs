using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class DependencyInputs
{
    public static IEnumerable<Variant> For(Target target, InvocationExpressionSyntax call, IMethodSymbol method, ITypeSymbol? result)
    {
        if(result?.SpecialType is not (SpecialType.System_String or SpecialType.System_Int32))yield break;
        ExpressionSyntax expression=call;
        while(expression.Parent is AwaitExpressionSyntax or ParenthesizedExpressionSyntax)
            expression=(ExpressionSyntax)expression.Parent;
        IEnumerable<ExpressionSyntax> uses=[expression];
        if(expression.Parent is EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax local})
        {
            var symbol=target.Model.GetDeclaredSymbol(local);
            uses=target.Syntax.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(id=>SymbolEqualityComparer.Default.Equals(target.Model.GetSymbolInfo(id).Symbol,symbol));
        }
        var seen=new HashSet<object>();
        foreach(var use in uses)
        {
            if(use.Parent is not BinaryExpressionSyntax comparison ||
                comparison.OperatorToken.Text is not ("<" or ">" or "<=" or ">=" or "==" or "!="))continue;
            var other=comparison.Left==use?comparison.Right:comparison.Left;
            var limit=target.Model.GetConstantValue(other);
            if(!limit.HasValue)continue;
            IEnumerable<object> values=limit.Value switch {
                int n when result.SpecialType==SpecialType.System_Int32=>new long[]{(long)n-1,n,(long)n+1}.Where(v=>v>=int.MinValue && v<=int.MaxValue).Select(v=>(object)(int)v),
                string s when result.SpecialType==SpecialType.System_String=>new object[]{s,s+" other"},
                _=>[]};
            foreach(var value in values)
                if(seen.Add(value))yield return new(method.Name+"Returns"+value,Choice:new(call.SpanStart,value));
        }
    }
}
