using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

internal static class HostHeaders
{
    internal static Dictionary<string,string> Find(SyntaxNode root,SemanticModel model)
    {
        var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var calls=root.ChildNodes().OfType<GlobalStatementSyntax>().Select(g=>g.Statement)
            .OfType<ExpressionStatementSyntax>().Select(s=>s.Expression).OfType<InvocationExpressionSyntax>().ToArray();
        if(!calls.Any(c=>(model.GetSymbolInfo(c).Symbol as IMethodSymbol)?.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Builder.DefaultFilesExtensions"))return headers;
        foreach(var call in calls.Where(c=>(model.GetSymbolInfo(c).Symbol as IMethodSymbol)?.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Builder.UseExtensions"))
        {
            if(call.ArgumentList.Arguments.FirstOrDefault()?.Expression is not ParenthesizedLambdaExpressionSyntax {Body:BlockSyntax block})continue;
            foreach(var assignment in block.Statements.OfType<ExpressionStatementSyntax>().Select(s=>s.Expression).OfType<AssignmentExpressionSyntax>())
            {
                var receiver=assignment.Left switch {ElementAccessExpressionSyntax ix=>ix.Expression,MemberAccessExpressionSyntax access=>access.Expression,_=>null};
                if(receiver==null || model.GetTypeInfo(receiver).Type?.ToDisplayString()!="Microsoft.AspNetCore.Http.IHeaderDictionary" ||
                   model.GetConstantValue(assignment.Right).Value is not string value)continue;
                var key=assignment.Left switch {ElementAccessExpressionSyntax {ArgumentList.Arguments:[var argument]}=>model.GetConstantValue(argument.Expression).Value as string,
                    MemberAccessExpressionSyntax {Name.Identifier.ValueText:"XContentTypeOptions"}=>"X-Content-Type-Options",_=>null};
                if(key!=null)headers[key]=value;
            }
        }
        return headers;
    }
    internal static string Body(Target target,Profile profile)
    {
        var lines=Find(target.Syntax,target.Model).Select(kv=>Generator.PropertyEqual(profile,Literal(kv.Value),"global::System.Linq.Enumerable.Single(response.Headers.GetValues("+Literal(kv.Key)+"))"));
        return "// Arrange\nvar entry = global::System.Reflection.Assembly.Load("+Literal(target.Project.AssemblyName)+").EntryPoint!.DeclaringType!;\n"+
            "var hostType = typeof(global::Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<>).MakeGenericType(entry);\nusing var host = (IDisposable)Activator.CreateInstance(hostType)!;\n"+
            "using var client = (global::System.Net.Http.HttpClient)hostType.GetMethod(\"CreateClient\", Type.EmptyTypes)!.Invoke(host, null)!;\n\n// Act\nusing var response = await client.GetAsync(\"/\");\n\n// Assert\n"+string.Join("\n",lines);
    }
}
