using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class FrameworkContracts
{
    // Encoding is the observable contract when a settings method constructs a symmetric key.
    // The settings class, signing property and method name are all taken from Roslyn.
    internal static IEnumerable<(string Scenario,string Body)> Read(Target target, Profile profile) =>
        EndpointAuthorization(target,profile).Concat(SigningKey(target,profile)).Concat(AuthorizationPolicy(target,profile)).Concat(TimeWindow(target,profile));

    static IEnumerable<(string Scenario,string Body)> EndpointAuthorization(Target target, Profile profile)
    {
        var method = target.Method;
        if (profile.Framework != "xUnit" || method.MethodKind != MethodKind.Ordinary ||
            method.DeclaredAccessibility != Accessibility.Public || method.IsGenericMethod ||
            method.Parameters.Any(p => p.RefKind != RefKind.None) || method.ContainingType.IsGenericType)
            yield break;

        const string authorization = "Microsoft.AspNetCore.Authorization.AuthorizeAttribute";
        const string anonymous = "Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute";
        var attributes = method.GetAttributes().Concat(method.ContainingType.GetAttributes()).ToArray();
        if (!method.GetAttributes().Any(a => a.AttributeClass?.BaseType?.ToDisplayString() ==
                "Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute") ||
            attributes.Any(a => a.AttributeClass?.ToDisplayString() == anonymous))
            yield break;

        var policies = attributes.Where(a => a.AttributeClass?.ToDisplayString() == authorization)
            .Select(a => a.NamedArguments.FirstOrDefault(p => p.Key == "Policy").Value.Value as string ??
                a.ConstructorArguments.FirstOrDefault().Value as string)
            .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToArray();
        if (policies.Length == 0) yield break;
        var types = string.Join(", ",method.Parameters.Select(p => "typeof(" +
            TypeName(p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)) + ")"));
        var checks = policies.Select(policy => "Assert.Contains(attributes, item => item is global::" +
            authorization + " auth && auth.Policy == " + Literal(policy) + ");");
        yield return ("EndpointRequiresDeclaredPolicy",
            "// Arrange\nvar controller = typeof(" + TypeName(method.ContainingType) +
            ");\nvar signature = new Type[] { " + types + " };\n\n// Act\nvar endpoint = controller.GetMethod(" +
            Literal(method.MetadataName) + ", signature)!;\nvar attributes = global::System.Linq.Enumerable.Concat(" +
            "controller.GetCustomAttributes(true), endpoint.GetCustomAttributes(true));\n\n// Assert\n" +
            "Assert.DoesNotContain(attributes, item => item is global::Microsoft.AspNetCore.Authorization.IAllowAnonymous);\n" +
            string.Join("\n",checks));
    }

    static IEnumerable<(string Scenario,string Body)> SigningKey(Target target, Profile profile)
    {
        if(profile.Framework!="xUnit" || target.Method.Parameters.Length!=0 || target.Method.IsStatic ||
            target.Syntax is not MethodDeclarationSyntax {ExpressionBody.Expression:BaseObjectCreationExpressionSyntax create} ||
            target.Method.ReturnType.ToDisplayString()!="Microsoft.IdentityModel.Tokens.SymmetricSecurityKey" ||
            create.ArgumentList?.Arguments is not [{Expression:InvocationExpressionSyntax bytes}] ||
            bytes.Expression is not MemberAccessExpressionSyntax access ||
            target.Model.GetSymbolInfo(access.Expression).Symbol is not IPropertySymbol {Name:"UTF8",ContainingType.Name:"Encoding"} ||
            target.Model.GetSymbolInfo(bytes).Symbol is not IMethodSymbol {Name:"GetBytes",ContainingType.Name:"Encoding"} ||
            bytes.ArgumentList.Arguments is not [var input] || target.Model.GetSymbolInfo(input.Expression).Symbol is not IPropertySymbol
                { IsStatic:false, SetMethod.DeclaredAccessibility:Accessibility.Public,Type.SpecialType:SpecialType.System_String } property ||
            !target.Method.ContainingType.InstanceConstructors.Any(c=>c.Parameters.IsEmpty && c.DeclaredAccessibility==Accessibility.Public) ||
            target.Method.ContainingType.GetMembers().OfType<IPropertySymbol>().Any(p=>p.IsRequired && p.Name!=property.Name))yield break;
        string targetType=TypeName(target.Method.ContainingType);
        string method=Id(target.Method.Name);
        string setting=Id(property.Name);
        yield return ("ConfiguredText_PreservesUtf8SigningBytes","// Arrange\nconst string material = \"sign-ß-Ω\";\nvar sut = new "+targetType+" { "+setting+" = material };\n\n// Act\nvar key = sut."+method+"();\n\n// Assert\nAssert.Equal(global::System.Text.Encoding.UTF8.GetBytes(material), key.Key);");
        yield return ("EmptyMaterial_RejectsKey","// Arrange\nvar sut = new "+targetType+" { "+setting+" = string.Empty };\n\n// Act\nAction create = () => sut."+method+"();\n\n// Assert\nAssert.Throws<ArgumentException>(create);");
    }
    static IEnumerable<(string Scenario,string Body)> AuthorizationPolicy(Target t,Profile profile)
    {
        if(profile.Framework!="xUnit" || t.Method.ContainingType.BaseType?.ToDisplayString()!="Microsoft.AspNetCore.Authorization.DefaultAuthorizationPolicyProvider" ||
            t.Method.Parameters is not [{Type.SpecialType:SpecialType.System_String} parameter] ||
            t.Syntax is not MethodDeclarationSyntax {ExpressionBody.Expression:BinaryExpressionSyntax {OperatorToken.Text:"??"} fallback} ||
            fallback.Left is not AwaitExpressionSyntax {Expression:InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax {Expression:BaseExpressionSyntax,Name.Identifier.ValueText:"GetPolicyAsync"}}} ||
            fallback.Right.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Select(c=>t.Model.GetSymbolInfo(c).Symbol).OfType<IMethodSymbol>()
                .All(m=>m.Name!="RequireAuthenticatedUser" || m.ContainingType.Name!="AuthorizationPolicyBuilder") ||
            !t.Method.ContainingType.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.Length==1 &&
                c.Parameters[0].Type.ToDisplayString()=="Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Authorization.AuthorizationOptions>"))yield break;
        var requirements=fallback.Right.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Where(c=>c.ArgumentList?.Arguments is [var a] && SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(a.Expression).Symbol,parameter)).ToArray();
        if(requirements.Length!=1 || t.Model.GetTypeInfo(requirements[0]).Type is not INamedTypeSymbol req || !req.IsRecord ||
            !req.AllInterfaces.Any(i=>i.ToDisplayString()=="Microsoft.AspNetCore.Authorization.IAuthorizationRequirement") ||
            t.Model.GetSymbolInfo(requirements[0]).Symbol is not IMethodSymbol {Parameters:[var p]} ||
            !req.GetMembers(p.Name).OfType<IPropertySymbol>().Any(member=>member.GetMethod?.DeclaredAccessibility==Accessibility.Public))yield break;
        const string prefix="global::Microsoft.AspNetCore.Authorization.";
        string init="var options = new "+prefix+"AuthorizationOptions();\n";
        string create="var sut = new "+TypeName(t.Method.ContainingType)+"(global::Microsoft.Extensions.Options.Options.Create(options));";
        string invoke="\n\n// Act\nvar actual = await sut."+Id(t.Method.Name)+"(\"inventory.read\");\n\n// Assert\n";
        yield return ("ConfiguredPolicy_ReturnsRegisteredInstance","// Arrange\n"+init+"var expected = new "+prefix+"AuthorizationPolicyBuilder().RequireRole(\"auditor\").Build();\noptions.AddPolicy(\"inventory.read\", expected);\n"+create+invoke+"Assert.Same(expected, actual);");
        yield return ("UnregisteredPolicy_RequiresIdentityAndPermission","// Arrange\n"+init+create+invoke+
            "Assert.Contains(actual!.Requirements, requirement => requirement is "+prefix+"Infrastructure.DenyAnonymousAuthorizationRequirement);\n"+
            "var named = Assert.Single(global::System.Linq.Enumerable.OfType<"+TypeName(req)+">(actual.Requirements));\nAssert.Equal(\"inventory.read\", named."+Id(p.Name)+");");
    }

    static IEnumerable<(string Scenario,string Body)> TimeWindow(Target t,Profile profile)
    {
        if(profile.Framework!="xUnit" || profile.Mock!="Moq" || !t.Method.Parameters.IsEmpty ||
            t.Syntax is not MethodDeclarationSyntax {ExpressionBody.Expression:InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax receiver,ArgumentList.Arguments:[var arg]} call} ||
            t.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol {Parameters:[{Type.SpecialType:SpecialType.System_DateTime}],ContainingType.TypeKind:TypeKind.Interface} read ||
            t.Method.ReturnType is not INamedTypeSymbol {TypeArguments:[var collection]} task || !Async(task) || Fixtures.Element(collection) is not {} element ||
            arg.Expression is not BinaryExpressionSyntax difference || !difference.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Any(m=>t.Model.GetSymbolInfo(m).Symbol is IPropertySymbol {Name:"UtcNow",ContainingType.SpecialType:SpecialType.System_DateTime}))yield break;
        var ctor=t.Method.ContainingType.InstanceConstructors.FirstOrDefault(c=>c.DeclaredAccessibility==Accessibility.Public &&
            c.Parameters.Any(p=>p.Name==receiver.Expression.ToString() && TypeName(p.Type)==TypeName(read.ContainingType)));
        if(ctor==null)yield break;
        var offsets=new List<string>();
        ExpressionSyntax remaining=difference;
        while(remaining is BinaryExpressionSyntax {OperatorToken.Text:"-"} sub)
        {
            var symbol=t.Model.GetSymbolInfo(sub.Right).Symbol;
            if(symbol is IFieldSymbol {IsStatic:true,DeclaredAccessibility:Accessibility.Public} field && field.Type.ToDisplayString()=="System.TimeSpan")
                offsets.Add(TypeName(field.ContainingType)+"."+Id(field.Name));
            else if(sub.Right is InvocationExpressionSyntax {ArgumentList.Arguments:[var number]} &&
                symbol is IMethodSymbol {IsStatic:true,ContainingType.Name:"TimeSpan"} duration && t.Model.GetConstantValue(number.Expression) is {HasValue:true,Value:{} scalar})
                offsets.Add("global::System.TimeSpan."+Id(duration.Name)+"("+Literal(scalar)+")");
            else yield break;
            remaining=sub.Left;
        }
        if(t.Model.GetSymbolInfo(remaining).Symbol is not IPropertySymbol {Name:"UtcNow",ContainingType.SpecialType:SpecialType.System_DateTime})yield break;
        var args=ctor.Parameters.Select(p=>p.Name==receiver.Expression.ToString()?"repository.Object":ServiceFixture.MakeDependency(p.Type,profile).Code);
        var interval=string.Join(" + ",offsets.AsEnumerable().Reverse());
        string subject="var sut = new "+TypeName(t.Method.ContainingType)+"("+string.Join(", ",args)+");";
        var repository="var repository = new Mock<"+TypeName(read.ContainingType)+">(MockBehavior.Strict);\n";
        var setup="repository.Setup(x => x."+Id(read.Name)+"(It.IsAny<DateTime>())).Callback<DateTime>(value => cutoff = value).ReturnsAsync(expected);\n";
        var expected=Make(collection);
        yield return ("UsesExpectedUtcCutoffAndReturnsStoreResult","// Arrange\n"+repository+TypeName(collection)+" expected = "+expected.Code+";\nDateTime cutoff = default;\n"+setup+subject+
            "\nvar window = "+interval+";\nvar earliest = DateTime.UtcNow - window;\n\n// Act\nvar actual = await sut."+Id(t.Method.Name)+"();\n\n// Assert\nAssert.Same(expected, actual);\nAssert.InRange(cutoff, earliest, DateTime.UtcNow - window);\nrepository.VerifyAll();");
    }
}
