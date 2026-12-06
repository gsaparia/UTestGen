using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// Read configuration changes through public state or the object supplied to the constructor.
internal static class StateAssignments
{
    internal static string? Assertion(Target t, Profile profile, string sut, string[] args,
        IMethodSymbol? ctor, string[] ctorArgs, List<string> arrange, bool[] nullArgs, out bool fluent, bool allowForward = true)
    {
        fluent=false;
        if(t.Method.IsStatic || t.Syntax is not MethodDeclarationSyntax method) return null;
        var statements=method.Body?.Statements.ToList() ?? [];
        if(statements.LastOrDefault() is ReturnStatementSyntax {Expression:ThisExpressionSyntax})
        { fluent=true; statements.RemoveAt(statements.Count-1); }
        if(!t.Method.ReturnsVoid && !fluent) return null;
        if(statements.Any(s=>s is not ExpressionStatementSyntax))return null;
        var expressions=method.ExpressionBody!=null ? new[]{method.ExpressionBody.Expression} :
            statements.Cast<ExpressionStatementSyntax>().Select(s=>s.Expression).ToArray();
        if(expressions.Length==0)return null;
        if(allowForward && ctor!=null && expressions is [InvocationExpressionSyntax forward] &&
            TryForward(t,profile,ctor,ctorArgs,args,nullArgs,arrange,forward) is {} forwarded)
            return forwarded;
        List<string> assertions=[],seeds=[];
        var observed=new HashSet<string>();
        foreach(var expression in expressions)
        {
            if(expression is InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax addAccess,ArgumentList.Arguments:[var argument]} add &&
                t.Model.GetSymbolInfo(add).Symbol is IMethodSymbol {Name:"Add"} append &&
                append.ContainingType.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.List<T>" &&
                t.Model.GetSymbolInfo(argument.Expression).Symbol is IParameterSymbol paramToAdd &&
                SymbolEqualityComparer.Default.Equals(paramToAdd.ContainingSymbol.OriginalDefinition,t.Method.OriginalDefinition))
            {
                var path=Receiver(addAccess.Expression);
                if(path==null || !observed.Add(path))return null;
                var count=ReadableCode.Available("initialCount",args.Concat(ctorArgs).Append(sut).Concat(seeds.Select(s=>s.Split(' ').ElementAtOrDefault(1)??"")).ToHashSet());
                seeds.Add("var "+count+" = "+path+".Count;");
                assertions.Add(Generator.PropertyEqual(profile,count+" + 1",path+".Count"));
                assertions.Add(Generator.PropertyEqual(profile,args[paramToAdd.Ordinal],path+"["+count+"]"));
                continue;
            }
            if(expression is not AssignmentExpressionSyntax {OperatorToken.Text:"="} assignment ||
                t.Model.GetSymbolInfo(assignment.Left).Symbol is not IPropertySymbol property ||
                !AutoProperty(property) || property.GetMethod?.DeclaredAccessibility!=Accessibility.Public)return null;
            var parent=assignment.Left is MemberAccessExpressionSyntax access ? Receiver(access.Expression) : sut;
            if(parent==null)return null;
            var read=parent+"."+Id(property.Name);
            if(!observed.Add(read))return null;
            var rhs=assignment.Right;
            var param=t.Model.GetSymbolInfo(rhs).Symbol as IParameterSymbol;
            string expected;
            if(param!=null && SymbolEqualityComparer.Default.Equals(param.ContainingSymbol.OriginalDefinition,t.Method.OriginalDefinition))
                expected=args[param.Ordinal];
            else if(rhs is ThisExpressionSyntax)expected=sut;
            else if(rhs is TypeOfExpressionSyntax typeOf && t.Model.GetTypeInfo(typeOf.Type).Type is {} type)
            {
                if(type is ITypeParameterSymbol p)type=(p.TypeParameterKind==TypeParameterKind.Method?t.Method.TypeArguments:t.Method.ContainingType.TypeArguments)[p.Ordinal];
                if(Open(type))return null;
                expected="typeof("+TypeName(type)+")";
            }
            else if(t.Model.GetConstantValue(rhs) is {HasValue:true} constant && constant.Value is null or bool or string or int)
                expected=Literal(constant.Value);
            else return null;
            // Prime publicly settable booleans so a missing assignment cannot pass a reset test.
            if(expected is "true" or "false" && property.SetMethod is {DeclaredAccessibility:Accessibility.Public,IsInitOnly:false})
                seeds.Add(read+" = "+(expected=="true"?"false":"true")+";");
            if(expected=="null")
            {
                if(property.SetMethod is not {DeclaredAccessibility:Accessibility.Public,IsInitOnly:false})return null;
                try
                {
                    var initial=Make(property.Type);
                    if(initial.Data==null)return null;
                    seeds.Add(read+" = "+initial.Code+";");
                }
                catch(Review){return null;}
            }
            assertions.Add(Generator.PropertyEqual(profile,expected,read));
        }
        arrange.AddRange(seeds);
        return string.Join("\n",assertions);

