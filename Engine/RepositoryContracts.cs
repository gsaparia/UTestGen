using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

// Bounded patterns for record values crossing an injected repository boundary.
internal static class RepositoryContracts
{
    static IMethodSymbol? Method(Target t,InvocationExpressionSyntax c)=>t.Model.Compilation.GetSemanticModel(c.SyntaxTree).GetSymbolInfo(c).Symbol as IMethodSymbol;
    static ITypeSymbol? Result(IMethodSymbol m)=>m.ReturnType is INamedTypeSymbol {TypeArguments:[var value]} && Async(m.ReturnType)?value:null;
    static string Invoke(IMethodSymbol m)=>"sut."+Id(m.Name)+"("+string.Join(", ",m.Parameters.Select(p=>Id(p.Name)))+")";
    static string Local(IParameterSymbol dependency)=>Id(dependency.Name+"Mock");
    static List<string> Arrange(Target t,IMethodSymbol ctor,IParameterSymbol? option=null,bool enabled=false)
    {
        var lines=new List<string>{"// Arrange"};
        var args=new List<string>();
        foreach(var p in ctor.Parameters)
        {
            if(p.Type.TypeKind==TypeKind.Interface)
            {
                lines.Add("var "+Local(p)+" = new Mock<"+TypeName(p.Type)+">(MockBehavior.Strict);");
                args.Add(Local(p)+".Object");
            }
            else if(option!=null && SymbolEqualityComparer.Default.Equals(p,option))args.Add("new "+TypeName(p.Type)+"("+Literal(enabled)+")");
            else args.Add(p.HasExplicitDefaultValue ? Literal(p.ExplicitDefaultValue) : Make(p.Type).Code);
        }
        // A regression that reaches an unexpected HTTP call must fail locally.
        const string client="new global::System.Net.Http.HttpClient()";
        if(args.Any(a=>a.Contains(client,StringComparison.Ordinal)))
        {
            lines.Add("var transport = new Mock<global::System.Net.Http.HttpMessageHandler>(MockBehavior.Strict);");
            lines.Add("using var httpClient = new global::System.Net.Http.HttpClient(transport.Object, disposeHandler: false);");
            args=args.Select(a=>a.Replace(client,"httpClient",StringComparison.Ordinal)).ToList();
        }
        lines.Add("var sut = new "+TypeName(t.Method.ContainingType)+"("+string.Join(", ",args)+");");
        return lines;
    }
    static IParameterSymbol? Receiver(IMethodSymbol ctor,InvocationExpressionSyntax call)=>call.Expression is MemberAccessExpressionSyntax {Expression:IdentifierNameSyntax id} ?
        ctor.Parameters.FirstOrDefault(p=>p.Name==id.Identifier.ValueText && p.Type.TypeKind==TypeKind.Interface):null;
    static string Stub(IParameterSymbol receiver,IMethodSymbol call,string args,string value)=>
        Local(receiver)+".Setup(x => x."+Id(call.Name)+"("+args+")).ReturnsAsync("+value+");";
    static void Inputs(List<string> lines,IMethodSymbol method,IParameterSymbol? skip=null)
    {
        foreach(var p in method.Parameters.Where(p=>p.Ordinal!=skip?.Ordinal))
            lines.Add(TypeName(p.Type)+" "+Id(p.Name)+" = "+ScenarioInputs.ConstructorValue(p,0).Code+";");
    }

