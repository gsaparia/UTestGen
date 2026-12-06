using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class PropertyInputs
{
    sealed record Slot(IParameterSymbol Parameter, IPropertySymbol[] Path, List<Value> Values)
    {
        public string Key => string.Join(".", Path.Select(p=>p.Name));
    }

    static bool Writable(IPropertySymbol p) => !p.IsStatic && !p.IsIndexer &&
        p.SetMethod?.DeclaredAccessibility == Accessibility.Public &&
        (p.DeclaringSyntaxReferences.Length==0 && p.GetMethod?.GetAttributes().Any(a=>a.AttributeClass?.ToDisplayString()=="System.Runtime.CompilerServices.CompilerGeneratedAttribute")==true &&
         p.SetMethod.GetAttributes().Any(a=>a.AttributeClass?.ToDisplayString()=="System.Runtime.CompilerServices.CompilerGeneratedAttribute") ||
         p.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is PropertyDeclarationSyntax {AccessorList:{} a}
            && a.Accessors.All(x=>x.Body==null && x.ExpressionBody==null)));

    // Materialize the scalar getters read by the selected member in both the C# fixture
    // and its evaluator model. Never execute a user-defined setter during generation.
    internal static Value ReadFixture(Target target, ITypeSymbol type)
    {
        var initial = Make(type);
        if (initial.Data is not Instance {Members:{} original} || type is not INamedTypeSymbol named ||
            !initial.Code.StartsWith("new ",StringComparison.Ordinal) || !initial.Code.EndsWith(")",StringComparison.Ordinal)) return initial;
        var members = new Dictionary<string,object?>(original);
        var assignments = new List<string>();
        foreach (var access in target.Syntax.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (target.Model.GetSymbolInfo(access).Symbol is not IPropertySymbol property ||
                !SymbolEqualityComparer.Default.Equals(property.ContainingType,named) || members.ContainsKey(property.Name) ||
                !Writable(property)) continue;
            Value? value = property.Type.SpecialType switch {
                SpecialType.System_String => Scalar(property.Name.Contains("Email",StringComparison.OrdinalIgnoreCase)
                    ? "reader@example.test" : property.Name + " sample"),
                SpecialType.System_Boolean => Scalar(true),
                SpecialType.System_Int32 => Scalar(17),
                SpecialType.System_Decimal => Scalar(19.95m),
                _ => null
            };
            if (value == null) continue;
            assignments.Add(Id(property.Name) + " = " + value.Code);
            members[property.Name] = value.Data;
        }
        return assignments.Count == 0 ? initial :
            new Value(initial.Code + " { " + string.Join(", ",assignments) + " }", new Instance(type,members));
    }

    static IEnumerable<IPropertySymbol> Properties(INamedTypeSymbol type)
    {
        for (var current=type; current!=null; current=current.BaseType)
            foreach(var p in current.GetMembers().OfType<IPropertySymbol>()) yield return p;
    }

    static Value Scalar(object? value) => new(value==null?"null!":Literal(value),value);

    static IEnumerable<Value> Domain(IPropertySymbol property, IEnumerable<object?> constants)
    {
        var type=property.Type;
        if(type is INamedTypeSymbol {OriginalDefinition.SpecialType:SpecialType.System_Nullable_T,TypeArguments:[var underlying]})
        {
            type=underlying;
            if(type.SpecialType==SpecialType.System_Decimal)
            {
                yield return Scalar(19.95m);
                yield return Scalar(19.955m);
                yield return Scalar(null);
                yield break;
            }
        }
        if(type.SpecialType==SpecialType.System_Decimal)
        {
            yield return Scalar(19.95m);
            yield return Scalar(19.955m);
            yield return Scalar(0m);
        }
        else if(type.SpecialType==SpecialType.System_String)
        {
            var text=property.Name.Contains("email",StringComparison.OrdinalIgnoreCase) ||
                property.GetAttributes().Any(a=>a.AttributeClass?.Name=="EmailAddressAttribute")
                ? "reader@example.test" : property.Name+" sample";
            yield return Scalar(text);
            foreach(var literal in constants.OfType<string>().Where(s=>s.Length<=4096).Distinct()) yield return Scalar(literal);
            foreach(var letter in constants.OfType<char>().Distinct())yield return Scalar("x"+letter+"y");
            yield return Scalar(null); yield return Scalar(""); yield return Scalar(" ");
        }
        else if(type.SpecialType==SpecialType.System_Int32)
        {
            yield return Scalar(1);
            foreach(var n in constants.OfType<int>().Append(0).Distinct())
            {
                yield return Scalar(n);
                if(n<int.MaxValue) yield return Scalar(n+1);
                if(n>int.MinValue) yield return Scalar(n-1);
            }
        }
        else if(type.SpecialType==SpecialType.System_Boolean)
        { yield return Scalar(true); yield return Scalar(false); }
        else if(type.TypeKind==TypeKind.Enum)
        {
            foreach(var f in type.GetMembers().OfType<IFieldSymbol>().Where(f=>f.HasConstantValue))
                yield return new(TypeName(type)+"."+Id(f.Name),f.ConstantValue);
        }
        else if(Element(type) is {} item && item.SpecialType is SpecialType.System_String or SpecialType.System_Int32)
        {
            var isText=item.SpecialType==SpecialType.System_String;
            object first=isText?constants.OfType<string>().FirstOrDefault()??"first":constants.OfType<int>().FirstOrDefault();
            object second=isText?first+" other":(int)first==int.MaxValue?0:(int)first+1;
            var ctor=type is IArrayTypeSymbol ? TypeName(type) : "global::System.Collections.Generic.List<"+TypeName(item)+">";
            foreach(var values in new object[][]{[first],[],[first,second],[second,first]})
                yield return new("new "+ctor+" { "+string.Join(", ",values.Select(Literal))+" }",values);
            foreach(var length in constants.OfType<int>().SelectMany(n=>new long[]{(long)n-1,n,(long)n+1}).Distinct().Where(n=>n>2 && n<=4096))
            {
                var items=Enumerable.Repeat(first,(int)length).ToArray();
                var sequence="global::System.Linq.Enumerable.Repeat("+Literal(first)+", "+length+")";
                var factory=type is IArrayTypeSymbol?"ToArray":"ToList";
                yield return new("global::System.Linq.Enumerable."+factory+"("+sequence+")",items);
            }
            yield return Scalar(null);
        }
    }

    static Value Construct(INamedTypeSymbol type, IReadOnlyList<(IPropertySymbol[] Path, Value Value)> assignments)
    {
        if(type.IsAbstract || type.TypeKind!=TypeKind.Class)throw new Review("Requires a constructible "+type.Name+" fixture.");
        if(type.GetMembers().OfType<IFieldSymbol>().Any(f=>f.IsRequired))throw new Review("Requires a fixture for required fields on "+type.Name+".");
        var ctor=type.InstanceConstructors.Where(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.All(p=>p.RefKind==RefKind.None))
            .OrderBy(c=>c.Parameters.Length).FirstOrDefault() ?? throw new Review("Requires a public constructor for "+type.Name+".");
        var values=new Dictionary<string,Value>();
        foreach(var group in assignments.GroupBy(a=>a.Path[0].Name))
        {
            var first=group.First();
            values[group.Key]=first.Path.Length==1 ? first.Value :
                Construct((INamedTypeSymbol)first.Path[0].Type,group.Select(a=>(a.Path[1..],a.Value)).ToList());
        }
        foreach(var p in Properties(type).Where(p=>p.IsRequired && !values.ContainsKey(p.Name)))
        {
            if(!Writable(p))throw new Review("Requires a supplied value for "+type.Name+"."+p.Name+".");
            values[p.Name]=Domain(p,[]).FirstOrDefault() ?? Make(p.Type);
        }
        var args=ctor.Parameters.Select(p=>ScenarioInputs.ConstructorValue(p,1)).ToArray();
        var code="new "+TypeName(type)+"("+string.Join(", ",args.Select(v=>v.Code))+") { "+
            string.Join(", ",values.Select(kv=>Id(kv.Key)+" = "+kv.Value.Code))+" }";
        var members=values.ToDictionary(kv=>kv.Key,kv=>kv.Value.Data);
        if(type.IsRecord)
            foreach(var p in ctor.Parameters)
                if(type.GetMembers(p.Name).OfType<IPropertySymbol>().Any(prop=>prop.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is ParameterSyntax)))
                    members.TryAdd(p.Name,args[p.Ordinal].Data);
        return new(code,new Instance(type,members));
    }

    public static IEnumerable<Variant> For(Target t, List<string> notes, CancellationToken ct)
    {
        var slots=new Dictionary<(int,string),Slot>();
        var sites=new Dictionary<int,Slot>();
        foreach(var access in t.Syntax.DescendantNodes(n=>n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<ExpressionSyntax>().Where(n=>n is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax))
        {
            ct.ThrowIfCancellationRequested();
            var path=new Stack<IPropertySymbol>();
            ExpressionSyntax root=access;
            var aliases=new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            while(true)
            {
                if(root is MemberAccessExpressionSyntax member && t.Model.GetSymbolInfo(member,ct).Symbol is IPropertySymbol prop && Writable(prop))
                { path.Push(prop); root=member.Expression; continue; }
                if(root is MemberBindingExpressionSyntax binding && t.Model.GetSymbolInfo(binding,ct).Symbol is IPropertySymbol bound && Writable(bound) &&
                    root.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(c=>c.WhenNotNull.Span.Contains(root.Span)) is {} conditional)
                { path.Push(bound); root=conditional.Expression; continue; }
                if(root is IdentifierNameSyntax && t.Model.GetSymbolInfo(root,ct).Symbol is ILocalSymbol alias && aliases.Add(alias) &&
                    alias.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is VariableDeclaratorSyntax {Initializer.Value:{} initial} &&
                    !t.Syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a=>SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(a.Left,ct).Symbol,alias)))
                { root=initial; continue; }
                break;
            }
            if(path.Count==0 || t.Model.GetSymbolInfo(root,ct).Symbol is not IParameterSymbol p ||
                !SymbolEqualityComparer.Default.Equals(p.ContainingSymbol,t.Method) || p.Type is not INamedTypeSymbol {TypeKind:TypeKind.Class})continue;
            var key=(p.Ordinal,string.Join(".",path.Select(x=>x.Name)));
            var predicate=access.AncestorsAndSelf().OfType<ExpressionSyntax>().TakeWhile(e=>e is not AssignmentExpressionSyntax).LastOrDefault()??access;
            var constants=predicate.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Select(e=>t.Model.GetConstantValue(e,ct))
                .Where(v=>v.HasValue).Select(v=>v.Value).ToList();
            if(path.Last().Type.SpecialType==SpecialType.System_String && access.Parent is MemberAccessExpressionSyntax {Name.Identifier.ValueText:"Length"})
                foreach(var n in constants.OfType<int>().ToArray())
                    foreach(var size in new long[]{(long)n-1,n,(long)n+1})
                        if(size>=0 && size<=4096)constants.Add(new string('x',(int)size));
            var domain=Domain(path.Last(),constants).ToList();
            if(domain.Count==0)continue;
            if(!slots.TryGetValue(key,out var slot))slots[key]=slot=new(p,path.ToArray(),[]);
            slot.Values.AddRange(domain.Where(v=>slot.Values.All(old=>old.Code!=v.Code)));
            sites[access.Span.End]=slot;
        }
        if(slots.Count==0)yield break;
        var ordered=slots.Values.ToArray();
        var selection=new int[ordered.Length];
        var seen=new HashSet<string>();
        var unsupported=new HashSet<string>();
        // Try each property's boundaries before exploring combinations of guard values.
        IEnumerable<int[]> Plans()
        {
            // Carry earlier guard settings into deeper conditions before spending the
            // remaining budget on combinations. The evaluator checks the actual route.
            var witness=new int[ordered.Length];
            foreach(var guard in t.Syntax.DescendantNodes().OfType<IfStatementSyntax>())
            {
                ct.ThrowIfCancellationRequested();
                var exits=guard.Statement is ReturnStatementSyntax or ThrowStatementSyntax ||
                    guard.Statement is BlockSyntax block && block.Statements.LastOrDefault() is ReturnStatementSyntax or ThrowStatementSyntax;
                var alternative=(int[])witness.Clone();
                Set(guard.Condition,exits,alternative);
                yield return alternative;
                Set(guard.Condition,!exits,witness);
                yield return (int[])witness.Clone();
            }
            yield return (int[])selection.Clone();
            for(int i=0;i<ordered.Length;i++)
                for(int j=1;j<ordered[i].Values.Count;j++)
                { var one=new int[ordered.Length];one[i]=j;yield return one; }
            while(true)
            {
                int i=0;
                while(i<ordered.Length && ++selection[i]>=ordered[i].Values.Count)selection[i++]=0;
                if(i==ordered.Length)yield break;
                yield return (int[])selection.Clone();
            }
        }
        void Set(ExpressionSyntax condition,bool desired,int[] plan)
        {
            void Select(ExpressionSyntax operand,Func<object?,bool> accept)
            {
                var lengths=operand is MemberAccessExpressionSyntax {Name.Identifier.ValueText:"Length" or "Count"};
                if(lengths)operand=((MemberAccessExpressionSyntax)operand).Expression;
                if(!sites.TryGetValue(operand.Span.End,out var slot))return;
                int choice=slot.Values.FindIndex(v=>accept(lengths ? v.Data switch {string s=>s.Length,Array a=>a.Length,_=>null}:v.Data));
                if(choice>=0)plan[Array.IndexOf(ordered,slot)]=choice;
            }
            switch(condition)
            {
                case ParenthesizedExpressionSyntax par:Set(par.Expression,desired,plan);break;
                case PrefixUnaryExpressionSyntax {OperatorToken.Text:"!"} neg:Set(neg.Operand,!desired,plan);break;
                case BinaryExpressionSyntax {OperatorToken.Text:"&&" or "||"} both:
                    Set(both.Left,desired,plan); Set(both.Right,desired,plan);break;
                case BinaryExpressionSyntax b when t.Model.GetConstantValue(b.Right,ct) is {HasValue:true} rhs:
                    Select(b.Left,x=>desired==(b.OperatorToken.Text switch {
                        "=="=>Equals(x,rhs.Value),"!="=>!Equals(x,rhs.Value),
                        "<"=>x is int i && rhs.Value is int n && i<n,">"=>x is int i && rhs.Value is int n && i>n,
                        "<="=>x is int i && rhs.Value is int n && i<=n,">="=>x is int i && rhs.Value is int n && i>=n,_=>false}));break;
                case InvocationExpressionSyntax test when t.Model.GetSymbolInfo(test,ct).Symbol is IMethodSymbol
                    {ContainingType.SpecialType:SpecialType.System_String, Name:"IsNullOrWhiteSpace" or "IsNullOrEmpty"} method:
                    Select(test.ArgumentList.Arguments[0].Expression,x=>desired==(method.Name=="IsNullOrEmpty"?string.IsNullOrEmpty(x as string):string.IsNullOrWhiteSpace(x as string)));break;
                case MemberAccessExpressionSyntax member:Select(member,x=>x is bool b && b==desired);break;
            }
        }
        foreach(var group in ordered.GroupBy(s=>s.Parameter.Ordinal))
        {
            var defaults=group.Select(slot=>(slot.Path,Value:slot.Values[0])).ToArray();
            foreach(var slot in group)
            for(int depth=1;depth<slot.Path.Length;depth++)
            {
                var prefix=slot.Path[..depth];
                if(!t.Syntax.DescendantNodes().OfType<ConditionalAccessExpressionSyntax>().Any(c=>
                    SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(c.Expression,ct).Symbol,prefix[^1])))continue;
                var assignments=defaults.Where(a=>!a.Path.Take(depth).SequenceEqual(prefix,SymbolEqualityComparer.Default)).Append((prefix,Scalar(null))).ToList();
                Value value;
                try {value=Construct((INamedTypeSymbol)slot.Parameter.Type,assignments);}
                catch(Review){continue;}
                yield return new(string.Concat(prefix.Select(p=>p.Name))+"Null",slot.Parameter.Ordinal,value);
            }
        }
        foreach(var plan in Plans())
        {
            ct.ThrowIfCancellationRequested();
            if(!seen.Add(string.Join(",",plan)))continue;
            if(seen.Count>256){notes.Add(t.Method.Name+" · Property input search reached 256 combinations. Review remaining branch evidence.");yield break;}
            Variant? variant=null;
            foreach(var group in ordered.Select((s,i)=>(Slot:s,V:s.Values[plan[i]],Index:plan[i])).GroupBy(x=>x.Slot.Parameter.Ordinal))
            {
                Value value;
                try {value=Construct((INamedTypeSymbol)group.First().Slot.Parameter.Type,group.Select(x=>(x.Slot.Path,x.V)).ToList());}
                catch(Review e){if(unsupported.Add(e.Message))notes.Add(t.Method.Name+" · "+e.Message);variant=null;break;}
                var names=group.Where(x=>x.Index!=0).Select(x=>string.Concat(x.Slot.Path.Select(p=>p.Name))+
                    (x.V.Data switch {null=>"Null",""=>"Empty"," "=>"Whitespace",object[] a=>"Count"+a.Length,string str when str.Length>32=>"Length"+str.Length,int n when n<0=>"Minus"+(-(long)n),var v=>new string(v.ToString()!.Where(char.IsLetterOrDigit).ToArray())}));
                var name=string.Join("And",names);
                variant=new((name.Length==0?"Populated"+group.First().Slot.Parameter.Type.Name:name)+(variant==null?"":"And"+variant.Name),group.Key,value,Other:variant);
            }
            if(variant!=null)yield return variant;
        }
    }
}
