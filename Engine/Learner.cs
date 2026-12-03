using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;
internal sealed class Learner
{
    readonly Dictionary<(string Category, string Choice), int> votes = [];
    void Vote(string category, string choice)
    {
        var k = (category, choice);
        votes[k] = votes.GetValueOrDefault(k) + 1;
    }

    string Pick(string category, string fallback) => votes.Where(x => x.Key.Category == category).OrderByDescending(x => x.Value).Select(x => x.Key.Choice).FirstOrDefault() ?? fallback;
    static string? Framework(IMethodSymbol m) => m.GetAttributes().Select(a => a.AttributeClass?.ToDisplayString()).Select(n => n switch
    {
        "Xunit.FactAttribute" or "Xunit.TheoryAttribute" => "xUnit",
        "NUnit.Framework.TestAttribute" or "NUnit.Framework.TestCaseAttribute" or "NUnit.Framework.TestCaseSourceAttribute" => "NUnit",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute" or "Microsoft.VisualStudio.TestTools.UnitTesting.DataTestMethodAttribute" => "MSTest",
        _ => null
    }).FirstOrDefault(x => x != null);
    public static bool IsSkipped(IMethodSymbol method) =>
        method.GetAttributes().Concat(method.ContainingType.GetAttributes()).Any(a=>
            a.AttributeClass?.ToDisplayString() is "NUnit.Framework.IgnoreAttribute" or "Microsoft.VisualStudio.TestTools.UnitTesting.IgnoreAttribute" ||
            a.NamedArguments.Any(pair=>pair.Key=="Skip" && pair.Value.Value is string));
    public static bool IsTest(IMethodSymbol m) => Framework(m) != null;
    public void Observe(IMethodSymbol m, TypeDeclarationSyntax cls, BaseMethodDeclarationSyntax md, SemanticModel model)
    {
        Vote("framework", Framework(m)!);
        Vote("name", m.Name.StartsWith("Should", StringComparison.OrdinalIgnoreCase) && m.Name.Contains("When") ? "Should_Result_When_Scenario" : "Method_Scenario_Result");
        Vote("setup", cls.Members.OfType<MethodDeclarationSyntax>().Any(x => x.AttributeLists.ToString().Contains("SetUp") || x.AttributeLists.ToString().Contains("TestInitialize")) ? "SetUp" : cls.Members.OfType<ConstructorDeclarationSyntax>().Any() ? "Constructor" : "Arrange");
        foreach (var expr in md.DescendantNodes().OfType<ExpressionSyntax>().Where(x => x is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
        {
            var ns = model.GetSymbolInfo(expr).Symbol?.ContainingNamespace?.ToDisplayString() ?? "";
            foreach (var lib in new[]
            {
                "FluentAssertions",
                "Shouldly",
                "Moq",
                "NSubstitute",
                "FakeItEasy"
            }

            )
                if (ns.StartsWith(lib, StringComparison.Ordinal))
                    Vote(lib is "FluentAssertions" or "Shouldly" ? "assert" : "mock", lib);
        }
    }

    public Profile Build(string refs)
    {
        if(votes.Count==0 && !new[]{"xunit","nunit.framework","TestFramework"}.Any(x=>refs.Contains(x,StringComparison.OrdinalIgnoreCase)))
            return Profile.Default;
        string Ref(string[] libs, string fallback) => libs.FirstOrDefault(x => refs.Contains(x, StringComparison.OrdinalIgnoreCase)) ?? fallback;
        return new(Pick("framework", refs.Contains("nunit", StringComparison.OrdinalIgnoreCase) ? "NUnit" : refs.Contains("TestFramework") ? "MSTest" : "xUnit"), Pick("mock", Ref(["Moq", "NSubstitute", "FakeItEasy"], "Manual")), Pick("assert", Ref(["FluentAssertions", "Shouldly"], "Native")), Pick("name", "Method_Scenario_Result"), Pick("setup", "Arrange"));
    }
}
