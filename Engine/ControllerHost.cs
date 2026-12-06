using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

internal static class ControllerHost
{
    internal static string? Body(Target target,Profile profile,CancellationToken token)
    {
        var calls=target.Syntax.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        if(!calls.Any(c=>target.Model.GetSymbolInfo(c,token).Symbol is IMethodSymbol {Name:"MapControllers",ContainingType.Name:"ControllerEndpointRouteBuilderExtensions"}))return null;
        foreach(var tree in target.Model.Compilation.SyntaxTrees)
        {
            var model=target.Model.Compilation.GetSemanticModel(tree);
            foreach(var declaration in tree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if(model.GetDeclaredSymbol(declaration,token) is not INamedTypeSymbol {DeclaredAccessibility:Accessibility.Public,IsAbstract:false,Arity:0} type ||
                    !type.Name.EndsWith("Controller",StringComparison.Ordinal) || type.ContainingType!=null)continue;
                var actions=type.GetMembers().OfType<IMethodSymbol>().Where(m=>m.DeclaredAccessibility==Accessibility.Public && m.GetAttributes().Any(a=>
                    a.AttributeClass?.BaseType?.ToDisplayString()=="Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute")).ToList();
                if(actions.Count==0)continue;
                var settings=calls.Where(c=>modelFor(c) is {Name:"GetConnectionString",ContainingType.Name:"ConfigurationExtensions"} &&
                    c.ArgumentList.Arguments is [var arg] && target.Model.GetConstantValue(arg.Expression,token).Value is string)
                    .Select(c=>(string)target.Model.GetConstantValue(c.ArgumentList.Arguments[0].Expression,token).Value!).Distinct();
                var configure=string.Join("\n",settings.Select(s=>"    builder.UseSetting("+Literal("ConnectionStrings:"+s)+", \"Server=unused.invalid;Database=Fixture;Integrated Security=true;Connect Timeout=1\");"));
                var anchor=TypeName(type);
                return "// Arrange\nusing var factory = new global::Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<"+anchor+">();\n"+
                    (configure.Length==0?"":"using var configured = factory.WithWebHostBuilder(builder => {\n"+configure+"\n});\n")+
                    "\n// Act\nvar routes = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Microsoft.AspNetCore.Routing.EndpointDataSource>("+
                    (configure.Length==0?"factory":"configured")+".Services).Endpoints;\nvar actions = global::System.Linq.Enumerable.Select(routes, endpoint => endpoint.Metadata.GetMetadata<global::Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>());\n\n// Assert\n"+
                    string.Join("\n",actions.DistinctBy(a=>a.Name).Select(a=>{
                        var predicate="action => action?.ControllerTypeInfo.AsType() == typeof("+anchor+") && action.MethodInfo.Name == "+Literal(a.Name);
                        return profile.Framework=="xUnit" && profile.Assertions!="Shouldly" && profile.Assertions!="FluentAssertions"
                            ?"Assert.Contains(actions, "+predicate+");":Generator.PropertyEqual(profile,"true","global::System.Linq.Enumerable.Any(actions, "+predicate+")");
                    }));
            }
        }
        return null;
        IMethodSymbol? modelFor(InvocationExpressionSyntax c)=>target.Model.GetSymbolInfo(c,token).Symbol as IMethodSymbol;
    }
}
