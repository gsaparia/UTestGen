using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class ScenarioInputs
{
    public static IEnumerable<int> Lengths(Target t,IParameterSymbol p)
    {
        foreach(var pattern in t.Syntax.DescendantNodes().OfType<IsPatternExpressionSyntax>())
            if(SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(pattern.Expression).Symbol,p))
                foreach(var sub in pattern.Pattern.DescendantNodesAndSelf().OfType<SubpatternSyntax>())
                    if(sub.NameColon?.Name.Identifier.ValueText=="Length" && sub.Pattern is ConstantPatternSyntax c &&
                       t.Model.GetConstantValue(c.Expression) is {Value:int length} && length is >=0 and <=4096)yield return length;
        foreach(var b in t.Syntax.DescendantNodes().OfType<BinaryExpressionSyntax>())
        {
            foreach(var (side,other) in new[]{(b.Left,b.Right),(b.Right,b.Left)})
                if(side is MemberAccessExpressionSyntax {Name.Identifier.ValueText:"Length"} length &&
                   SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(length.Expression).Symbol,p) &&
                   t.Model.GetConstantValue(other) is {HasValue:true,Value:int n} && n is >=0 and <=4096)
                    yield return n;
        }
    }

    public static Value ConstructorValue(IParameterSymbol p,int depth)
    {
        int seed=p.Ordinal+1;
        var attributes=p.GetAttributes().Concat(p.ContainingType.GetMembers(p.Name).OfType<IPropertySymbol>().SelectMany(x=>x.GetAttributes())).ToArray();
        var range=attributes.FirstOrDefault(a=>a.AttributeClass?.ToDisplayString()=="System.ComponentModel.DataAnnotations.RangeAttribute");
        if(range?.ConstructorArguments is [{Value:int low},{Value:int high}] && low<=high)seed=Math.Clamp(seed,low,high);
        if(Numeric(p.Type.SpecialType,seed) is {} number)return number;
        if(p.Type.SpecialType==SpecialType.System_String)
        {
            var email=attributes.Any(a=>a.AttributeClass?.Name=="EmailAddressAttribute") || p.Name.Equals("email",StringComparison.OrdinalIgnoreCase);
            var value=email ? "shopper"+seed+"@example.test" : p.Name+" sample";
            foreach(var attr in attributes)
            {
                if(attr.ConstructorArguments is not [{Value:int limit}] || limit<0 || limit>8192)continue;
                if(attr.AttributeClass?.Name=="MinLengthAttribute")value=value.PadRight(limit,'a');
                if(attr.AttributeClass?.Name=="StringLengthAttribute")
                    foreach(var pair in attr.NamedArguments)if(pair.Key=="MinimumLength" && pair.Value.Value is int min && min>=0 && min<=limit)value=value.PadRight(min,'a');
                if(attr.AttributeClass?.Name is "MaxLengthAttribute" or "StringLengthAttribute" && value.Length>limit)value=value[..limit];
            }
            return new(Literal(value),value);
        }
        if(Element(p.Type) is {SpecialType:SpecialType.System_String} element)
        {
            var sample=p.Name+" item";
            string collection=p.Type is IArrayTypeSymbol ? "new string[]" : "new global::System.Collections.Generic.List<string>";
            return new(collection+" { "+Literal(sample)+" }",new object?[]{sample});
        }
        if(p.Type.TypeKind==TypeKind.Enum && p.Type.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f=>f.HasConstantValue) is {} field)
            return new(TypeName(p.Type)+"."+Id(field.Name),field.ConstantValue);
        return Make(p.Type,depth);
    }

    public static IEnumerable<Stub> UnreachedCalls(Target t,Dictionary<string,object?> environment,IReadOnlyList<Stub> reached)
    {
        var seen=new HashSet<string>();
        foreach(var call in t.Syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if(call.Expression is not MemberAccessExpressionSyntax access ||
               !environment.TryGetValue(access.Expression.ToString().Replace("this.",""),out var value) || value is not Proxy proxy ||
               t.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol method || method.IsGenericMethod || method.Parameters.Any(p=>p.RefKind!=RefKind.None) ||
               method.ContainingType.TypeKind!=TypeKind.Interface && !method.IsVirtual && !method.IsAbstract ||
               reached.Any(s=>s.Receiver==proxy && SymbolEqualityComparer.Default.Equals(s.Method,method)) ||
               !seen.Add(proxy.Local+Index.Key(method)))continue;
            yield return new(proxy,method,null,null,new string?[method.Parameters.Length],0);
        }
    }
}
