using System.Reflection;
using System.Linq.Expressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace UTestGen.Engine;

internal sealed partial class PathEvaluator
{
    ITypeSymbol? ClosedType(TypeSyntax syntax)
    {
        var type=t.Model.GetTypeInfo(syntax).Type;
        if(type is not ITypeParameterSymbol p)return type;
        var args=p.TypeParameterKind==TypeParameterKind.Method?t.Method.TypeArguments:t.Method.ContainingType.TypeArguments;
        return p.Ordinal<args.Length?args[p.Ordinal]:null;
    }

    bool IsType(object? value,TypeSyntax syntax)
    {
        if(value==null)return false;
        var type=ClosedType(syntax);
        if(value is Instance instance && type!=null)
            return t.Model.Compilation.ClassifyCommonConversion(instance.Type,type).IsImplicit;
        if(value is Proxy proxy && type!=null)
            return t.Model.Compilation.ClassifyCommonConversion(proxy.Type,type).IsImplicit;
        var runtime=FrameworkValues.RuntimeType(type)??throw Unknown(syntax);
        return runtime.IsInstanceOfType(value);
    }

    object? Cast(CastExpressionSyntax cast)
    {
        var value=Eval(cast.Expression);
        var target=ClosedType(cast.Type);
        if(t.Model.GetOperation(cast) is Microsoft.CodeAnalysis.Operations.IConversionOperation conversion &&
            (conversion.Conversion.IsIdentity || conversion.Conversion.IsImplicit && conversion.Conversion.IsReference))return value;
        if(value==null && target?.IsReferenceType==true)return null;
        if(value is QuerySample query && target is INamedTypeSymbol {TypeArguments:[var element]} named && named.OriginalDefinition.ToDisplayString()=="System.Linq.IQueryable<T>")
        {
            if(query.Element==Fixtures.TypeName(element))return query;
            throw Unknown(cast);
        }
        if(IsType(value,cast.Type))return value;
        if(target?.IsReferenceType==true && FrameworkValues.RuntimeType(target)!=null && value is not (Instance or Proxy))
            throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.InvalidCastException")!);
        throw Unknown(cast);
    }

    bool MatchDeclaration(object? value,DeclarationPatternSyntax pattern)
    {
        if(!IsType(value,pattern.Type))return false;
        if(pattern.Designation is SingleVariableDesignationSyntax d)variables[d.Identifier.ValueText]=value;
        return true;
    }

