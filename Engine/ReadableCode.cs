using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Microsoft.CodeAnalysis.Text;

namespace UTestGen.Engine;

internal static class ReadableCode
{
    public static string Available(string preferred, ISet<string> used)
    {
        var name = preferred;
        for (int occurrence = 2; !used.Add(name); occurrence++)
            name = preferred + occurrence;
        return name;
    }

    public static string Dependency(IParameterSymbol p)
    {
        var name = p.Type.Name;
        if (p.Type.TypeKind == TypeKind.Interface && name.Length > 1 && name[0]=='I' && char.IsUpper(name[1]))
            name = name[1..];
        return "_" + (name.Length == 0 ? p.Name : name);
    }

    public static string RenameAssertion(string assertion,string actual,string act)
    {
        if (actual=="actual" && act=="act") return assertion;
        var statement=SyntaxFactory.ParseStatement(assertion);
        var names=statement.DescendantNodes().OfType<IdentifierNameSyntax>().Where(n=>n.Identifier.ValueText is "actual" or "act");
        return statement.ReplaceNodes(names,(n,_)=>SyntaxFactory.IdentifierName(n.Identifier.ValueText=="actual"?actual:act).WithTriviaFrom(n)).ToFullString();
    }

    public static async Task<string> Format(string code, Project context, List<Scenario> rows, bool missingOnly, CancellationToken ct)
    {
        // A separate document has no implicit global usings from the user's test project.
        var project = context.Solution.AddProject("UTestGen.Preview", "UTestGen.Preview", LanguageNames.CSharp)
            .WithParseOptions(context.ParseOptions ?? CSharpParseOptions.Default)
            .WithMetadataReferences(context.MetadataReferences)
            .AddProjectReferences(context.ProjectReferences)
            .AddProjectReference(new ProjectReference(context.Id));
        var doc=project.AddDocument("Preview.cs",SourceText.From(code));
        doc=await ImportAdder.AddImportsAsync(doc,cancellationToken:ct);
        var root=(await doc.GetSyntaxRootAsync(ct))!;
        var qualified=root.DescendantNodes().OfType<NameSyntax>().Where(n=>n.ToString().StartsWith("global::",StringComparison.Ordinal)).ToList();
        root=root.ReplaceNodes(qualified,(_,n)=>n.WithAdditionalAnnotations(Simplifier.Annotation));
        doc=await Simplifier.ReduceAsync(doc.WithSyntaxRoot(root),cancellationToken:ct);
        doc=await Formatter.FormatAsync(doc,cancellationToken:ct);
        root=(await doc.GetSyntaxRootAsync(ct))!;
        var methods=root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m=>m.Parent is ClassDeclarationSyntax {Parent:NamespaceDeclarationSyntax}).ToLookup(m=>m.Identifier.ValueText);
        var exclude=new List<MethodDeclarationSyntax>();
        for(int i=0;i<rows.Count;i++)
        {
            var row=rows[i];
            var syntax=methods[row.Name].Single();
            var source=syntax.ToString().Replace("\r\n","\n").Replace("\n        ","\n");
            rows[i]=row with {Source=source};
            if(missingOnly && row.Status=="Existing")exclude.Add(syntax);
        }
        if(exclude.Count>0)root=root.RemoveNodes(exclude,SyntaxRemoveOptions.KeepNoTrivia)!;
        return root.ToFullString();
    }
}