        string? Receiver(ExpressionSyntax expression)
        {
            if(expression is ThisExpressionSyntax)return sut;
            var owner=t.Model.GetSymbolInfo(expression).Symbol;
            if(owner is IParameterSymbol p)
            {
                if(SymbolEqualityComparer.Default.Equals(p.ContainingSymbol.OriginalDefinition,t.Method.OriginalDefinition))
                    return !nullArgs[p.Ordinal] && !Mockable(p.Type)?args[p.Ordinal]:null;
                if(ctor!=null && SymbolEqualityComparer.Default.Equals(p.ContainingSymbol.OriginalDefinition,ctor.OriginalDefinition) && !Mockable(p.Type))
                    return ctorArgs[p.Ordinal];
            }
            if(expression is not IdentifierNameSyntax && expression is not MemberAccessExpressionSyntax {Expression:ThisExpressionSyntax})return null;
            if(owner is IPropertySymbol {GetMethod.DeclaredAccessibility:Accessibility.Public,IsStatic:false} prop && AutoProperty(prop))
                return sut+"."+Id(prop.Name);
            if(ctor==null || owner is not (IFieldSymbol or IPropertySymbol))return null;
            foreach(var reference in ctor.DeclaringSyntaxReferences)
            {
                if(reference.GetSyntax() is not ConstructorDeclarationSyntax declaration ||
                    !t.Model.Compilation.ContainsSyntaxTree(declaration.SyntaxTree))continue;
                var model=t.Model.Compilation.GetSemanticModel(declaration.SyntaxTree);
                var assignments=declaration.Body?.Statements.OfType<ExpressionStatementSyntax>().Select(s=>s.Expression)
                    ??Enumerable.Empty<ExpressionSyntax>();
                if(declaration.ExpressionBody!=null)assignments=assignments.Append(declaration.ExpressionBody.Expression);
                foreach(var a in assignments.OfType<AssignmentExpressionSyntax>())
                    if(SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left).Symbol?.OriginalDefinition,owner.OriginalDefinition) &&
                        model.GetSymbolInfo(a.Right).Symbol is IParameterSymbol parameter && !Mockable(parameter.Type))
                        return ctorArgs[parameter.Ordinal];
            }
            return null;
        }
    }
    private static string? TryForward(Target outer, Profile profile, IMethodSymbol outerCtor, string[] ctorArgs,
        string[] args, bool[] nullArgs, List<string> arrange, InvocationExpressionSyntax call)
    {
        if(call.Expression is not MemberAccessExpressionSyntax access ||
            outer.Model.GetSymbolInfo(access.Expression).Symbol is not IFieldSymbol {IsReadOnly:true} field ||
            outer.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol {IsStatic:false, IsAbstract:false,IsVirtual:false} inner ||
            inner.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax body ||
            !outer.Model.Compilation.ContainsSyntaxTree(body.SyntaxTree))return null;
        var initializer=(field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax)?.Initializer?.Value;
        if(initializer==null && outerCtor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ConstructorDeclarationSyntax ctor)
        {
            var model=outer.Model.Compilation.GetSemanticModel(ctor.SyntaxTree);
            var assignments=(ctor.Body?.Statements.OfType<ExpressionStatementSyntax>().Select(s=>s.Expression)??[])
                .Concat(ctor.ExpressionBody==null?[]:[ctor.ExpressionBody.Expression]).OfType<AssignmentExpressionSyntax>()
                .Where(a=>SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left).Symbol?.OriginalDefinition,field.OriginalDefinition)).ToArray();
            if(assignments.Length==1) initializer=assignments[0].Right;
        }
        if(initializer is not BaseObjectCreationExpressionSyntax creation || creation.Initializer!=null)return null;
        var constructorModel=outer.Model.Compilation.GetSemanticModel(creation.SyntaxTree);
        if(constructorModel.GetSymbolInfo(creation).Symbol is not IMethodSymbol innerCtor ||
            !SymbolEqualityComparer.Default.Equals(innerCtor.ContainingType.OriginalDefinition,inner.ContainingType.OriginalDefinition))return null;
        string[]? Bind(SeparatedSyntaxList<ArgumentSyntax> actual, IMethodSymbol source,IMethodSymbol destination,SemanticModel model,string[] locals)
        {
            if(actual.Count!=destination.Parameters.Length || actual.Any(a=>a.NameColon!=null))return null;
            var mapped=new List<string>();
            foreach(var argument in actual)
            {
                if(model.GetSymbolInfo(argument.Expression).Symbol is not IParameterSymbol p ||
                    !SymbolEqualityComparer.Default.Equals(p.ContainingSymbol.OriginalDefinition,source.OriginalDefinition))return null;
                mapped.Add(locals[p.Ordinal]);
            }
            return mapped.ToArray();
        }
        var dependencies=Bind(creation.ArgumentList?.Arguments??default,outerCtor,innerCtor,constructorModel,ctorArgs);
        var inputs=Bind(call.ArgumentList.Arguments,outer.Method,inner,outer.Model,args);
        if(inputs==null || dependencies==null)return null;
        var target=new Target(inner,body,outer.Model.Compilation.GetSemanticModel(body.SyntaxTree),outer.Project);
        var preconditions=new List<string>();
        const string hidden="__unexposed_inner_receiver";
        var check=Assertion(target,profile,hidden,inputs,innerCtor,dependencies,preconditions,
            inputs.Select(input=>nullArgs[Array.IndexOf(args,input)]).ToArray(),out _,false);
        if(check==null || check.Contains(hidden) || preconditions.Any(s=>s.Contains(hidden)))return null;
        arrange.AddRange(preconditions);
        return check;
    }
    private static bool AutoProperty(IPropertySymbol property)=>!property.IsStatic && !property.IsIndexer &&
        property.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is PropertyDeclarationSyntax {AccessorList:{} list} &&
            list.Accessors.All(a=>a.Body==null && a.ExpressionBody==null));
}