    bool TryFrameworkCall(IMethodSymbol method,InvocationExpressionSyntax call,out object? result)
    {
        result=null;
        var args=call.ArgumentList.Arguments;
        if(method.ContainingType.SpecialType==SpecialType.System_Object && method.Name=="GetType" &&
            call.Expression is MemberAccessExpressionSyntax typeCall && args.Count==0)
        {
            var instance=Eval(typeCall.Expression);
            if(instance==null)throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.NullReferenceException")!);
            result=instance switch {
                Instance value when value.Type.TypeKind==TypeKind.Class && !value.Type.IsAbstract=>(object?)FrameworkValues.RuntimeType(value.Type)??new SymbolType(value.Type),
                string or int or long or bool or decimal=>instance.GetType(), _=>throw Unknown(call)
            };
            return true;
        }
        if(method.ContainingType.SpecialType==SpecialType.System_Object && method.Name=="ReferenceEquals" && args.Count==2)
        {
            var left=Eval(args[0].Expression);var right=Eval(args[1].Expression);
            if(left!=null && right!=null && (left.GetType().IsValueType || right.GetType().IsValueType))throw Unknown(call);
            result=ReferenceEquals(left,right);return true;
        }
        if(method.ContainingType.ToDisplayString()=="System.Runtime.CompilerServices.RuntimeHelpers" &&
            method.Name=="GetHashCode" && args.Count==1 && helperDepth==0)
        {
            var expr=args[0].Expression;
            var root=expr;
            while(root is MemberAccessExpressionSyntax access && t.Model.GetSymbolInfo(access).Symbol is IFieldSymbol {ContainingType.IsTupleType:true})root=access.Expression;
            if(t.Model.GetSymbolInfo(root).Symbol is not IParameterSymbol param ||
                !SymbolEqualityComparer.Default.Equals(param.ContainingSymbol.OriginalDefinition,t.Method.OriginalDefinition) ||
                t.Syntax.DescendantNodes().Any(n=>n is AssignmentExpressionSyntax))throw Unknown(call);
            result=new RuntimeExpectation("global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode("+expr+")");
            return true;
        }
        if(method.ContainingType.ToDisplayString()=="System.HashCode" && method.Name=="Combine" &&
            args.Count>0 && method.TypeArguments.All(a=>!Fixtures.Open(a)))
        {
            var values=args.Select(a=>Eval(a.Expression)).ToArray();
            if(values.Any(v=>v is not (null or string or bool or int or long or Type or RuntimeExpectation)))throw Unknown(call);
            result=new RuntimeExpectation("global::System.HashCode.Combine<"+string.Join(", ",method.TypeArguments.Select(Fixtures.TypeName))+">("+string.Join(", ",values.Select(Fixtures.Literal))+")");
            return true;
        }
        if(method.ContainingType.ToDisplayString()=="System.Linq.Expressions.Expression" && method.IsStatic)
        {
            var values=args.Select(a=>Eval(a.Expression)).ToArray();
            switch(method.Name,values)
            {
                case ("Parameter",[Type parameterType,string name]):result=Expression.Parameter(parameterType,name);return true;
                case ("Parameter",[Type parameterType]):result=Expression.Parameter(parameterType);return true;
                case ("Constant",[var value]) when value is null or int or bool or string:result=Expression.Constant(value);return true;
                case ("Convert",[Expression operand,Type typeArg]):result=Expression.Convert(operand,typeArg);return true;
                case ("Property",[Expression operand,PropertyInfo property]):result=Expression.Property(operand,property);return true;
            }
            throw Unknown(call);
        }
        if(call.Expression is not MemberAccessExpressionSyntax member || method.ContainingType.ToDisplayString()!="System.Type" || method.IsStatic)return false;
        var receiver=Eval(member.Expression);
        if(receiver==null)throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.NullReferenceException")!);
        if(receiver is not Type type)throw Unknown(call);
        var reflectionArgs=args.Select(a=>Eval(a.Expression)).ToArray();
        switch(method.Name,reflectionArgs)
        {
            case ("GetField",[string field,int flags]):result=type.GetField(field,(BindingFlags)flags);return true;
            case ("GetProperties",[int flags]):result=type.GetProperties((BindingFlags)flags).Cast<object>().ToArray();return true;
            case ("GetGenericTypeDefinition",[]) when type.IsGenericType:result=type.GetGenericTypeDefinition();return true;
            case ("GetGenericTypeDefinition",[]):throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.InvalidOperationException")!);
            case ("MakeGenericType",[object?[] values]) when values.All(v=>v is Type):
                try {result=type.MakeGenericType(values.Cast<Type>().ToArray());return true;}
                catch(ArgumentException){throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.ArgumentException")!);}
                catch(InvalidOperationException){throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.InvalidOperationException")!);}
            case ("GetInterfaces",[]):result=type.GetInterfaces().Cast<object>().ToArray();return true;
            case ("GetMethods",[int flags]):result=type.GetMethods((BindingFlags)flags).Cast<object>().ToArray();return true;
            case ("GetGenericArguments",[]):result=type.GetGenericArguments().Cast<object>().ToArray();return true;
            case ("GetProperty",[string name]):result=type.GetProperty(name);return true;
            case ("GetProperty",[string name,int flags]):result=type.GetProperty(name,(BindingFlags)flags);return true;
            case ("IsAssignableFrom",[Type other]):result=type.IsAssignableFrom(other);return true;
        }
        return false;
    }
}
