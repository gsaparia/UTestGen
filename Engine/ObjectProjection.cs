using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;

// Observable scalar properties that are assigned directly from primary constructor inputs.
internal sealed record ObjectProjection(ITypeSymbol Type, Dictionary<string, object?> Properties)
{
    public static ObjectProjection? Read(BaseObjectCreationExpressionSyntax creation, SemanticModel model,
        Func<ExpressionSyntax,object?> read)
    {
        if (model.GetSymbolInfo(creation).Symbol is not IMethodSymbol ctor ||
            ctor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not TypeDeclarationSyntax decl ||
            decl.ParameterList==null || creation.Initializer!=null) return null;
        var values=new Dictionary<string,object?>();
        foreach(var arg in creation.ArgumentList?.Arguments ?? default)
        {
            if(model.GetOperation(arg) is not Microsoft.CodeAnalysis.Operations.IArgumentOperation {Parameter:{} p})return null;
            values[p.Name]=read(arg.Expression);
        }
        var props=new Dictionary<string,object?>();
        void Add(string prop,ExpressionSyntax? expr)
        {
            if(expr is IdentifierNameSyntax id && values.TryGetValue(id.Identifier.ValueText,out var v) &&
               (v is null or string or bool or int or long or decimal))props[prop]=v;
        }
        foreach(var prop in decl.Members.OfType<PropertyDeclarationSyntax>())
            if(prop.AccessorList?.Accessors.All(a=>a.Body==null && a.ExpressionBody==null)==true &&
               ctor.ContainingType.GetMembers(prop.Identifier.ValueText).OfType<IPropertySymbol>().Any(p=>p.GetMethod?.DeclaredAccessibility==Accessibility.Public))
                Add(prop.Identifier.ValueText,prop.Initializer?.Value);
        if(ctor.ContainingType.BaseType?.ToDisplayString()=="System.Exception" && decl.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is {} parent &&
            parent.ArgumentList.Arguments.Count==1 && !ctor.ContainingType.GetMembers("Message").Any())
            Add("Message",parent.ArgumentList.Arguments[0].Expression);
        return props.Count==0?null:new(ctor.ContainingType,props);
    }

    public static ObjectProjection? Factory(Target t, InvocationExpressionSyntax call,Func<ExpressionSyntax,object?> read)
    {
        if(t.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol {IsStatic:true} method)return null;
        var list=t.Project.Solution.Projects.Where(p=>p.AssemblyName==method.ContainingAssembly.Name);
        foreach(var p in list)
        {
            if(!p.TryGetCompilation(out var comp) || comp==null || method.GetDocumentationCommentId() is not {} key)continue;
            if(DocumentationCommentId.GetFirstSymbolForDeclarationId(key,comp) is not IMethodSymbol original ||
               original.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax {ExpressionBody.Expression:BaseObjectCreationExpressionSyntax creation})continue;
            var model=comp.GetSemanticModel(creation.SyntaxTree);
            var args=new Dictionary<string,object?>();
            foreach(var arg in call.ArgumentList.Arguments)
                if(t.Model.GetOperation(arg) is Microsoft.CodeAnalysis.Operations.IArgumentOperation {Parameter:{} formal})args[formal.Name]=read(arg.Expression);
            object? Argument(ExpressionSyntax e)
            {
                if(e is IdentifierNameSyntax id && args.TryGetValue(id.Identifier.ValueText,out var value))return value;
                var constant=model.GetConstantValue(e);
                return constant.HasValue?constant.Value:throw new Review("Factory arguments require a fixture.");
            }
            return Read(creation,model,Argument);
        }
        return null;
    }
}
