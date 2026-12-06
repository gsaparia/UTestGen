using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

internal static class ObservableState
{
    internal static string? Assertion(Target t,Profile profile,string sut,string[] args)
    {
        if(t.Method.IsStatic || !t.Method.ReturnsVoid || t.Syntax is not MethodDeclarationSyntax decl)return null;
        ExpressionSyntax? expression=decl.ExpressionBody?.Expression ??
            (decl.Body?.Statements is [ExpressionStatementSyntax statement]?statement.Expression:null);
        if(expression==null)return null;
        ExpressionSyntax? member=null,input=null;
        bool collection=false;
        if(expression is AssignmentExpressionSyntax {OperatorToken.Text:"="} assign)
        {member=assign.Left;input=assign.Right;}
        else if(expression is InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax access,ArgumentList.Arguments:[var arg]} call &&
            t.Model.GetSymbolInfo(call).Symbol is IMethodSymbol add && add.Name=="Add" &&
            add.ContainingType.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.List<T>" or "System.Collections.Generic.HashSet<T>")
        {member=access.Expression;input=arg.Expression;collection=true;}
        if(member==null || input==null || t.Model.GetSymbolInfo(input).Symbol is not IParameterSymbol p ||
            member is not IdentifierNameSyntax && member is not MemberAccessExpressionSyntax {Expression:ThisExpressionSyntax} ||
            t.Model.GetSymbolInfo(member).Symbol is not IPropertySymbol {GetMethod.DeclaredAccessibility:Accessibility.Public,IsStatic:false} property ||
            !property.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is PropertyDeclarationSyntax {AccessorList:{} list} && list.Accessors.All(a=>a.Body==null && a.ExpressionBody==null)))return null;
        var read=sut+"."+Id(property.Name);
        return collection?Generator.PropertyEqual(profile,"true",read+".Contains("+args[p.Ordinal]+")"):Generator.PropertyEqual(profile,args[p.Ordinal],read);
    }
}
