using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class ControllerContracts
{
    static async Task<Target?> Source(IMethodSymbol method, Project project, CancellationToken ct)
    {
        var symbol = await SymbolFinder.FindSourceDefinitionAsync(method, project.Solution, ct) as IMethodSymbol ?? method;
        if (symbol.DeclaringSyntaxReferences.FirstOrDefault() is not {} reference) return null;
        var syntax = await reference.GetSyntaxAsync(ct);
        var document = project.Solution.GetDocument(syntax.SyntaxTree);
        if (document == null || await document.GetSemanticModelAsync(ct) is not {} model) return null;
        return new(symbol, syntax, model, document.Project);
    }

    static string Construct(IMethodSymbol ctor, Profile profile, Func<IParameterSymbol,string?> substitute) =>
        "new " + TypeName(ctor.ContainingType) + "(" + string.Join(", ",ctor.Parameters.Select(p => substitute(p) ??
            (p.HasExplicitDefaultValue ? Literal(p.ExplicitDefaultValue) : ServiceFixture.MakeDependency(p.Type,profile).Code))) + ")";

    internal static async Task<List<(string Scenario,string Body)>> Read(Target t, Profile profile, CancellationToken ct)
    {
        var plans = new List<(string,string)>();
        if (profile.Mock != "Moq" || profile.Framework != "xUnit" || t.Syntax is not MethodDeclarationSyntax method) return plans;
        var ctor=t.Method.ContainingType.InstanceConstructors.FirstOrDefault(c=>c.DeclaredAccessibility==Accessibility.Public);
        if(ctor==null)return plans;
        foreach(var call in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if(t.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol symbol)continue;
            if(symbol.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Mvc.ControllerBase" && symbol.Name=="Ok" &&
                call.ArgumentList.Arguments is [{Expression:AnonymousObjectCreationExpressionSyntax {Initializers:[var field]}}] &&
                field.Expression is ConditionalExpressionSyntax {Condition:MemberAccessExpressionSyntax condition} conditional &&
                field.NameEquals!=null && t.Model.GetConstantValue(conditional.WhenTrue) is {HasValue:true, Value:string yes} &&
                t.Model.GetConstantValue(conditional.WhenFalse) is {HasValue:true,Value:string no} &&
                ctor.Parameters.FirstOrDefault(p=>p.Name==condition.Expression.ToString())?.Type is INamedTypeSymbol config &&
                config.IsRecord && config.InstanceConstructors.Any(c=>c.Parameters is [{Type.SpecialType:SpecialType.System_Boolean} p] && p.Name==condition.Name.Identifier.ValueText) &&
                t.Method.Parameters.IsEmpty)
            {
                foreach(bool enabled in new[]{false,true})
                {
                    string sut=Construct(ctor,profile,p=>SymbolEqualityComparer.Default.Equals(config,p.Type)?"new "+TypeName(config)+"("+Literal(enabled)+")":null);
                    plans.Add((condition.Name.Identifier.ValueText+(enabled?"True":"False")+"_ReturnsExpectedBody",
                        "// Arrange\nvar sut = "+sut+";\n\n// Act\nvar actual = sut."+Id(t.Method.Name)+"();\n\n// Assert\n"+
                        "var response = Assert.IsType<global::Microsoft.AspNetCore.Mvc.OkObjectResult>(actual);\nAssert.Equal(200, response.StatusCode);\n"+
                        "Assert.Equal("+Literal(enabled?yes:no)+", global::System.Text.Json.JsonSerializer.SerializeToElement(response.Value).GetProperty("+Literal(field.NameEquals.Name.Identifier.ValueText)+").GetString());"));
                }
            }
            if(call.Expression is not MemberAccessExpressionSyntax access ||
               ctor.Parameters.FirstOrDefault(p=>p.Name==access.Expression.ToString() && p.Type.TypeKind==TypeKind.Class) is not {} service)continue;
            var implementation=await Source(symbol,t.Project,ct);
            if(implementation==null)continue;
            var serviceCtor=implementation.Method.ContainingType.InstanceConstructors.FirstOrDefault(c=>c.DeclaredAccessibility==Accessibility.Public);
            if(serviceCtor==null)continue;
            plans.AddRange(ForwardedContracts.Read(t,ctor,service,call,implementation,serviceCtor,profile));
            if(method.Body?.Statements.LastOrDefault() is ReturnStatementSyntax {Expression:InvocationExpressionSyntax created} &&
                t.Model.GetSymbolInfo(created).Symbol is IMethodSymbol {Name:"CreatedAtAction",ContainingType.Name:"ControllerBase"} &&
                created.ArgumentList.Arguments is [var action,{Expression:AnonymousObjectCreationExpressionSyntax {Initializers:[var route]}},var payload] &&
                t.Model.GetConstantValue(action.Expression).Value is string actionName &&
                call.Parent?.Parent is EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax assigned} && assigned.Identifier.ValueText==payload.Expression.ToString() &&
                route.Expression is MemberAccessExpressionSyntax routeValue && routeValue.Expression.ToString()==payload.Expression.ToString() &&
                implementation.Syntax.DescendantNodes().OfType<ReturnStatementSyntax>().LastOrDefault()?.Expression is InvocationExpressionSyntax boundary &&
                implementation.Model.GetSymbolInfo(boundary).Symbol is IMethodSymbol leaf && leaf.ContainingType.TypeKind==TypeKind.Interface &&
                leaf.ReturnType is INamedTypeSymbol {TypeArguments:[INamedTypeSymbol resultType]} && !resultType.IsAbstract &&
                resultType.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.IsEmpty) &&
                resultType.GetMembers(routeValue.Name.Identifier.ValueText).OfType<IPropertySymbol>().Any(p=>p.Type.SpecialType==SpecialType.System_Int32 && p.SetMethod?.DeclaredAccessibility==Accessibility.Public) &&
                t.Method.Parameters is [{Type:INamedTypeSymbol {IsRecord:true}} input])
            {
                string make=Make(input.Type).Code;
                var optional=input.Type.GetMembers().OfType<IPropertySymbol>().Where(p=>p.Type.SpecialType==SpecialType.System_String &&
                    p.NullableAnnotation==NullableAnnotation.Annotated && p.SetMethod?.DeclaredAccessibility==Accessibility.Public).Select(p=>Id(p.Name)+" = null").ToArray();
                if(optional.Length>0)make+=" with { "+string.Join(", ",optional)+" }";
                var leafArgs=string.Join(", ",leaf.Parameters.Select(p=>"It.IsAny<"+TypeName(p.Type)+">()"));
                string owner=Construct(serviceCtor,profile,p=>TypeName(p.Type)==TypeName(leaf.ContainingType)?"repository.Object":null);
                string subject=Construct(ctor,profile,p=>p.Name==service.Name?"service":TypeName(p.Type)==TypeName(leaf.ContainingType)?"repository.Object":null);
                string key=route.NameEquals?.Name.Identifier.ValueText??routeValue.Name.Identifier.ValueText;
                plans.Add(("SavedEntity_ReturnsCreatedBodyAndRoute",
                    "// Arrange\nvar repository = new Mock<"+TypeName(leaf.ContainingType)+">(MockBehavior.Strict);\nvar expected = new "+TypeName(resultType)+" { "+routeValue.Name+" = 37 };\n"+
                    "repository.Setup(x => x."+Id(leaf.Name)+"("+leafArgs+")).ReturnsAsync(expected);\nvar service = "+owner+";\nvar sut = "+subject+";\nvar "+Id(input.Name)+" = "+make+";\n\n"+
                    "// Act\nvar actual = await sut."+Id(t.Method.Name)+"("+Id(input.Name)+");\n\n// Assert\nvar response = Assert.IsType<global::Microsoft.AspNetCore.Mvc.CreatedAtActionResult>(actual);\n"+
                    "Assert.Equal(201, response.StatusCode);\nAssert.Equal("+Literal(actionName)+", response.ActionName);\nAssert.Equal(37, response.RouteValues!["+Literal(key)+"]);\nAssert.Same(expected, response.Value);\nrepository.Verify(x => x."+Id(leaf.Name)+"("+leafArgs+"), Times.Once());"));
            }
            if(method.Body?.Statements.LastOrDefault() is ReturnStatementSyntax {Expression:InvocationExpressionSyntax result} &&
                t.Model.GetSymbolInfo(result).Symbol is IMethodSymbol {Name:"CreatedAtAction",ContainingType.Name:"ControllerBase"} &&
                result.ArgumentList.Arguments is [var actionArg,{Expression:AnonymousObjectCreationExpressionSyntax {Initializers:[var routeField]}},var bodyArg] &&
                t.Model.GetConstantValue(actionArg.Expression).Value is string routeName &&
                call.Parent?.Parent is EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax received} && received.Identifier.ValueText==bodyArg.Expression.ToString() &&
                routeField.Expression is MemberAccessExpressionSyntax property && property.Expression.ToString()==bodyArg.Expression.ToString() &&
                implementation.Syntax is MethodDeclarationSyntax {Body:{} serviceBody} && implementation.Method.Parameters is [var principal,var requestInput] &&
                call.ArgumentList.Arguments is [var principalArg,var requestArg] && t.Model.GetSymbolInfo(requestArg.Expression).Symbol is IParameterSymbol &&
                t.Model.GetSymbolInfo(principalArg.Expression).Symbol is IPropertySymbol principalProperty &&
                principalProperty.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax principalDeclaration &&
                principalDeclaration.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(i=>i.Expression is MemberAccessExpressionSyntax {Name.Identifier.ValueText:"FindFirst"})?.ArgumentList.Arguments is [{Expression:LiteralExpressionSyntax {Token.Value:string claim}}])
            {
                var subject=Construct(ctor,profile,p=>p.Name==service.Name?"sut":serviceCtor.Parameters.FirstOrDefault(q=>
                    q.Type.TypeKind==TypeKind.Interface && TypeName(q.Type)==TypeName(p.Type)) is {} dep?Id(dep.Name+"Mock")+".Object":null);
                var endpoint=new RepositoryContracts.CreatedEndpoint(subject,Id(t.Method.Name),Id(requestInput.Name),Id(principal.Name),claim,routeName,
                    routeField.NameEquals?.Name.Identifier.ValueText??property.Name.Identifier.ValueText,property.Name.Identifier.Text);
                plans.AddRange(RepositoryContracts.CommandProjection(implementation,serviceCtor,serviceBody,endpoint).Select(p=>(p.Item1+"_ReturnsCreatedBodyAndRoute",p.Item2)));
            }
            if(t.Method.Parameters.IsEmpty && ctor.Parameters.Length==1 &&
                call.ArgumentList.Arguments is [{Expression:ElementAccessExpressionSyntax cookie}] &&
                t.Model.GetTypeInfo(cookie.Expression).Type?.Name=="IRequestCookieCollection" &&
                t.Model.GetConstantValue(cookie.ArgumentList.Arguments.Single().Expression).Value is string cookieKey &&
                method.Body?.Statements.FirstOrDefault() is ExpressionStatementSyntax {Expression:InvocationExpressionSyntax guard} &&
                t.Model.GetSymbolInfo(guard).Symbol is IMethodSymbol guardMethod && await Source(guardMethod,t.Project,ct) is {} guardTarget &&
                guardTarget.Syntax.DescendantNodes().OfType<IfStatementSyntax>().FirstOrDefault() is {Condition:BinaryExpressionSyntax {OperatorToken.Text:"!=",Left:ElementAccessExpressionSyntax header,Right:var required},
                    Statement:ThrowStatementSyntax {Expression:InvocationExpressionSyntax error}} &&
                guardTarget.Model.GetTypeInfo(header.Expression).Type?.Name=="IHeaderDictionary" &&
                guardTarget.Model.GetConstantValue(header.ArgumentList.Arguments.Single().Expression).Value is string headerKey &&
                guardTarget.Model.GetConstantValue(required).Value is string headerValue &&
                guardTarget.Model.GetTypeInfo(error).Type is {} errorType &&
                method.Body.Statements.OfType<ExpressionStatementSyntax>().SelectMany(s=>s.DescendantNodes().OfType<ArgumentSyntax>()).Select(a=>a.Expression).OfType<MemberAccessExpressionSyntax>().FirstOrDefault() is {} tokenMember)
            {
                string context="new global::Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new global::Microsoft.AspNetCore.Http.DefaultHttpContext() }";
                plans.Add(("MissingSessionHeader_RejectsRequest","// Arrange\nvar sut = "+Construct(ctor,profile,_=>null)+";\nsut.ControllerContext = "+context+";\n\n// Act\nFunc<Task> act = async () => { await sut."+Id(t.Method.Name)+"(); };\n\n// Assert\nawait Assert.ThrowsAsync<"+TypeName(errorType)+">(act);"));
                var wrapper = new TokenRotation.Controller(TypeName(t.Method.ContainingType),Id(t.Method.Name),context,headerKey,headerValue,cookieKey,tokenMember.Name.Identifier.ValueText);
                plans.AddRange(TokenRotation.Read(implementation,serviceCtor,profile,wrapper));
            }
        }
        return plans;
    }
}
