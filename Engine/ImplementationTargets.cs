using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
namespace UTestGen.Engine;

internal static class ImplementationTargets
{
    public static async Task<List<Target>> Receivers(Target target,CancellationToken token)
    {
        var result=new List<Target>();
        var derived=await SymbolFinder.FindDerivedClassesAsync(target.Method.ContainingType,target.Project.Solution,cancellationToken:token);
        foreach(var receiver in derived.Where(type=>!type.IsAbstract && !Fixtures.Open(type) && type.DeclaredAccessibility==Accessibility.Public &&
            type.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public)))
        {
            // Hidden or overridden members have a different body.
            bool changed=false;
            for(var cur=receiver;cur!=null && cur.OriginalDefinition.GetDocumentationCommentId()!=target.Method.ContainingType.OriginalDefinition.GetDocumentationCommentId();cur=cur.BaseType)
                if(cur.GetMembers(target.Method.Name).Any()){changed=true;break;}
            if(!changed)result.Add(target with {ReceiverType=receiver});
        }
        return result;
    }

    public static async Task<List<Target>> Find(Target target,CancellationToken token)
    {
        var solution=target.Project.Solution;
        var symbols=target.Method.ContainingType.TypeKind==TypeKind.Interface
            ? await SymbolFinder.FindImplementationsAsync(target.Method,solution,cancellationToken:token)
            : await SymbolFinder.FindOverridesAsync(target.Method,solution,cancellationToken:token);
        var result=new List<Target>();
        foreach(var symbol in symbols.OfType<IMethodSymbol>().Where(s=>!s.IsAbstract))
        {
            var original=await SymbolFinder.FindSourceDefinitionAsync(symbol,solution,token) as IMethodSymbol ?? symbol;
            if(original.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is not MethodDeclarationSyntax body ||
                solution.GetDocument(body.SyntaxTree) is not {} document || await document.GetSemanticModelAsync(token) is not {} model)continue;
            var source=new Target(original,body,model,document.Project);
            if(original.ContainingType.IsAbstract && !original.IsStatic)
                result.AddRange(await Receivers(source,token));
            else result.Add(source);
        }
        if(target.Method.ContainingType.TypeKind!=TypeKind.Interface || !GenericTargets.IsOpen(target.Method))
            return result.DistinctBy(t=>(t.Key,t.ReceiverType?.ToDisplayString())).ToList();
        var contracts=await GenericTargets.Find(target,null,token);
        var closed=new List<Target>();
        foreach(var implementation in result)
        {
            int start=closed.Count;
            foreach(var contract in contracts)
            {
                var owner=implementation.Method.ContainingType;
                var pattern=owner.AllInterfaces.FirstOrDefault(i=>IndexKey(i)==IndexKey(contract.Method.ContainingType));
                if(pattern==null)continue;
                var inferred=new Dictionary<int,ITypeSymbol>();
                bool Bind(ITypeSymbol a,ITypeSymbol b)
                {
                    if(a is ITypeParameterSymbol {TypeParameterKind:TypeParameterKind.Type} p)
                    {
                        if(inferred.TryGetValue(p.Ordinal,out var value))return Fixtures.TypeName(value)==Fixtures.TypeName(b);
                        inferred[p.Ordinal]=b;return true;
                    }
                    if(a is IArrayTypeSymbol x && b is IArrayTypeSymbol y)return x.Rank==y.Rank && Bind(x.ElementType,y.ElementType);
                    return a is INamedTypeSymbol left && b is INamedTypeSymbol right && IndexKey(left)==IndexKey(right) &&
                        left.TypeArguments.Zip(right.TypeArguments).All(pair=>Bind(pair.First,pair.Second));
                }
                if(!Bind(pattern,contract.Method.ContainingType) || inferred.Count!=owner.Arity)continue;
                // Constrained implementations need a known closed usage satisfying their own constraints.
                if(owner.TypeParameters.Any(p=>p.ConstraintTypes.Length>0 || p.HasConstructorConstraint || p.HasReferenceTypeConstraint || p.HasValueTypeConstraint))continue;
                var receiver=owner.Arity==0?owner:owner.Construct(owner.TypeParameters.Select(p=>inferred[p.Ordinal]).ToArray());
                var method=receiver.GetMembers().OfType<IMethodSymbol>().First(m=>Index.Key(m)==implementation.Key);
                if(method.IsGenericMethod)method=method.Construct(contract.Method.TypeArguments.ToArray());
                closed.Add(implementation with {Method=method});
            }
            if(start==closed.Count)closed.Add(implementation);
        }
        return closed;
        static string IndexKey(INamedTypeSymbol type)=>type.ContainingAssembly.Identity+"|"+type.OriginalDefinition.GetDocumentationCommentId();
    }
}
