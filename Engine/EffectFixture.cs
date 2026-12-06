using Microsoft.CodeAnalysis;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// An existing test project can supply an isolated fixture for a concrete external effect.
internal static class EffectFixture
{
    internal static IEnumerable<(string Name,string Outcome,string Body)> Read(Target target,Profile profile,bool modernMSTest,Compilation? destination)
    {
        var method=target.Method;
        if(destination==null)yield break;
        var result=Async(method.ReturnType)?((INamedTypeSymbol)method.ReturnType).TypeArguments.FirstOrDefault():method.ReturnsVoid?null:method.ReturnType;
        var factories=destination.GetSymbolsWithName("Create"+method.Name+"Scenario",SymbolFilter.Member)
            .OfType<IMethodSymbol>().Where(f=>f.IsStatic && !f.IsGenericMethod && !Open(f.ContainingType) &&
                f.Parameters.Length==0 && destination.IsSymbolAccessibleWithin(f,destination.Assembly));
        foreach(var factory in factories)
        {
            var type=(Async(factory.ReturnType) && factory.ReturnType is INamedTypeSymbol {TypeArguments:[var inner]} ? inner : factory.ReturnType) as INamedTypeSymbol;
            if(type==null || type.IsRefLikeType)continue;
            var props=type.GetMembers().OfType<IPropertySymbol>().Where(p=>!p.IsStatic && !p.IsIndexer && p.GetMethod!=null && destination.IsSymbolAccessibleWithin(p.GetMethod,destination.Assembly)).ToList();
            var sut=props.FirstOrDefault(p=>p.Name=="Sut" && EqualType(p.Type,method.ContainingType));
            static bool ExceptionCheck(IMethodSymbol check)
            {
                if(check.Name!="AssertException" || check.Parameters is not [var error])return false;
                for(var type=error.Type as INamedTypeSymbol;type!=null;type=type.BaseType)
                    if(type.ToDisplayString()=="System.Exception")return true;
                return false;
            }
            var checks=type.GetMembers().OfType<IMethodSymbol>().Where(m=>m.Name.StartsWith("Assert",StringComparison.Ordinal)).Where(m=>!m.IsStatic && !m.IsGenericMethod && (ExceptionCheck(m) || (result==null ? m.Parameters.IsEmpty : m.Parameters is [var p] && EqualType(p.Type,result))) &&
                destination.IsSymbolAccessibleWithin(m,destination.Assembly) && (m.ReturnsVoid || Async(m.ReturnType) && m.ReturnType is INamedTypeSymbol {Arity:0}));
            var methods=checks.ToArray();
            var verify=methods.Length==1 ? methods[0] : methods.FirstOrDefault(m=>m.Name=="AssertOutcome");
            if((!method.IsStatic && sut==null) || verify==null)continue;
            var arguments=method.Parameters.Select(p=>props.FirstOrDefault(prop=>prop.Name.Equals(p.Name,StringComparison.OrdinalIgnoreCase) && EqualType(prop.Type,p.Type))).ToArray();
            if(arguments.Any(p=>p==null))continue;
            var interfaces=type.AllInterfaces.Select(i=>i.ToDisplayString()).ToHashSet();
            var dispose=interfaces.Contains("System.IAsyncDisposable")?"await using ":interfaces.Contains("System.IDisposable")?"using ":"";
            string setup=(Async(factory.ReturnType)?"await ":"")+TypeName(factory.ContainingType)+"."+Id(factory.Name)+"()";
            // Strongly typed fixture properties preserve nullable type arguments through
            // C# inference. Keep explicit arguments for return-only parameters and overload sets.
            bool ContainsParameter(ITypeSymbol type,ITypeParameterSymbol parameter)=>type switch {
                ITypeParameterSymbol p=>SymbolEqualityComparer.Default.Equals(p,parameter),
                IArrayTypeSymbol array=>ContainsParameter(array.ElementType,parameter),
                INamedTypeSymbol named=>named.TypeArguments.Any(a=>ContainsParameter(a,parameter)),_=>false};
            var declaration=method.OriginalDefinition;
            bool infer=method.IsGenericMethod && method.ContainingType.GetMembers(method.Name).OfType<IMethodSymbol>().Count()==1 &&
                declaration.TypeParameters.All(tp=>declaration.Parameters.Any(p=>ContainsParameter(p.Type,tp)));
            string invocation=(method.IsStatic?TypeName(method.ContainingType):"fixture.Sut")+"."+(infer?Id(method.Name):Generator.MethodName(method))+"("+string.Join(", ",arguments.Select(p=>"fixture."+Id(p!.Name)))+")";
            var label=factory.GetAttributes().FirstOrDefault(a=>a.AttributeClass?.ToDisplayString()=="System.ComponentModel.DescriptionAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
            var outcome=label!=null && Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(label) ? label :
                verify.Name is "AssertOutcome" or "Assert" ? "SatisfiesFixtureContract" : verify.Name["Assert".Length..];
            if(ExceptionCheck(verify))
            {
                bool async=Async(method.ReturnType);
                var act=async?"global::System.Func<global::System.Threading.Tasks.Task> act = async () => { await "+invocation+"; };":"global::System.Action act = () => { "+invocation+"; };";
                var assertion=Generator.Throws(profile,TypeName(verify.Parameters[0].Type),async,modernMSTest).TrimEnd(';');
                yield return (factory.ContainingType.Name,"Throws"+verify.Parameters[0].Type.Name,"// Arrange\n"+dispose+"var fixture = "+setup+";\n\n// Act\n"+act+"\n\n// Assert\nvar failure = "+assertion+";\n"+(Async(verify.ReturnType)?"await ":"")+"fixture."+Id(verify.Name)+"(failure"+(profile.Assertions=="FluentAssertions"?".Which":"")+");");
                continue;
            }
            yield return (factory.ContainingType.Name,outcome,"// Arrange\n"+dispose+"var fixture = "+setup+";\n\n// Act\n"+(result==null?"":"var actual = ")+(Async(method.ReturnType)?"await ":"")+invocation+";\n\n// Assert\n"+(Async(verify.ReturnType)?"await ":"")+"fixture."+Id(verify.Name)+"("+(result==null?"":"actual")+");");
        }
    }
    static bool EqualType(ITypeSymbol a,ITypeSymbol b)=>TypeName(a)==TypeName(b) && a.ContainingAssembly?.Identity.Name==b.ContainingAssembly?.Identity.Name;
}
