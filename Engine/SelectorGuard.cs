using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// Selector APIs often validate the expression in a helper before reading its body.
internal static class SelectorGuard
{
    internal static (string Scenario,string Body)? Find(Target target,Profile profile,bool modernMSTest)
    {
        var method=target.Method;
        if(method.Parameters is not [var parameter] || parameter.Type is not INamedTypeSymbol expression ||
            expression.OriginalDefinition.ToDisplayString()!="System.Linq.Expressions.Expression<TDelegate>" ||
            target.Syntax is not MethodDeclarationSyntax declaration || Async(method.ReturnType) ||
            !method.IsStatic && !method.ContainingType.InstanceConstructors.Any(c=>c.Parameters.Length==0 && c.DeclaredAccessibility==Accessibility.Public))return null;
        foreach(var call in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if(call.ArgumentList.Arguments is not [var arg] || target.Model.GetSymbolInfo(arg.Expression).Symbol is not IParameterSymbol supplied ||
                supplied.Ordinal!=parameter.Ordinal || call.Ancestors().TakeWhile(n=>n!=declaration).Any(n=>n is
                    AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or IfStatementSyntax or SwitchSectionSyntax or SwitchExpressionArmSyntax or ConditionalExpressionSyntax or
                    ConditionalAccessExpressionSyntax or BinaryExpressionSyntax or TryStatementSyntax or ForEachStatementSyntax or ForStatementSyntax or WhileStatementSyntax) ||
                target.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol {IsStatic:true,Parameters:[var input]} helper ||
                helper.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax {Body.Statements:[ExpressionStatementSyntax {Expression:InvocationExpressionSyntax check},..]} ||
                !target.Model.Compilation.ContainsSyntaxTree(check.SyntaxTree))continue;
            var model=target.Model.Compilation.GetSemanticModel(check.SyntaxTree);
            if(model.GetSymbolInfo(check).Symbol is not IMethodSymbol {Name:"ThrowIfNull",ContainingType.Name:"ArgumentNullException"} guard ||
                guard.ContainingType.ToDisplayString()!="System.ArgumentNullException" ||
                check.ArgumentList.Arguments is not [var item] || model.GetSymbolInfo(item.Expression).Symbol is not IParameterSymbol checkedInput ||
                !SymbolEqualityComparer.Default.Equals(checkedInput.OriginalDefinition,input.OriginalDefinition))continue;
            // Exclude branches, early exits and prior method calls that can validate the input first.
            if(declaration.Body?.Statements.TakeWhile(s=>s.Span.End<=call.SpanStart).Any(s=>s is not LocalDeclarationStatementSyntax ||
                s.DescendantNodes().Any(n=>n is InvocationExpressionSyntax or ThrowExpressionSyntax))==true)continue;
            var type=TypeName(method.ContainingType);
            var name=Id(parameter.Name);
            var receiver=method.IsStatic?type:"sut";
            string assertion=Generator.Throws(profile,"global::System.ArgumentNullException",false,modernMSTest).TrimEnd(';');
            string body="// Arrange\n"+(method.IsStatic?"":"var sut = new "+type+"();\n")+TypeName(parameter.Type)+" "+name+" = null!;\n\n"+
                "// Act\nglobal::System.Action act = () => { "+receiver+"."+Generator.MethodName(method)+"("+name+"); };\n\n"+
                "// Assert\nvar error = "+assertion+";\n"+Generator.PropertyEqual(profile,Literal(item.Expression.ToString()),"error"+(profile.Assertions=="FluentAssertions"?".Which":"")+".ParamName");
            return (TestQuality.Name(profile,method.Name,TestQuality.Pascal(parameter.Name)+"Null","ThrowsArgumentNullException"),body);
        }
        return null;
    }
}
