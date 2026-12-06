using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class ForwardedContracts
{
    // Lift a repository-backed service example through a pure concrete-service delegate.
    // Retain its independent result, collaborator setups and interaction assertions.
    internal static IEnumerable<(string Scenario,string Body)> Read(Target outer, IMethodSymbol constructor,
        IParameterSymbol service, InvocationExpressionSyntax call, Target inner, IMethodSymbol serviceConstructor,Profile profile)
    {
        if (outer.Syntax is not MethodDeclarationSyntax method || outer.Method.IsStatic ||
            TypeName(outer.Method.ReturnType)!=TypeName(inner.Method.ReturnType) ||
            constructor.Parameters.Any(p=>p.RefKind!=RefKind.None))yield break;
        var returned=method.ExpressionBody?.Expression ??
            (method.Body?.Statements is [ReturnStatementSyntax statement] ? statement.Expression : null);
        if(returned is AwaitExpressionSyntax awaited)returned=awaited.Expression;
        if(returned?.Span!=call.Span || outer.Method.Parameters.Length!=inner.Method.Parameters.Length ||
            call.ArgumentList.Arguments.Count!=outer.Method.Parameters.Length)yield break;
        for(int i=0;i<call.ArgumentList.Arguments.Count;i++)
        {
            var argument=call.ArgumentList.Arguments[i];
            if(argument.NameColon!=null || outer.Model.GetSymbolInfo(argument.Expression).Symbol is not IParameterSymbol p ||
                !SymbolEqualityComparer.Default.Equals(p,outer.Method.Parameters[i]) ||
                TypeName(p.Type)!=TypeName(inner.Method.Parameters[i].Type))yield break;
        }
        foreach(var plan in RepositoryContracts.Read(inner,serviceConstructor,profile))
        {
            var body=(BlockSyntax)SyntaxFactory.ParseStatement("{\n"+plan.Body+"\n}");
            var creation=body.Statements.OfType<LocalDeclarationStatementSyntax>().SingleOrDefault(s=>
                s.Declaration.Variables is [{Identifier.ValueText:"sut",Initializer.Value:ObjectCreationExpressionSyntax}]);
            var invokes=body.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(i=>
                i.Expression is MemberAccessExpressionSyntax {Expression:IdentifierNameSyntax {Identifier.ValueText:"sut"}} member &&
                member.Name.Identifier.ValueText==inner.Method.Name).ToArray();
            if(creation==null || invokes.Length!=1)continue;
            var used=body.DescendantNodes().OfType<VariableDeclaratorSyntax>().Select(v=>v.Identifier.ValueText).ToHashSet();
            var facade=ReadableCode.Available("endpoint",used);
            var args=constructor.Parameters.Select(p=>p.Name==service.Name?"sut":p.HasExplicitDefaultValue?Literal(p.ExplicitDefaultValue):ServiceFixture.MakeDependency(p.Type,profile).Code);
            var construct=SyntaxFactory.ParseStatement("var "+facade+" = new "+TypeName(constructor.ContainingType)+"("+string.Join(", ",args)+");\n");
            int insert=body.Statements.IndexOf(creation)+1;
            var original=invokes[0].Expression;
            body=body.ReplaceNode(original,SyntaxFactory.ParseExpression(facade+"."+Id(outer.Method.Name)).WithTriviaFrom(original));
            body=body.WithStatements(body.Statements.Insert(insert,construct));
            yield return ("Delegates_"+plan.Scenario,string.Concat(body.Statements.Select(s=>s.ToFullString())).Trim());
        }
    }
}
