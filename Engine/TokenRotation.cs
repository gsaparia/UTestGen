using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// Handles the read/rotate/issue pattern when its data flow and crypto primitives are visible in source.
// Application types, member names, expiration constants and response fields are read from symbols.
internal static class TokenRotation
{
    static MethodDeclarationSyntax? Declaration(IMethodSymbol? m) =>
        m?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
    static IMethodSymbol? Symbol(Target t,InvocationExpressionSyntax call) =>
        t.Model.Compilation.GetSemanticModel(call.SyntaxTree).GetSymbolInfo(call).Symbol as IMethodSymbol;
    static ITypeSymbol? Result(IMethodSymbol method) =>
        method.ReturnType is INamedTypeSymbol {TypeArguments:[var result]} ? result : null;
    static bool Digest(Target t,ExpressionSyntax expression,string input)
    {
        if(expression is not InvocationExpressionSyntax {ArgumentList.Arguments:[var arg]} call || arg.Expression.ToString()!=input ||
            Declaration(Symbol(t,call)) is not {ExpressionBody.Expression:InvocationExpressionSyntax hex} method)return false;
        var calls=hex.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Select(x=>Symbol(t,x)).ToArray();
        return calls.Length==3 && calls[0]?.ToDisplayString().StartsWith("System.Convert.ToHexString(")==true &&
            calls[1]?.ContainingType.ToDisplayString()=="System.Security.Cryptography.SHA256" && calls[1]?.Name=="HashData" &&
            calls[2]?.Name=="GetBytes" && hex.ToString().Contains("UTF8.GetBytes("+method.ParameterList.Parameters[0].Identifier.ValueText+")",StringComparison.Ordinal);
    }

    internal record Controller(string Type,string Action,string Context,string Header,string Value,string Cookie,string Token);

