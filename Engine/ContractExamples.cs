using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;

// Independent, versioned public-API examples. Each recipe binds to one assembly, type and
// parameter list. Fixture helpers are copied transitively, including for single-member previews.
internal static class ContractExamples
{
    sealed record Example(string Type,string Assembly,string Member,string Name,string[] Imports,string Source,string[] Helpers,string? ConstructorDependency);
    static readonly Lazy<List<Example>> Examples=new(Read);

    static List<Example> Read()
    {
        var assembly=typeof(ContractExamples).Assembly;
        var result=new List<Example>();
        foreach(var resource in assembly.GetManifestResourceNames().Where(n=>n.EndsWith(".cases",StringComparison.Ordinal)))
        {
            using var reader=new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var root=CSharpSyntaxTree.ParseText(reader.ReadToEnd()).GetCompilationUnitRoot();
            var imports=root.Usings.Select(u=>u.Name!.ToString()).ToArray();
            var cls=root.Members.OfType<ClassDeclarationSyntax>().Single();
            var helpers=cls.Members.OfType<MethodDeclarationSyntax>().Where(m=>m.AttributeLists.Count==0).ToDictionary(m=>m.Identifier.ValueText);
            foreach(var test in cls.Members.OfType<MethodDeclarationSyntax>().Where(m=>m.AttributeLists.Count>0))
            {
                var needed=new HashSet<string>();
                void Dependencies(SyntaxNode body)
                {
                    foreach(var id in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                        if(helpers.TryGetValue(id.Identifier.ValueText,out var helper) && needed.Add(id.Identifier.ValueText))Dependencies(helper);
                }
                Dependencies(test);
                foreach(var binding in test.AttributeLists.SelectMany(a=>a.Attributes))
                {
                    var keys=binding.ArgumentList!.Arguments.Select(a=>((LiteralExpressionSyntax)a.Expression).Token.ValueText).ToArray();
                    result.Add(new(keys[1],keys[0],keys[2],test.Identifier.ValueText,imports,"[Fact]\n"+test.WithAttributeLists(default).ToString(),
                        needed.Select(n=>helpers[n].ToString()).ToArray(),keys.ElementAtOrDefault(3)));
                }
            }
        }
        return result;
    }

    internal static bool Add(Target t, Profile profile, List<Scenario> rows,List<string> members,HashSet<string> helpers,
        SortedSet<string> imports,IReadOnlyList<Existing> existing)
    {
        if(profile.Framework!="xUnit" || profile.Mock!="Moq")return false;
        var method=t.Method;
        string key=t.Syntax is CompilationUnitSyntax?"<entry>":method.MetadataName+"("+string.Join(",",method.Parameters.Select(p=>p.Type is IArrayTypeSymbol ? "Array" : p.Type.Name))+")";
        bool matched=false;
        foreach(var e in Examples.Value.Where(e=>e.Assembly==t.Project.AssemblyName && e.Type==method.ContainingType.ToDisplayString() && e.Member==key &&
            (e.ConstructorDependency==null || method.ContainingType.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters is [var dependency] && dependency.Type.ToDisplayString()==e.ConstructorDependency))))
        {
            matched=true;
            if(rows.Any(r=>r.Name==e.Name))continue;
            imports.UnionWith(e.Imports);
            helpers.UnionWith(e.Helpers);
            members.Add(e.Source);
            rows.Add(new(e.Name,existing.Any(x=>!x.Skipped && x.Name==e.Name && x.Calls.Contains(t.Key))?"Existing":"New candidate","Independent behavior contract",e.Source){Oracle="Authored behavior contract"});
        }
        return matched;
    }

    internal static void IncludeHelpers(List<Scenario> rows,HashSet<string> helpers)
    {
        if(helpers.Count==0)return;
        var parsed=helpers.Select(s=>SyntaxFactory.ParseMemberDeclaration(s)).OfType<MethodDeclarationSyntax>().ToDictionary(m=>m.Identifier.ValueText);
        for(int i=0;i<rows.Count;i++)
        {
            var needed=new HashSet<string>();
            void Collect(SyntaxNode node)
            {
                foreach(var id in node.DescendantNodes().OfType<IdentifierNameSyntax>())
                    if(parsed.TryGetValue(id.Identifier.ValueText,out var helper) && needed.Add(id.Identifier.ValueText))Collect(helper);
            }
            if(SyntaxFactory.ParseMemberDeclaration(rows[i].Source) is {} syntax)Collect(syntax);
            if(needed.Count>0)rows[i]=rows[i] with {Source=rows[i].Source+"\n\n"+string.Join("\n\n",needed.Select(n=>parsed[n].ToString()))};
        }
    }
}
