using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Runtime.CompilerServices;

namespace UTestGen.Engine;

// Index concrete type usages once per compilation snapshot. Resolve overloads by
// declaration identity, never by method name alone.
internal static class GenericTargets
{
    sealed class Uses
    {
        public readonly Dictionary<string,List<INamedTypeSymbol>> Types=new();
        public readonly Dictionary<string,List<IMethodSymbol>> Methods=new();
    }
    static readonly ConditionalWeakTable<Compilation,Uses> Cache=new();

    static bool HasParameters(ITypeSymbol type) => type switch {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol a => HasParameters(a.ElementType),
        INamedTypeSymbol n => n.IsUnboundGenericType || n.TypeKind==TypeKind.Error ||
            n.TypeArguments.Any(HasParameters) || n.ContainingType!=null && HasParameters(n.ContainingType),
        _=>false
    };
    internal static bool IsOpen(IMethodSymbol method) => HasParameters(method.ContainingType) || method.TypeArguments.Any(HasParameters);
    static string Key(ISymbol symbol)=>symbol.ContainingAssembly.Identity+"|"+symbol.OriginalDefinition.GetDocumentationCommentId();

    static Uses Scan(Compilation compilation,CancellationToken ct)
    {
        var uses=new Uses();
        void Add<T>(Dictionary<string,List<T>> lookup,T symbol) where T:ISymbol
        {
            var key=Key(symbol);
            if(!lookup.TryGetValue(key,out var list))lookup[key]=list=[];
            if(!list.Any(s=>SymbolEqualityComparer.Default.Equals(s,symbol)))list.Add(symbol);
        }
        foreach(var tree in compilation.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();
            if(tree.FilePath.EndsWith("GeneratedTests.cs",StringComparison.OrdinalIgnoreCase))continue;
            var model=compilation.GetSemanticModel(tree);
            foreach(var node in tree.GetRoot(ct).DescendantNodes())
            {
                if(node is GenericNameSyntax name && model.GetSymbolInfo(name,ct).Symbol is INamedTypeSymbol type && !HasParameters(type))
                    Add(uses.Types,type);
                if(node is InvocationExpressionSyntax call && model.GetSymbolInfo(call,ct).Symbol is IMethodSymbol method &&
                    method.IsGenericMethod && !IsOpen(method))
                    Add(uses.Methods,method);
            }
        }
        return uses;
    }