    internal static IEnumerable<(string Scenario,string Body)> Read(Target t,IMethodSymbol? ctor,Profile profile)
    {
        if(ctor==null || profile.Framework!="xUnit" || profile.Mock!="Moq" || Result(t.Method)==null ||
            t.Syntax is not MethodDeclarationSyntax {Body:{} body})return [];
        var plans=new List<(string,string)>();
        // A missing constructible fixture in one recognizer leaves other supported paths available.
        foreach(var rule in new Func<Target,IMethodSymbol,BlockSyntax,IEnumerable<(string,string)>>[]{NormalizedRecord,EnumGuards,CommandProjection})
            try {plans.AddRange(rule(t,ctor,body));} catch(Review) {}
        return plans;
    }
    static IEnumerable<(string,string)> NormalizedRecord(Target t,IMethodSymbol ctor,BlockSyntax body)
    {
        if(t.Method.Parameters is not [{Type:INamedTypeSymbol {IsRecord:true}} input] ||
           body.Statements.LastOrDefault() is not ReturnStatementSyntax {Expression:InvocationExpressionSyntax call} ||
           Receiver(ctor,call) is not {} dep || Method(t,call) is not {} store ||
           call.ArgumentList.Arguments is not [{Expression:WithExpressionSyntax copy}] || copy.Expression.ToString()!=input.Name)yield break;
        var fields=new List<(string Name,string Raw,string Expected,string Default)>();
        foreach(var assignment in copy.Initializer.Expressions.OfType<AssignmentExpressionSyntax>())
        {
            var local=body.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(d=>d.Declaration.Variables).FirstOrDefault(v=>v.Identifier.ValueText==assignment.Right.ToString());
            if(local?.Initializer?.Value is not ConditionalExpressionSyntax cond || cond.Condition is not InvocationExpressionSyntax guard ||
               Method(t,guard)?.ToDisplayString().Contains("string.IsNullOrWhiteSpace(")!=true || guard.ArgumentList.Arguments is not [{Expression:MemberAccessExpressionSyntax prop}] ||
               prop.Expression.ToString()!=input.Name || prop.Name.ToString()!=assignment.Left.ToString() ||
               t.Model.GetConstantValue(cond.WhenTrue) is not {HasValue:true} fallback)yield break;
            ExpressionSyntax cursor=cond.WhenFalse;
            var ops=new Stack<string>();
            while(cursor is InvocationExpressionSyntax op && op.Expression is MemberAccessExpressionSyntax member &&
                Method(t,op) is {ContainingType.SpecialType:SpecialType.System_String,Parameters.Length:0,Name:"Trim" or "ToUpperInvariant" or "ToLowerInvariant"} transform)
            { ops.Push(transform.Name);cursor=member.Expression; }
            if(cursor.ToString()!=prop.ToString() || ops.Count==0)yield break;
            var text=fallback.Value is string defaultText ? defaultText : "Sample Item";
            var contains=body.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(c=>c.Expression is MemberAccessExpressionSyntax {Name.Identifier.ValueText:"Contains"} && c.ArgumentList.Arguments.ToString()==assignment.Right.ToString());
            if(contains?.Expression is MemberAccessExpressionSyntax values && t.Model.GetSymbolInfo(values.Expression).Symbol is IFieldSymbol field &&
               field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax declaration)
                text=declaration.Initializer?.Value.DescendantNodes().OfType<LiteralExpressionSyntax>().Select(l=>l.Token.Value).OfType<string>().LastOrDefault()??text;
            string raw="  "+(ops.Contains("ToLowerInvariant")?text.ToUpperInvariant():ops.Contains("ToUpperInvariant")?text.ToLowerInvariant():text)+"  ",expected=raw;
            foreach(var op in ops)expected=op switch {"Trim"=>expected.Trim(),"ToUpperInvariant"=>expected.ToUpperInvariant(),_=>expected.ToLowerInvariant()};
            fields.Add((prop.Name.ToString(),Literal(raw),Literal(expected),Literal(fallback.Value)));
        }
        if(fields.Count==0)yield break;
        foreach(bool empty in new[]{false,true})
        {
            var lines=Arrange(t,ctor);
            lines.Add("var "+Id(input.Name)+" = "+Make(input.Type).Code+" with { "+string.Join(", ",fields.Select(f=>f.Name+" = "+(empty?"\"  \"":f.Raw)))+" };");
            lines.Add("var expectedRequest = "+Id(input.Name)+" with { "+string.Join(", ",fields.Select(f=>f.Name+" = "+(empty?f.Default:f.Expected)))+" };");
            lines.Add("var expectedResult = "+Make(Result(store)!).Code+";");
            lines.Add(Stub(dep,store,"expectedRequest","expectedResult"));
            lines.Add("\n// Act\nvar actual = await "+Invoke(t.Method)+";");
            lines.Add("\n// Assert\nAssert.Same(expectedResult, actual);\n"+Local(dep)+".Verify(x => x."+Id(store.Name)+"(expectedRequest), Times.Once());");
            yield return (empty?"Whitespace_UsesDefaults":"PaddedInput_ForwardsNormalizedRequest",string.Join("\n",lines));
        }
    }

