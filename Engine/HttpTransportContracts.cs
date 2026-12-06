using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class HttpTransportContracts
{
    // A request-construction method delegates to a sender that explicitly rejects non-success status.
    internal static IEnumerable<(string Scenario,string Body)> Read(Target t,IMethodSymbol? ctor,Profile profile)
    {
        if(profile.Framework!="xUnit" || profile.Mock!="Moq" || ctor==null || t.Syntax is not MethodDeclarationSyntax {Body:{} body} ||
           !ctor.Parameters.Any(p=>p.Type.ToDisplayString()=="System.Net.Http.HttpClient") ||
           body.Statements.LastOrDefault() is not ReturnStatementSyntax {Expression:AwaitExpressionSyntax {Expression:InvocationExpressionSyntax dispatch}} ||
           t.Model.GetSymbolInfo(dispatch).Symbol is not IMethodSymbol sender ||
           sender.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax send ||
           !t.Model.Compilation.ContainsSyntaxTree(send.SyntaxTree))yield break;
        var model=t.Model.Compilation.GetSemanticModel(send.SyntaxTree);
        var guard=send.DescendantNodes().OfType<IfStatementSyntax>().FirstOrDefault(i=>i.Condition is PrefixUnaryExpressionSyntax {OperatorToken.Text:"!",Operand:MemberAccessExpressionSyntax ok} &&
            model.GetSymbolInfo(ok).Symbol is IPropertySymbol {Name:"IsSuccessStatusCode",ContainingType.Name:"HttpResponseMessage"});
        if(guard?.Statement is not ThrowStatementSyntax {Expression:{} exception} || model.GetTypeInfo(exception).Type is not {} failure)yield break;
        var request=body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().FirstOrDefault(o=>t.Model.GetTypeInfo(o).Type?.ToDisplayString()=="System.Net.Http.HttpRequestMessage");
        if(request?.ArgumentList?.Arguments is not [var verb,var uri] || t.Model.GetSymbolInfo(verb.Expression).Symbol is not IPropertySymbol {ContainingType.Name:"HttpMethod"} method)yield break;
        string path;
        IParameterSymbol? pathParameter=null;
        if(t.Model.GetConstantValue(uri.Expression).Value is string literal)path=literal;
        else if(uri.Expression is BinaryExpressionSyntax {OperatorToken.Text:"+",Left:var prefix,Right:InvocationExpressionSyntax escaped} &&
            t.Model.GetConstantValue(prefix).Value is string start &&
            t.Model.GetSymbolInfo(escaped).Symbol is IMethodSymbol {Name:"EscapeDataString",ContainingType.Name:"Uri"} &&
            escaped.ArgumentList.Arguments is [var segment] && t.Model.GetSymbolInfo(segment.Expression).Symbol is IParameterSymbol p)
        {path=start+"item%2F2%20a";pathParameter=p;}
        else yield break;
        if(!Uri.TryCreate(new Uri("https://gateway.example.test/"),path,out var target))yield break;
        var lines=new List<string>{"// Arrange","var transport = new Mock<global::System.Net.Http.HttpMessageHandler>(MockBehavior.Strict);",
            "var requests = new global::System.Collections.Generic.List<(string Method, string Uri, string Body, string? Authorization)>();",
            "global::Moq.Protected.ProtectedExtension.Protected(transport).Setup<Task<global::System.Net.Http.HttpResponseMessage>>(\"SendAsync\", global::Moq.Protected.ItExpr.IsAny<global::System.Net.Http.HttpRequestMessage>(), global::Moq.Protected.ItExpr.IsAny<global::System.Threading.CancellationToken>())",
            "    .Returns(async (global::System.Net.Http.HttpRequestMessage message, global::System.Threading.CancellationToken ct) => { requests.Add((message.Method.Method, message.RequestUri!.AbsoluteUri, message.Content == null ? string.Empty : await message.Content.ReadAsStringAsync(ct), message.Headers.Authorization?.ToString())); return new global::System.Net.Http.HttpResponseMessage(global::System.Net.HttpStatusCode.BadGateway); });",
            "using var client = new global::System.Net.Http.HttpClient(transport.Object, disposeHandler: false) { BaseAddress = new Uri(\"https://gateway.example.test/\") };"};
        var args=new List<string>();
        foreach(var dependency in ctor.Parameters)
        {
            if(dependency.Type.ToDisplayString()=="System.Net.Http.HttpClient"){args.Add("client");continue;}
            if(dependency.Type is not INamedTypeSymbol settings || !settings.InstanceConstructors.Any(c=>c.Parameters.IsEmpty && c.DeclaredAccessibility==Accessibility.Public))yield break;
            var fields=settings.GetMembers().OfType<IPropertySymbol>().Where(p=>!p.IsStatic && p.SetMethod?.DeclaredAccessibility==Accessibility.Public && p.Type.SpecialType==SpecialType.System_String)
                .Select(p=>Id(p.Name)+" = "+Literal(p.Name.EndsWith("Url",StringComparison.OrdinalIgnoreCase)||p.Name.EndsWith("Uri",StringComparison.OrdinalIgnoreCase)?"https://store.example.test":"fixture-value"));
            args.Add("new "+TypeName(settings)+" { "+string.Join(", ",fields)+" }");
        }
        lines.Add("var sut = new "+TypeName(t.Method.ContainingType)+"("+string.Join(", ",args)+");");
        foreach(var p in t.Method.Parameters)lines.Add(TypeName(p.Type)+" "+Id(p.Name)+" = "+(SymbolEqualityComparer.Default.Equals(p,pathParameter)?Literal("item/2 a"):Make(p.Type).Code)+";");
        lines.AddRange(["","// Act","Func<Task> act = async () => { await sut."+Id(t.Method.Name)+"("+string.Join(", ",t.Method.Parameters.Select(p=>Id(p.Name)))+"); };",
            "","// Assert","await Assert.ThrowsAsync<"+TypeName(failure)+">(act);","var sent = Assert.Single(requests);",
            "Assert.Equal("+Literal(method.Name.ToUpperInvariant())+", sent.Method);","Assert.Equal("+Literal(target.AbsoluteUri)+", sent.Uri);"]);
        var authorization=send.DescendantNodes().OfType<AssignmentExpressionSyntax>().FirstOrDefault(a=>
            model.GetSymbolInfo(a.Left).Symbol is IPropertySymbol {Name:"Authorization",ContainingType.Name:"HttpRequestHeaders"});
        if(authorization?.Right is ObjectCreationExpressionSyntax {ArgumentList.Arguments:[var scheme,var credential]} &&
            model.GetConstantValue(scheme.Expression).Value is string schemeName && credential.Expression is MemberAccessExpressionSyntax property &&
            ctor.Parameters.Any(p=>p.Name==property.Expression.ToString()) && model.GetSymbolInfo(property).Symbol is IPropertySymbol {Type.SpecialType:SpecialType.System_String})
            lines.Add("Assert.Equal("+Literal(schemeName+" fixture-value")+", sent.Authorization);");
        var form=request.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().FirstOrDefault(o=>t.Model.GetTypeInfo(o).Type?.ToDisplayString()=="System.Net.Http.FormUrlEncodedContent");
        if(form!=null)
        {
            lines.Add("var fields = sent.Body.Split('&');");
            foreach(var entry in form.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                if(entry.Left is ImplicitElementAccessSyntax {ArgumentList.Arguments:[var key]} && t.Model.GetConstantValue(key.Expression).Value is string name && t.Model.GetConstantValue(entry.Right).Value is string value)
                    lines.Add("Assert.Contains("+Literal(System.Net.WebUtility.UrlEncode(name)+"="+System.Net.WebUtility.UrlEncode(value))+", fields);");
        }
        yield return ("GatewayRejectsRequest_SendsExpected"+method.Name+"AndThrows",string.Join("\n",lines));
    }
}
