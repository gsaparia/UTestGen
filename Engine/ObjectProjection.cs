using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;

// Observable scalar properties that are assigned directly from primary constructor inputs.
internal sealed record ObjectProjection(ITypeSymbol Type, Dictionary<string, object?> Properties)
{
    internal IEnumerable<(string Path,object? Value)> Leaves()
    {
        foreach(var (name,value) in Properties)
        {
            var path=Fixtures.Id(name);
            if(value is ObjectProjection nested)
                foreach(var child in nested.Leaves())yield return (path+"."+child.Path,child.Value);
            else yield return (path,value);
        }
    }

    public static ObjectProjection? Read(BaseObjectCreationExpressionSyntax creation, SemanticModel model,
        Func<ExpressionSyntax,object?> read)
    {
        if(creation.Initializer!=null && creation.ArgumentList?.Arguments.Count is null or 0 &&
            model.GetSymbolInfo(creation).Symbol is IMethodSymbol {IsImplicitlyDeclared:true} implicitCtor)
        {
            var assigned=new Dictionary<string,object?>();
            foreach(var item in creation.Initializer.Expressions)
            {
                if(item is not AssignmentExpressionSyntax assignment ||
                    model.GetSymbolInfo(assignment.Left).Symbol is not IPropertySymbol property ||
                    property.GetMethod?.DeclaredAccessibility!=Accessibility.Public ||
                    !property.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is PropertyDeclarationSyntax declaration &&
                        declaration.AccessorList?.Accessors.All(a=>a.Body==null && a.ExpressionBody==null)==true))return null;
                var value=read(assignment.Right);
                if(value is not (null or string or bool or int or long or decimal or ObjectProjection))return null;
                assigned[property.Name]=value;
            }
            foreach(var property in implicitCtor.ContainingType.GetMembers().OfType<IPropertySymbol>())
                if(!property.IsStatic && !property.IsVirtual && !property.IsOverride && property.Type.SpecialType==SpecialType.System_Int32 &&
                    property.GetMethod?.DeclaredAccessibility==Accessibility.Public &&
                    property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax {Initializer:null,AccessorList:{} accessors} &&
                    accessors.Accessors.All(a=>a.Body==null && a.ExpressionBody==null))
                    assigned.TryAdd(property.Name,0);
            if(assigned.Count>0)return new(implicitCtor.ContainingType,assigned);
        }
        if(creation.Initializer==null && model.GetSymbolInfo(creation).Symbol is IMethodSymbol explicitCtor &&
            explicitCtor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ConstructorDeclarationSyntax declaration &&
            model.Compilation.ContainsSyntaxTree(declaration.SyntaxTree) && declaration.Initializer==null &&
            explicitCtor.ContainingType.BaseType?.SpecialType==SpecialType.System_Object)
        {
            var constructorModel=model.Compilation.GetSemanticModel(declaration.SyntaxTree);
            var assigned=new Dictionary<string,object?>();
            var arguments=new Dictionary<string,object?>();
            foreach(var arg in creation.ArgumentList?.Arguments??default)
                if(model.GetOperation(arg) is Microsoft.CodeAnalysis.Operations.IArgumentOperation {Parameter:{} parameter})
                    arguments[parameter.Name]=read(arg.Expression);
            if(declaration.Body?.Statements.Any(s=>s is not ExpressionStatementSyntax)==true)return null;
            var statements=(declaration.Body?.Statements.OfType<ExpressionStatementSyntax>().Select(s=>s.Expression)??[])
                .Concat(declaration.ExpressionBody==null?[]:[declaration.ExpressionBody.Expression]);
            foreach(var statement in statements)
            {
                if(statement is not AssignmentExpressionSyntax {OperatorToken.Text:"="} assignment ||
                    assignment.Left is not IdentifierNameSyntax && assignment.Left is not MemberAccessExpressionSyntax {Expression:ThisExpressionSyntax} ||
                    constructorModel.GetSymbolInfo(assignment.Left).Symbol is not IPropertySymbol property ||
                    property.GetMethod?.DeclaredAccessibility!=Accessibility.Public ||
                    !property.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is PropertyDeclarationSyntax {AccessorList:{} list} &&
                        list.Accessors.All(a=>a.Body==null && a.ExpressionBody==null)))return null;
                if(constructorModel.GetSymbolInfo(assignment.Right).Symbol is IParameterSymbol p && arguments.TryGetValue(p.Name,out var value) &&
                    value is null or string or int or long or bool or decimal or System.Type or SymbolType)
                    assigned[property.Name]=value;
                else return null;
            }
            if(assigned.Count>0)return new(explicitCtor.ContainingType,assigned);
        }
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
        if(decl is RecordDeclarationSyntax)
            foreach(var parameter in ctor.Parameters)
                if(values.TryGetValue(parameter.Name,out var v) && v is null or string or int or bool or long or decimal &&
                    ctor.ContainingType.GetMembers(parameter.Name).OfType<IPropertySymbol>().Any(prop=>prop.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is ParameterSyntax)))
                    props[parameter.Name]=v;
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
        {
            Add("Message",parent.ArgumentList.Arguments[0].Expression);
            // Exception.Message supplies a localized runtime default for a null constructor argument.
            if(props.TryGetValue("Message",out var message) && message==null)props.Remove("Message");
        }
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
