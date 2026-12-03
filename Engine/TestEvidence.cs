using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;
// Match simple straight-line tests by their target call, concrete inputs, setups and asserted result.
internal static class TestEvidence
{
    public static string Fingerprint(string method, IEnumerable<string> args, IEnumerable<string> setups, string result) => method + "|" + string.Join(",", args) + "|" + string.Join(";", setups.Order()) + "|" + result;
    public static HashSet<string> Read(BaseMethodDeclarationSyntax test, SemanticModel model)
    {
        var evidence = new HashSet<string>();
        if (test.DescendantNodes().Any(n => n is IfStatementSyntax or SwitchStatementSyntax or AssignmentExpressionSyntax or ForStatementSyntax or ForEachStatementSyntax))
            return evidence;
        var locals = test.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(v => v.Initializer != null).GroupBy(v => v.Identifier.ValueText).ToDictionary(g => g.Key, g => g.First().Initializer!.Value);
        ExpressionSyntax Resolve(ExpressionSyntax e, int depth = 0) => depth >= 12 ? e : e switch
        {
            IdentifierNameSyntax id when locals.TryGetValue(id.Identifier.ValueText, out var v) => Resolve(v, depth + 1),
            AwaitExpressionSyntax a => Resolve(a.Expression, depth + 1),
            ParenthesizedExpressionSyntax p => Resolve(p.Expression, depth + 1),
            _ => e
        };
        string? Input(ExpressionSyntax expr)
        {
            var e = Resolve(expr);
            var c = model.GetConstantValue(e);
            if (c.HasValue)
                return Fixtures.Literal(c.Value);
            if (e is BaseObjectCreationExpressionSyntax creation && creation.Initializer == null && model.GetTypeInfo(e).Type is { } type)
            {
                var args = creation.ArgumentList?.Arguments.Select(a => model.GetConstantValue(Resolve(a.Expression))).ToArray() ?? [];
                if (args.All(a => a.HasValue))
                    return "new " + Fixtures.TypeName(type) + "(" + string.Join(", ", args.Select(a => Fixtures.Literal(a.Value))) + ")";
            }

            return null;
        }

        var setups = new List<string>();
        foreach (var call in test.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax setup || setup.Name.Identifier.ValueText is not ("Returns" or "ReturnsAsync"))
                continue;
            var nested = setup.Expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Select(n => (Node: n, Method: model.GetSymbolInfo(n).Symbol as IMethodSymbol)).FirstOrDefault(x => x.Method != null && Fixtures.Mockable(x.Method.ContainingType));
            if (nested.Method == null || call.ArgumentList.Arguments.Count != 1 || Input(call.ArgumentList.Arguments[0].Expression)is not { } value)
                return evidence;
            setups.Add(Index.Key(nested.Method) + "=" + value);
        }

        foreach (var assert in test.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (assert.Expression is not MemberAccessExpressionSyntax member)
                continue;
            var args = assert.ArgumentList.Arguments;
            string? expected = null;
            ExpressionSyntax? actual = null;
            switch (member.Name.Identifier.ValueText)
            {
                case "BeTrue":
                case "BeFalse":
                case "Be":
                    if (member.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax should } && should.Name.Identifier.ValueText == "Should")
                    {
                        actual = should.Expression;
                        expected = member.Name.Identifier.ValueText switch
                        {
                            "BeTrue" => "true",
                            "BeFalse" => "false",
                            _ => args.Count == 1 ? Input(args[0].Expression) : null
                        };
                    }

                    break;
                case "ShouldBe" when args.Count == 1:
                    actual = member.Expression;
                    expected = Input(args[0].Expression);
                    break;
                case "Equal" or "AreEqual" when args.Count == 2:
                    actual = args[1].Expression;
                    expected = Input(args[0].Expression);
                    break;
            }

            if (actual == null || expected == null || Resolve(actual)is not InvocationExpressionSyntax invocation || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target)
                continue;
            var inputs = invocation.ArgumentList.Arguments.Select(a => Input(a.Expression)).ToArray();
            if (inputs.All(s => s != null))
                evidence.Add(Fingerprint(Index.Key(target), inputs!, setups, expected));
        }

        return evidence;
    }
}
