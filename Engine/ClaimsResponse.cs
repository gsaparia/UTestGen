using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class ClaimsResponse
{
    internal static IEnumerable<(string Scenario,string Body)> Read(Target t,IMethodSymbol? ctor,Profile profile)
    {
        if(profile.Framework!="xUnit" || ctor?.Parameters.Length!=0 || t.Method.Parameters.Length!=0 ||
           t.Syntax is not MethodDeclarationSyntax declaration)yield break;
        var body=declaration.ExpressionBody?.Expression ?? (declaration.Body?.Statements is [ReturnStatementSyntax ret]?ret.Expression:null);
        if(body is not InvocationExpressionSyntax {ArgumentList.Arguments:[{Expression:AnonymousObjectCreationExpressionSyntax payload}]} ok ||
           t.Model.GetSymbolInfo(ok).Symbol is not IMethodSymbol {Name:"Ok",ContainingType.Name:"ControllerBase"} ||
           payload.Initializers.Count!=2)yield break;
        bool Property(ExpressionSyntax e,string type,string name)=>t.Model.GetSymbolInfo(e).Symbol is IPropertySymbol p && p.Name==name && p.ContainingType.ToDisplayString()==type;
        bool Linq(InvocationExpressionSyntax call,string name)=>t.Model.GetSymbolInfo(call).Symbol is IMethodSymbol m && m.ContainingType.ToDisplayString()=="System.Linq.Enumerable" && m.Name==name;
        string? nameField=null,claimField=null,claimType=null;
        foreach(var field in payload.Initializers)
        {
            if(field.NameEquals==null)yield break;
            if(field.Expression is ConditionalAccessExpressionSyntax {Expression:MemberAccessExpressionSyntax identity,WhenNotNull:MemberBindingExpressionSyntax name} &&
               Property(identity.Expression,"Microsoft.AspNetCore.Mvc.ControllerBase","User") &&
               Property(identity,"System.Security.Claims.ClaimsPrincipal","Identity") && Property(name,"System.Security.Principal.IIdentity","Name"))
                nameField=field.NameEquals.Name.Identifier.ValueText;
            if(field.Expression is InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax {Expression:InvocationExpressionSyntax select}} terminal && Linq(terminal,"ToArray") &&
               Linq(select,"Select") && select.ArgumentList.Arguments is [{Expression:SimpleLambdaExpressionSyntax {Body:MemberAccessExpressionSyntax value}}] &&
               Property(value,"System.Security.Claims.Claim","Value") && t.Model.GetSymbolInfo(value.Expression).Symbol is IParameterSymbol element &&
               element.DeclaringSyntaxReferences.Any(r=>select.ArgumentList.Span.Contains(r.Span)) &&
               select.Expression is MemberAccessExpressionSyntax {Expression:InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax find,ArgumentList.Arguments:[var key]} lookup} &&
               Property(find.Expression,"Microsoft.AspNetCore.Mvc.ControllerBase","User") &&
               t.Model.GetSymbolInfo(lookup).Symbol is IMethodSymbol {Name:"FindAll",ContainingType.Name:"ClaimsPrincipal"} && t.Model.GetConstantValue(key.Expression).Value is string kind)
            {claimType=kind;claimField=field.NameEquals.Name.Identifier.ValueText;}
        }
        if(nameField==null || claimField==null || claimType==null || claimType==System.Security.Claims.ClaimTypes.Name)yield break;
        const string claims="global::System.Security.Claims.";
        foreach(bool authenticated in new[]{true,false})
        {
            string principal=authenticated?"new "+claims+"ClaimsPrincipal(new "+claims+"ClaimsIdentity(new[] { new "+claims+"Claim("+claims+"ClaimTypes.Name, \"ada\"), new "+claims+"Claim("+Literal(claimType)+", \"Editor\"), new "+claims+"Claim("+Literal(claimType+"/unrelated")+", \"Other\"), new "+claims+"Claim("+Literal(claimType)+", \"Reader\") }, \"Test\"))":"new "+claims+"ClaimsPrincipal()";
            string arrange="// Arrange\nvar user = "+principal+";\nvar sut = new "+TypeName(t.Method.ContainingType)+" { ControllerContext = new global::Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new global::Microsoft.AspNetCore.Http.DefaultHttpContext { User = user } } };";
            string json="\n\n// Assert\nvar body = global::System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<global::Microsoft.AspNetCore.Mvc.OkObjectResult>(actual).Value);\n";
            string values="body.GetProperty("+Literal(claimField)+").EnumerateArray()";
            yield return(authenticated?"IdentityWithClaims_ReturnsOnlyMatchingValues":"NoIdentity_ReturnsNullNameAndEmptyValues",arrange+"\n\n// Act\nvar actual = sut."+Id(t.Method.Name)+"();"+json+
                (authenticated?"Assert.Equal(\"ada\", body.GetProperty("+Literal(nameField)+").GetString());\nAssert.Equal(new[] { \"Editor\", \"Reader\" }, global::System.Linq.Enumerable.Select("+values+", item => item.GetString()));":
                "Assert.Equal(global::System.Text.Json.JsonValueKind.Null, body.GetProperty("+Literal(nameField)+").ValueKind);\nAssert.Empty("+values+");"));
        }
    }
}
