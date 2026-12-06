using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;
internal sealed partial class PathEvaluator
{
    sealed class CollectionState(bool unique)
    {
        internal readonly List<object?> Items=[];
        internal bool Add(object? value)
        {
            if(unique && Items.Contains(value))return false;
            Items.Add(value);return true;
        }
    }
    object? Create(BaseObjectCreationExpressionSyntax creation)
    {
        var type=t.Model.GetTypeInfo(creation).Type as INamedTypeSymbol;
        if(type?.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.HashSet<T>" or "System.Collections.Generic.List<T>" &&
            (creation.ArgumentList==null || creation.ArgumentList.Arguments.Count==0))
        {
            var list=new CollectionState(type.Name=="HashSet");
            if(creation.Initializer!=null)foreach(var element in creation.Initializer.Expressions)list.Add(Eval(element));
            return list;
        }
        return ObjectProjection.Read(creation,t.Model,Eval)??throw Unknown(creation);
    }
}