    static IEnumerable<(string,string)> EnumGuards(Target t,IMethodSymbol ctor,BlockSyntax body)
    {
        foreach(var guard in body.Statements.OfType<IfStatementSyntax>())
        {
            if(guard.Condition is not BinaryExpressionSyntax condition || !condition.IsKind(SyntaxKind.EqualsExpression) ||
               condition.Left is not MemberAccessExpressionSyntax prop || condition.Right is not MemberAccessExpressionSyntax enumValue ||
               t.Model.GetSymbolInfo(enumValue).Symbol is not IFieldSymbol {ContainingType.TypeKind:TypeKind.Enum} state ||
               t.Model.GetSymbolInfo(prop).Symbol is not IPropertySymbol {ContainingType.IsRecord:true,SetMethod:{} } property)continue;
            bool returnsNull=guard.Statement is ReturnStatementSyntax {Expression:LiteralExpressionSyntax literal} && literal.IsKind(SyntaxKind.NullLiteralExpression);
            var raised=guard.Statement is ThrowStatementSyntax {Expression:InvocationExpressionSyntax fail}?Method(t,fail)?.ReturnType:null;
            if(!returnsNull && raised==null)continue;
            var local=body.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(d=>d.Declaration.Variables).FirstOrDefault(v=>v.Identifier.ValueText==prop.Expression.ToString());
            var read=local?.Initializer?.Value.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault();
            if(read==null || Method(t,read) is not {} lookup)continue;
            var source=read;
            if(Receiver(ctor,read)==null && SymbolEqualityComparer.Default.Equals(lookup.ContainingType,t.Method.ContainingType))
            {
                if(lookup.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax {ExpressionBody:{} helper})continue;
                source=helper.Expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(c=>Receiver(ctor,c)!=null)??read;
            }
            if(Receiver(ctor,source) is not {} dep || Method(t,source) is not {} fetch || Result(fetch) is not {} record || TypeName(record)!=TypeName(property.ContainingType))continue;
            var lines=Arrange(t,ctor);
            Inputs(lines,t.Method);
            lines.Add("var stored = "+Make(record).Code+" with { "+Id(property.Name)+" = "+TypeName(state.ContainingType)+"."+Id(state.Name)+" };");
            var args=source.ArgumentList.Arguments.Select(a=>a.Expression.ToString()).ToArray();
            if(source!=read)
            {
                var binding=lookup.Parameters.Zip(read.ArgumentList.Arguments).ToDictionary(pair=>pair.First.Name,pair=>pair.Second.Expression.ToString());
                args=args.Select(a=>binding.GetValueOrDefault(a,a)).ToArray();
            }
            if(args.Any(a=>!t.Method.Parameters.Any(p=>p.Name==a)))continue;
            var match=string.Join(", ",args);
            lines.Add(Stub(dep,fetch,match,"stored"));
            lines.Add(returnsNull ? "\n// Act\nvar actual = await "+Invoke(t.Method)+";\n\n// Assert\nAssert.Null(actual);" :
                "\n// Act\nFunc<Task> act = async () => { await "+Invoke(t.Method)+"; };\n\n// Assert\nawait Assert.ThrowsAsync<"+TypeName(raised!)+">(act);");
            lines.Add(Local(dep)+".Verify(x => x."+Id(fetch.Name)+"("+match+"), Times.Once());");
            if(lines.Any(l=>l.StartsWith("var transport =")))lines.Add("transport.VerifyNoOtherCalls();");
            lines.Add(Local(dep)+".VerifyNoOtherCalls();");
            yield return (property.Name+state.Name+(returnsNull?"_ReturnsNull":"_RejectsRequest"),string.Join("\n",lines));
        }
    }