    internal static async Task<List<Target>> Find(Target target,Compilation? destination,CancellationToken ct)
    {
        var solution=target.Project.Solution;
        var ids=solution.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(target.Project.Id).Prepend(target.Project.Id);
        var found=new Dictionary<string,Target>();
        var observedOwners=new List<INamedTypeSymbol>();
        foreach(var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if(await solution.GetProject(id)!.GetCompilationAsync(ct) is not {} comp)continue;
            var uses=Cache.GetValue(comp,c=>Scan(c,ct));
            if(uses.Types.TryGetValue(Key(target.Method.ContainingType),out var owners))
                observedOwners.AddRange(owners.Where(o=>!HasParameters(o) && o.TypeArguments.All(a=>a.DeclaredAccessibility==Accessibility.Public)));
            var key=Key(target.Method);
            IEnumerable<IMethodSymbol> methods=target.Method.IsGenericMethod ? uses.Methods.GetValueOrDefault(key)??[] :
                (uses.Types.GetValueOrDefault(Key(target.Method.ContainingType))??[])
                .SelectMany(type=>type.GetMembers().OfType<IMethodSymbol>().Where(m=>Key(m)==key));
            foreach(var m in methods)
            {
                // Private DTOs from a calling method's containing class cannot be named in a test.
                bool Visible(ITypeSymbol type)=>type switch {
                    IArrayTypeSymbol a=>Visible(a.ElementType),
                    INamedTypeSymbol n=>n.CanBeReferencedByName && (n.DeclaredAccessibility==Accessibility.Public ||
                        destination!=null && SymbolEqualityComparer.Default.Equals(destination.Assembly,n.ContainingAssembly) && n.DeclaredAccessibility==Accessibility.Internal)
                        && (n.ContainingType==null || Visible(n.ContainingType)) && n.TypeArguments.All(Visible),
                    _=>false};
                if(m.ContainingType.TypeArguments.Concat(m.TypeArguments).All(Visible))
                    found.TryAdd(Fixtures.TypeName(m.ContainingType)+"."+string.Join(",",m.TypeArguments.Select(Fixtures.TypeName)),target with {Method=m});
            }
        }
        if(found.Count>0)return found.OrderBy(kv=>kv.Key,StringComparer.Ordinal).Select(kv=>kv.Value).ToList();
        // A plain object or integer satisfies simple CLR constraints. Such witnesses
        // exercise structural guards even when only the generic library is loaded.
        // A domain-specific contract still needs concrete examples.
        var compForFallback=target.Model.Compilation;
        var pool=new List<INamedTypeSymbol>();
        if(target.Method.TypeParameters.Concat(target.Method.ContainingType.TypeParameters).Any(p=>p.ConstraintTypes.Length>0))
            foreach(var id in ids)
            {
                if(await solution.GetProject(id)!.GetCompilationAsync(ct) is not {} c)continue;
                IEnumerable<INamedTypeSymbol> PublicTypes(INamespaceSymbol ns)
                {
                    foreach(var child in ns.GetNamespaceMembers())foreach(var type in PublicTypes(child))yield return type;
                    foreach(var type in ns.GetTypeMembers().Where(t=>t.Arity==0 && !t.IsAbstract && t.DeclaredAccessibility==Accessibility.Public))yield return type;
                }
                pool.AddRange(PublicTypes(c.Assembly.GlobalNamespace));
            }
        bool Meets(INamedTypeSymbol type,ITypeParameterSymbol p)
        {
            if((p.HasValueTypeConstraint && !type.IsValueType) || (p.HasReferenceTypeConstraint && !type.IsReferenceType) ||
                (p.HasUnmanagedTypeConstraint && !type.IsUnmanagedType) || (p.HasConstructorConstraint && !type.IsValueType &&
                 !type.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.IsEmpty)))return false;
            var lineage=type.AllInterfaces.Cast<ITypeSymbol>().ToList();
            for(var cur=type;cur!=null;cur=cur.BaseType)lineage.Add(cur);
            return p.ConstraintTypes.All(bound=>lineage.Any(a=>a.ContainingAssembly.Identity.Equals(bound.ContainingAssembly?.Identity) && Fixtures.TypeName(a)==Fixtures.TypeName(bound)));
        }
        ITypeSymbol[]? Witnesses(IEnumerable<ITypeParameterSymbol> parameters)
        {
            var result=new List<ITypeSymbol>();
            foreach(var p in parameters)
            {
                if(p.ConstraintTypes.Length!=0)
                {
                    var match=pool.FirstOrDefault(type=>Meets(type,p));
                    if(match==null)return null;
                    result.Add(match);continue;
                }
                result.Add(compForFallback.GetSpecialType(p.HasValueTypeConstraint || p.HasUnmanagedTypeConstraint
                    ? SpecialType.System_Int32 : SpecialType.System_Object));
            }
            return result.ToArray();
        }
        var owner=target.Method.ContainingType;
        if(owner.ContainingType!=null && HasParameters(owner.ContainingType))return [];
        var ownersToTry=observedOwners.DistinctBy(Fixtures.TypeName).ToList();
        if(!HasParameters(owner)) ownersToTry.Add(owner);
        else if(Witnesses(owner.TypeParameters) is {} ownerArgs)
            ownersToTry.Add(owner.OriginalDefinition.Construct(ownerArgs));
        foreach(var closedOwner in ownersToTry.DistinctBy(Fixtures.TypeName))
        {
            var closedMethod=closedOwner.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m=>Key(m)==Key(target.Method));
            if(closedMethod==null)continue;
            var methodArgs=Witnesses(closedMethod.TypeParameters);
            if(methodArgs==null)continue;
            if(methodArgs.Length>0)closedMethod=closedMethod.Construct(methodArgs);
            found.TryAdd(closedMethod.ToDisplayString(),target with {Method=closedMethod});
        }
        return found.Values.ToList();
    }
}