    public static IReadOnlyList<(string Scenario,string Body)> Read(Target t,IMethodSymbol? ctor,Profile profile,Controller? controller=null)
    {
        if(profile.Mock!="Moq" || profile.Framework!="xUnit" || ctor==null ||
           t.Method.Parameters is not [{Type.SpecialType:SpecialType.System_String} input] ||
           t.Syntax is not MethodDeclarationSyntax {Body:{} body})return [];
        var lengths=ScenarioInputs.Lengths(t,input).Distinct().ToArray();
        if(lengths.Length!=1 || lengths[0]<1)return [];
        var locals=body.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(l=>l.Declaration.Variables).ToArray();
        var rotated=locals.FirstOrDefault(v=>v.Initializer?.Value is AwaitExpressionSyntax {Expression:InvocationExpressionSyntax {ArgumentList.Arguments.Count:4}});
        if(rotated?.Initializer?.Value is not AwaitExpressionSyntax {Expression:InvocationExpressionSyntax rotation} ||
           rotation.Expression is not MemberAccessExpressionSyntax rotAccess || Symbol(t,rotation) is not {} rotate ||
           rotate.ContainingType.TypeKind!=TypeKind.Interface || Result(rotate) is not INamedTypeSymbol userType ||
           rotate.Parameters is not [{Type.SpecialType:SpecialType.System_String},{Type.SpecialType:SpecialType.System_String},
               {Type.SpecialType:SpecialType.System_DateTime},{Type.SpecialType:SpecialType.System_DateTime}])return [];
        var store=ctor.Parameters.FirstOrDefault(p=>p.Name==rotAccess.Expression.ToString());
        if(store==null || !SymbolEqualityComparer.Default.Equals(store.Type,rotate.ContainingType))return [];
        var args=rotation.ArgumentList.Arguments;
        // Require the supported guard and rotation order before deriving any success expectations.
        if(body.Statements is not [IfStatementSyntax initial,LocalDeclarationStatementSyntax,LocalDeclarationStatementSyntax,
               LocalDeclarationStatementSyntax,IfStatementSyntax,ReturnStatementSyntax] ||
           initial.Condition is not BinaryExpressionSyntax {OperatorToken.Text:"||",Left:InvocationExpressionSyntax blank,
               Right:BinaryExpressionSyntax {OperatorToken.Text:"!=",Left:MemberAccessExpressionSyntax length}} ||
           Symbol(t,blank) is not {Name:"IsNullOrWhiteSpace",ContainingType.SpecialType:SpecialType.System_String} ||
           blank.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString()!=input.Name ||
           length.Expression.ToString()!=input.Name || length.Name.Identifier.ValueText!="Length")return [];
        string time=args[2].Expression.ToString();
        if(!locals.Any(v=>v.Identifier.ValueText==time && v.Initializer?.Value is {} clock &&
            t.Model.GetSymbolInfo(clock).Symbol is IPropertySymbol {Name:"UtcNow",ContainingType.SpecialType:SpecialType.System_DateTime}) ||
            args[3].Expression is not InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax {Name.Identifier.ValueText:"AddDays"} add,ArgumentList.Arguments:[var duration]} ||
            add.Expression.ToString()!=time || t.Model.GetConstantValue(duration.Expression) is not {HasValue:true,Value:int days})return [];
        var ret=body.Statements.OfType<ReturnStatementSyntax>().LastOrDefault();
        if(ret?.Expression is not AwaitExpressionSyntax {Expression:InvocationExpressionSyntax {ArgumentList.Arguments:[var subject,var token]} issuer} ||
           subject.Expression.ToString()!=rotated.Identifier.ValueText || !Digest(t,args[0].Expression,input.Name) ||
           !Digest(t,args[1].Expression,token.Expression.ToString()) || Symbol(t,issuer) is not {} issue ||
           Declaration(issue) is not {Body:{} issueBody} || issue.Parameters.Length!=2)return [];
        if(locals.FirstOrDefault(v=>v.Identifier.ValueText==token.Expression.ToString())?.Initializer?.Value is not InvocationExpressionSyntax fresh ||
            Declaration(Symbol(t,fresh))?.ExpressionBody?.Expression is not InvocationExpressionSyntax hex ||
            (Symbol(t,hex)?.Name!="ToHexString" || Symbol(t,hex)?.ContainingType.ToDisplayString()!="System.Convert") ||
            hex.ArgumentList.Arguments is not [{Expression:InvocationExpressionSyntax random}] ||
            Symbol(t,random)?.ContainingType.ToDisplayString()!="System.Security.Cryptography.RandomNumberGenerator" || Symbol(t,random)?.Name!="GetBytes")return [];
        var guard=body.Statements.OfType<IfStatementSyntax>().LastOrDefault();
        if(guard?.Statement is not ThrowStatementSyntax {Expression:InvocationExpressionSyntax errorCall} ||
            !guard.Condition.ToString().Contains(rotated.Identifier.ValueText+" is null",StringComparison.Ordinal))return [];
        var shape=ObjectProjection.Factory(t,errorCall,e=>t.Model.GetConstantValue(e) is {HasValue:true} val ? val.Value : throw new Review("Expected exception argument requires a fixture."));
        if(shape==null)return [];
        var policy=guard.Condition.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault();
        if(policy?.ArgumentList.Arguments is not [{Expression:MemberAccessExpressionSyntax discriminant}] ||
           discriminant.Expression.ToString()!=rotated.Identifier.ValueText || Declaration(Symbol(t,policy))?.ExpressionBody?.Expression is not InvocationExpressionSyntax suffixCall ||
           Symbol(t,suffixCall) is not {Name:"EndsWith",ContainingType.SpecialType:SpecialType.System_String} ||
           suffixCall.ArgumentList.Arguments.FirstOrDefault()?.Expression is not LiteralExpressionSyntax suffixLiteral ||
           suffixLiteral.Token.Value is not string suffix || suffix.Length==0)return [];
        var enabled=guard.Condition.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Select(x=>t.Model.GetSymbolInfo(x).Symbol).OfType<IPropertySymbol>()
            .FirstOrDefault(p=>p.Type.SpecialType==SpecialType.System_Boolean && p.SetMethod?.DeclaredAccessibility==Accessibility.Public);
        if(enabled==null || guard.Condition is not BinaryExpressionSyntax {OperatorToken.Text:"||",Right:ParenthesizedExpressionSyntax {
            Expression:BinaryExpressionSyntax {OperatorToken.Text:"&&", Left:InvocationExpressionSyntax,Right:BinaryExpressionSyntax {OperatorToken.Text:"!=",Right:LiteralExpressionSyntax flag}}}} ||
            flag.Token.Value is not true)return [];
        var read=issueBody.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(x=>
            x.Expression is MemberAccessExpressionSyntax receiver && receiver.Expression.ToString()==store.Name && x.ArgumentList.Arguments.Count==1);
        if(read==null || Symbol(t,read) is not {} load || Result(load) is not INamedTypeSymbol accessType ||
           read.ArgumentList.Arguments[0].Expression is not MemberAccessExpressionSyntax id || id.Expression.ToString()!=issue.Parameters[0].Name)return [];
        var creation=issueBody.Statements.OfType<ReturnStatementSyntax>().LastOrDefault()?.Expression as ObjectCreationExpressionSyntax;
        if(creation==null || t.Model.Compilation.GetSemanticModel(creation.SyntaxTree).GetSymbolInfo(creation).Symbol is not IMethodSymbol response ||
            !response.ContainingType.IsRecord || creation.ArgumentList?.Arguments.Count!=response.Parameters.Length)return [];
        var accessVar=read.Ancestors().OfType<VariableDeclaratorSyntax>().FirstOrDefault()?.Identifier.ValueText;
        var props=new List<(string Name,string Expression)>();
        string? refresh=null,issued=null;
        for(int i=0;i<response.Parameters.Length;i++)
        {
            var expr=creation.ArgumentList.Arguments[i].Expression;
            string prop=Id(response.Parameters[i].Name);
            if(!response.ContainingType.GetMembers(response.Parameters[i].Name).OfType<IPropertySymbol>().Any())return [];
            if(expr.ToString()==issue.Parameters[1].Name)refresh=prop;
            else if(expr is InvocationExpressionSyntax write && Symbol(t,write) is {Name:"WriteToken"} writer && writer.ContainingType.ToDisplayString()=="System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler")issued=prop;
            else if(expr is MemberAccessExpressionSyntax member && member.Expression.ToString()==issue.Parameters[0].Name)
                props.Add((prop,"account."+member.Name));
            else if(expr is MemberAccessExpressionSyntax access && access.Expression.ToString()==accessVar)
                props.Add((prop,"access."+access.Name));
            else if(t.Model.Compilation.GetSemanticModel(expr.SyntaxTree).GetConstantValue(expr) is {HasValue:true} constant)
                props.Add((prop,Literal(constant.Value)));
            else return [];
        }
        if(refresh==null || issued==null)return [];
        var keySettings=ctor.Parameters.Select(p=>p.Type).OfType<INamedTypeSymbol>().Where(IsOptions)
            .Select(p=>p.TypeArguments[0]).OfType<INamedTypeSymbol>()
            .SelectMany(settings=>settings.GetMembers().OfType<IMethodSymbol>().SelectMany(m=>
                Declaration(m)?.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Where(x=>Symbol(t,x)?.Name=="GetBytes" && x.ArgumentList.Arguments.Count==1)
                    .Select(x=>t.Model.Compilation.GetSemanticModel(x.SyntaxTree).GetSymbolInfo(x.ArgumentList.Arguments[0].Expression).Symbol)
                    .OfType<IPropertySymbol>().Where(p=>p.SetMethod?.DeclaredAccessibility==Accessibility.Public) ?? []))
            .FirstOrDefault();
        if(keySettings?.Type.SpecialType!=SpecialType.System_String || !userType.InstanceConstructors.Any(c=>c.Parameters.Length==0 && c.DeclaredAccessibility==Accessibility.Public))return [];
        string data=Make(accessType).Code;
        var scenarios=new List<(string,string)>();
        foreach(var (label,missing,restricted,allowed) in new[]{("MissingSession",true,false,false),("RestrictedAccountDisabled",false,true,false),("EligibleAccount",false,false,false),("RestrictedAccountEnabled",false,true,true)})
        {
            var lines=new List<string>{"// Arrange","var storeMock = new Mock<"+TypeName(store.Type)+">();",
                "var oldToken = new string('a', "+lengths[0]+");"};
            bool success=!missing && (!restricted || allowed);
            if(!missing)
            {
                var values=new List<string>();
                foreach(var p in userType.GetMembers().OfType<IPropertySymbol>().Where(p=>p.SetMethod?.DeclaredAccessibility==Accessibility.Public))
                {
                    var n=Id(p.Name);
                    if(n==id.Name.ToString() && p.Type.SpecialType==SpecialType.System_Int32)values.Add(n+" = 17");
                    if(p.Type.SpecialType==SpecialType.System_String && (n==discriminant.Name.ToString() || props.Any(k=>k.Expression=="account."+n)))
                        values.Add(n+" = "+Literal(n==discriminant.Name.ToString() ? restricted?"fixture"+suffix:"fixture@example.invalid" : p.Name+" fixture"));
                }
                lines.Add("var account = new "+TypeName(userType)+" { "+string.Join(", ",values)+" };");
            }
            var any="It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()";
            var rotationCall="x => x."+Id(rotate.Name)+"("+any+")";
            if(success)lines.AddRange(["string storedOld = \"\", storedNew = \"\";","DateTime started = default, expires = default;"]);
            lines.Add("storeMock.Setup("+rotationCall+")"+(success?
                ".Callback<string, string, DateTime, DateTime>((oldHash, newHash, start, end) => { storedOld = oldHash; storedNew = newHash; started = start; expires = end; })":"")+
                ".ReturnsAsync("+(missing?"("+TypeName(userType)+"?)null":"account")+");");
            if(success)lines.AddRange(["var access = "+data+";","storeMock.Setup(x => x."+Id(load.Name)+"(account."+id.Name+")).ReturnsAsync(access);"]);
            var dependencies=new List<string>();
            foreach(var parameter in ctor.Parameters)
            {
                if(parameter.Name==store.Name){dependencies.Add("storeMock.Object");continue;}
                if(parameter.Type is INamedTypeSymbol options && IsOptions(options))
                {
                    var settings=options.TypeArguments[0];
                    string init=SymbolEqualityComparer.Default.Equals(settings,keySettings!.ContainingType)?Id(keySettings!.Name)+" = new string('k', 64)":
                        SymbolEqualityComparer.Default.Equals(settings,enabled.ContainingType)?Id(enabled.Name)+" = "+Literal(allowed):"";
                    dependencies.Add("global::Microsoft.Extensions.Options.Options.Create(new "+TypeName(settings)+" { "+init+" })");
                }
                else if(parameter.Type.TypeKind==TypeKind.Interface)dependencies.Add("Mock.Of<"+TypeName(parameter.Type)+">()");
                else return [];
            }
            lines.Add("var sut = new "+TypeName(t.Method.ContainingType)+"("+string.Join(", ",dependencies)+");");
            string invoke="sut."+Id(t.Method.Name)+"(oldToken)";
            if(controller!=null)
            {
                if(!success)continue;
                lines.Add("var endpoint = new "+controller.Type+"(sut) { ControllerContext = "+controller.Context+" };");
                lines.Add("endpoint.Request.Headers["+Literal(controller.Header)+"] = "+Literal(controller.Value)+";");
                lines.Add("endpoint.Request.Headers.Cookie = "+Literal(controller.Cookie+"=")+" + oldToken;");
                invoke="endpoint."+controller.Action+"()";
            }
            lines.AddRange(["","// Act",success?(controller==null?"var actual = await "+invoke+";":"var actual = (await "+invoke+").Value!;"):"Func<Task> act = async () => { await "+invoke+"; };","","// Assert"]);
            if(success)
            {
                if(controller!=null)lines.Add("Assert.Contains("+Literal(controller.Cookie+"=")+" + actual."+Id(controller.Token)+", endpoint.Response.Headers.SetCookie.ToString());");
                string hash="global::System.Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(";
                lines.AddRange(["Assert.False(string.IsNullOrWhiteSpace(actual."+issued+"));","Assert.False(string.IsNullOrWhiteSpace(actual."+refresh+"));",
                    "Assert.NotEqual(oldToken, actual."+refresh+");","Assert.Equal("+hash+"oldToken))), storedOld);",
                    "Assert.Equal("+hash+"actual."+refresh+"))), storedNew);","Assert.Equal(TimeSpan.FromDays("+days+"), expires - started);"]);
                lines.AddRange(props.Select(p=>"Assert.Equal("+p.Expression+", actual."+p.Name+");"));
                lines.Add("storeMock.Verify(x => x."+Id(load.Name)+"(account."+id.Name+"), Times.Once());");
            }
            else
            {
                lines.Add("var exception = await Assert.ThrowsAsync<"+TypeName(shape.Type)+">(act);");
                lines.AddRange(shape.Properties.Select(kv=>"Assert.Equal("+Literal(kv.Value)+", exception."+Id(kv.Key)+");"));
                lines.Add("storeMock.Verify(x => x."+Id(load.Name)+"(It.IsAny<"+TypeName(load.Parameters[0].Type)+">()), Times.Never());");
            }
            lines.Add("storeMock.Verify("+rotationCall+", Times.Once());");
            scenarios.Add((label+(success?"_IssuesResponse":"_Throws"+shape.Type.Name),string.Join("\n",lines)));
        }
        return scenarios;
    }
    static bool IsOptions(INamedTypeSymbol type)=>type.OriginalDefinition.ToDisplayString()=="Microsoft.Extensions.Options.IOptions<TOptions>";
}
