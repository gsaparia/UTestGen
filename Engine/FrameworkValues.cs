using System.Linq.Expressions;
using System.Reflection;
using Microsoft.CodeAnalysis;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

internal sealed record QuerySample(string Element,object?[] Items);
internal sealed record RuntimeExpectation(string Code,string Outcome="ReturnsCombinedHash");
internal sealed record SymbolType(ITypeSymbol Type);

internal static class FrameworkValues
{
    internal static Value? Make(ITypeSymbol symbol, int depth = 0)
    {
        string name=symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();
        if(symbol is INamedTypeSymbol {TypeArguments:[var element]} query && query.OriginalDefinition.ToDisplayString()=="System.Linq.IQueryable<T>")
        {
            if (depth >= 6) throw new Review("Query element fixture exceeds six constructor levels.");
            var item=Fixtures.Make(element, depth + 1);
            return new("global::System.Linq.Queryable.AsQueryable(new "+TypeName(element)+"[] { "+item.Code+" })",new QuerySample(TypeName(element),[item.Data]));
        }
        if(symbol is INamedTypeSymbol {TypeArguments:[var key,var value]} dictionary &&
            dictionary.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>")
            return new("new global::System.Collections.Generic.Dictionary<"+TypeName(key)+", "+TypeName(value)+">()",new Instance(symbol,new Dictionary<string,object?> { ["Count"]=0 }));
        return name switch {
            "System.Type"=>new("typeof(string)",typeof(string)),
            "System.Reflection.MemberInfo" or "System.Reflection.PropertyInfo"=>new("typeof(string).GetProperty(nameof(string.Length))!",typeof(string).GetProperty("Length")),
            "System.Reflection.MethodInfo"=>new("typeof(string).GetMethod(nameof(string.Trim), global::System.Type.EmptyTypes)!",typeof(string).GetMethod("Trim",Type.EmptyTypes)),
            "System.Reflection.Assembly"=>new("typeof(string).Assembly",typeof(string).Assembly),
            "System.Linq.Expressions.Expression" or "System.Linq.Expressions.ParameterExpression"=>new("global::System.Linq.Expressions.Expression.Parameter(typeof(string), \"value\")",Expression.Parameter(typeof(string),"value")),
            "System.Linq.Expressions.LambdaExpression"=>new("(global::System.Linq.Expressions.Expression<global::System.Func<string, int>>)(value => value.Length)",(Expression<Func<string,int>>)(value=>value.Length)),
            "System.Linq.IQueryable"=>new("global::System.Linq.Queryable.AsQueryable(new int[] { 1, 2 })",new QuerySample("int",[1,2])),
            _=>null
        };
    }

    // Use only framework types from the already loaded core library. Never load the selected program.
    internal static Type? RuntimeType(ITypeSymbol? symbol)
    {
        if(symbol is IArrayTypeSymbol {Rank:1} array)return RuntimeType(array.ElementType)?.MakeArrayType();
        if(symbol is not INamedTypeSymbol named || named.ContainingType!=null)return null;
        if(named.ContainingAssembly?.Identity.Name is not ("System.Private.CoreLib" or "mscorlib" or "System.Runtime" or "System.Collections" or "System.Linq.Expressions"))return null;
        var key=named.ContainingNamespace.ToDisplayString()+"."+named.MetadataName;
        var type=typeof(object).Assembly.GetType(key)??typeof(Expression).Assembly.GetType(key);
        if(type==null || !type.IsGenericTypeDefinition || named.IsUnboundGenericType)return type;
        var args=named.TypeArguments.Select(RuntimeType).ToArray();
        return args.All(a=>a!=null)?type.MakeGenericType(args!):null;
    }
    internal static string TypeCode(Type type)
    {
        if(type.IsArray)return TypeCode(type.GetElementType()!)+"[]";
        var name="global::"+(type.FullName??throw new Review("Specify a closed runtime type.")).Split('`')[0].Replace('+','.');
        if(!type.IsGenericType)return name;
        var args=type.GetGenericArguments();
        return name+"<"+(type.IsGenericTypeDefinition?new string(',',args.Length-1):string.Join(", ",args.Select(TypeCode)))+">";
    }
}