    internal sealed record CreatedEndpoint(string Constructor,string Action,string Request,string Principal,string Claim,string Route,string RouteKey,string EntityKey);
    static IEnumerable<(string,string)> CommandProjection(Target t,IMethodSymbol ctor,BlockSyntax body) => CommandProjection(t,ctor,body,null);
    internal static IEnumerable<(string,string)> CommandProjection(Target t,IMethodSymbol ctor,BlockSyntax body,CreatedEndpoint? endpoint)
    {
        foreach(var create in body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            if(t.Model.GetSymbolInfo(create).Symbol is not IMethodSymbol {ContainingType.IsRecord:true} command || create.Parent is not EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax variable} ||
               create.ArgumentList==null)continue;
            var write=body.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(c=>c.ArgumentList.Arguments.Any(a=>a.Expression.ToString()==variable.Identifier.ValueText) && Receiver(ctor,c)!=null);
            if(write==null || Receiver(ctor,write) is not {} dep || Method(t,write) is not {} save || Result(save)?.SpecialType!=SpecialType.System_Int32)continue;
            if(body.Statements.LastOrDefault() is not ReturnStatementSyntax {Expression:AwaitExpressionSyntax {Expression:InvocationExpressionSyntax reload}} ||
               Method(t,reload)?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax {ExpressionBody:{} helper})continue;
            var fetchCall=helper.Expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(c=>Receiver(ctor,c)!=null);
            if(fetchCall==null || Receiver(ctor,fetchCall) is not {} readDep || Method(t,fetchCall) is not {} fetch || Result(fetch) is not {} result || TypeName(result)!=TypeName(Result(t.Method)!))continue;
            foreach(var arg in create.ArgumentList.Arguments)
            {
                if(arg.Expression is not ConditionalExpressionSyntax {WhenFalse:InvocationExpressionSyntax op} ||
                    Method(t,op) is not {ContainingType.SpecialType:SpecialType.System_String,Name:"ToUpperInvariant" or "ToLowerInvariant"} convert ||
                    op.Expression is not MemberAccessExpressionSyntax {Expression:InvocationExpressionSyntax trim} ||
                    Method(t,trim)?.Name!="Trim" || trim.Expression is not MemberAccessExpressionSyntax {Expression:MemberAccessExpressionSyntax prop} ||
                    t.Model.GetSymbolInfo(prop.Expression).Symbol is not IParameterSymbol {Type:INamedTypeSymbol {IsRecord:true} inputType} input)continue;
                var modes=body.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(d=>d.Declaration.Variables)
                    .Select(v=>v.Initializer?.Value).OfType<BinaryExpressionSyntax>().Select(b=>b.Left).OfType<ConditionalAccessExpressionSyntax>()
                    .Where(a=>a.WhenNotNull is MemberBindingExpressionSyntax).ToList();
                var mode=modes.FirstOrDefault(a=>ctor.Parameters.Any(p=>p.Name==a.Expression.ToString() && p.Type is INamedTypeSymbol n &&
                    n.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters is [{Type.SpecialType:SpecialType.System_Boolean} flag] &&
                    flag.Name.Equals(((MemberBindingExpressionSyntax)a.WhenNotNull).Name.ToString(),StringComparison.OrdinalIgnoreCase))));
                var option=ctor.Parameters.FirstOrDefault(p=>p.Name==mode?.Expression.ToString());
                foreach(var enabled in option==null?new[]{false}:new[]{false,true})
                {
                var lines=Arrange(t,ctor,option,enabled);
                Inputs(lines,t.Method,input);
                var recordCtor=inputType.InstanceConstructors.FirstOrDefault(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.All(p=>p.HasExplicitDefaultValue));
                if(recordCtor==null)continue;
                var values=new List<string>{prop.Name+" = \"  MiXeD  \""};
                var seeds=new Dictionary<string,object?>();
                foreach(var parameter in recordCtor.Parameters)seeds[input.Name+"."+parameter.Name]=parameter.ExplicitDefaultValue;
                seeds[prop.ToString()]="  MiXeD  ";
                if(mode!=null)seeds[mode.ToString()]=enabled;
                foreach(var parameter in recordCtor.Parameters)
                {
                    if(parameter.Type is INamedTypeSymbol {TypeArguments:[var element]} && element.ToDisplayString()=="System.Guid")
                    {
                        var key=Guid.Parse("49da1477-a599-47fb-9f38-a27c98b1d418");
                        seeds[input.Name+"."+parameter.Name]=key;
                        values.Add(Id(parameter.Name)+" = new global::System.Guid("+Literal(key.ToString())+")");
                    }
                }
                // Populate nullable strings that feed mandatory trimmed locals, leaving optional branches at their declared defaults.
                foreach(var access in body.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(d=>d.Declaration.Variables).Select(v=>v.Initializer?.Value)
                    .OfType<ConditionalAccessExpressionSyntax>().Where(a=>a.WhenNotNull is InvocationExpressionSyntax {Expression:MemberBindingExpressionSyntax {Name.Identifier.ValueText:"Trim"}}))
                    if(access.Expression is MemberAccessExpressionSyntax member && member.Expression.ToString()==input.Name && member.Name.ToString()!=prop.Name.ToString())
                    {
                        values.Add(member.Name+" = \"  Sample Value  \"");
                        seeds[member.ToString()]="  Sample Value  ";
                    }
                lines.Add("var "+Id(input.Name)+" = new "+TypeName(inputType)+" { "+string.Join(", ",values)+" };");
                var index=write.ArgumentList.Arguments.IndexOf(write.ArgumentList.Arguments.First(a=>a.Expression.ToString()==variable.Identifier.ValueText));
                var observed=Id(command.Parameters[create.ArgumentList.Arguments.IndexOf(arg)].Name);
                var match=string.Join(", ",save.Parameters.Select(p=>p.Ordinal==index?"It.Is<"+TypeName(command.ContainingType)+">(value => value."+observed+" == "+Literal(convert.Name=="ToUpperInvariant"?"MIXED":"mixed")+")":write.ArgumentList.Arguments[p.Ordinal].Expression.ToString()));
                try
                {
                    var oracle=new CommandValues(t,body,seeds);
                    var expectedFields=create.ArgumentList.Arguments.Select(a=>oracle.Code(a.Expression)).ToList();
                    lines.Add("var expectedCommand = new "+TypeName(command.ContainingType)+"("+string.Join(", ",expectedFields)+");");
                    match=string.Join(", ",save.Parameters.Select(p=>p.Ordinal==index?"expectedCommand":write.ArgumentList.Arguments[p.Ordinal].Expression.ToString()));
                }
                catch(Review) { /* The normalized field still has an independently computed expectation. */ }
                lines.Add(Stub(dep,save,match,"37"));
                lines.Add("var expectedResult = "+Make(result).Code+";");
                var bindings=Method(t,reload)!.Parameters.Zip(reload.ArgumentList.Arguments).ToDictionary(pair=>pair.First.Name,pair=>pair.Second.Expression.ToString());
                var idVariable=write.Ancestors().OfType<VariableDeclaratorSyntax>().FirstOrDefault()?.Identifier.ValueText;
                var fromHelper=fetchCall.ArgumentList.Arguments.Select(a=>bindings.GetValueOrDefault(a.Expression.ToString(),"")).ToArray();
                if(idVariable==null || !fromHelper.Contains(idVariable) || fromHelper.Any(a=>a!=idVariable && !t.Method.Parameters.Any(p=>p.Name==a)))continue;
                var fetchArgs=fromHelper.Select(a=>a==idVariable?"37":a);
                var lookup=string.Join(", ",fetchArgs);
                lines.Add(Stub(readDep,fetch,lookup,"expectedResult"));
                if(endpoint==null)lines.Add("\n// Act\nvar actual = await "+Invoke(t.Method)+";\n\n// Assert\nAssert.Same(expectedResult, actual);");
                else
                {
                    lines.Add("var endpoint = "+endpoint.Constructor+";");
                    lines.Add("var identity = new global::System.Security.Claims.ClaimsIdentity(new[] { new global::System.Security.Claims.Claim("+Literal(endpoint.Claim)+", "+endpoint.Principal+".ToString(global::System.Globalization.CultureInfo.InvariantCulture)) }, \"Test\");");
                    lines.Add("endpoint.ControllerContext = new global::Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new global::Microsoft.AspNetCore.Http.DefaultHttpContext { User = new global::System.Security.Claims.ClaimsPrincipal(identity) } };");
                    lines.Add("\n// Act\nvar actual = await endpoint."+endpoint.Action+"("+endpoint.Request+");\n\n// Assert\nvar response = Assert.IsType<global::Microsoft.AspNetCore.Mvc.CreatedAtActionResult>(actual);");
                    lines.Add("Assert.Equal(201, response.StatusCode);\nAssert.Same(expectedResult, response.Value);\nAssert.Equal("+Literal(endpoint.Route)+", response.ActionName);\nAssert.Equal(expectedResult."+endpoint.EntityKey+", response.RouteValues!["+Literal(endpoint.RouteKey)+"]);");
                }
                lines.Add(Local(dep)+".Verify(x => x."+Id(save.Name)+"("+match+"), Times.Once());");
                lines.Add(Local(readDep)+".Verify(x => x."+Id(fetch.Name)+"("+lookup+"), Times.Once());");
                yield return (observed+(mode==null?"":"_"+((MemberBindingExpressionSyntax)mode.WhenNotNull).Name+(enabled?"Enabled":"Disabled"))+"_NormalizesCommandAndReloadsResult",string.Join("\n",lines));
                }
            }
        }
    }
}
