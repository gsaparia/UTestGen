using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;

internal static class ConstructorProjection
{
    public static IEnumerable<(IPropertySymbol Property,IParameterSymbol Parameter)> Bindings(Target target)
    {
        var m=target.Method;
        if(m.MethodKind!=MethodKind.Constructor)yield break;
        foreach(var property in m.ContainingType.GetMembers().OfType<IPropertySymbol>())
        {
            if(property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility!=Accessibility.Public)continue;
            var decl=property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
            IParameterSymbol? input=null;
            if(decl is ParameterSyntax)
                input=m.Parameters.FirstOrDefault(p=>p.Name==property.Name);
            if(decl is PropertyDeclarationSyntax prop && prop.AccessorList?.Accessors.All(a=>a.Body==null && a.ExpressionBody==null)==true)
            {
                if(target.Syntax is TypeDeclarationSyntax && prop.Initializer?.Value is IdentifierNameSyntax id)
                    input=target.Model.Compilation.GetSemanticModel(id.SyntaxTree).GetSymbolInfo(id).Symbol as IParameterSymbol;
                if(target.Syntax is ConstructorDeclarationSyntax constructor)
                {
                    var writes=constructor.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                        .Where(a=>SymbolEqualityComparer.Default.Equals(target.Model.GetSymbolInfo(a.Left).Symbol,property)).ToArray();
                    if(writes is [var assignment] && assignment.OperatorToken.Text=="=" && assignment.Right is IdentifierNameSyntax symbol &&
                        (assignment.Parent?.Parent==constructor.Body || assignment.Parent==constructor.ExpressionBody))
                        input=target.Model.GetSymbolInfo(symbol).Symbol as IParameterSymbol;
                }
            }
            if(input!=null && m.Parameters.Any(p=>SymbolEqualityComparer.Default.Equals(p,input)))yield return(property,input);
        }
    }
}
