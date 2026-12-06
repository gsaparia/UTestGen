using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// Combine input constraints along one lexical route. Conditions for different
// parameters can be nested arbitrarily deeply without an exponential Cartesian search.
internal static class NestedInputs
{
    sealed record Constraint(IParameterSymbol Input,Func<object?,bool> Accept,object? Boundary,bool Element=false);
    public static IEnumerable<Variant> For(Target t,IReadOnlyList<Variant> samples,CancellationToken ct)
    {
        if(t.Syntax is not MethodDeclarationSyntax method)yield break;
        var seen=new HashSet<string>();
        foreach(var leaf in method.DescendantNodes(n=>n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .Where(n=>n is ReturnStatementSyntax or ThrowStatementSyntax or ThrowExpressionSyntax or ExpressionStatementSyntax or SwitchExpressionArmSyntax or BreakStatementSyntax or ContinueStatementSyntax or IfStatementSyntax or ForStatementSyntax or ForEachStatementSyntax))
        {
            ct.ThrowIfCancellationRequested();
            var constraints=new List<Constraint>();
            Choice? mocks=null;
            int levels=0;
            foreach(var parent in leaf.AncestorsAndSelf().TakeWhile(n=>n!=method))
            {
                switch(parent)
                {
                    case BlockSyntax block:
                        foreach(var guard in block.Statements.TakeWhile(s=>s.Span.End<=leaf.SpanStart).OfType<IfStatementSyntax>())
                            if(guard.Else==null && (guard.Statement is ReturnStatementSyntax or ThrowStatementSyntax ||
                               guard.Statement is BlockSyntax guarded && guarded.Statements.LastOrDefault() is ReturnStatementSyntax or ThrowStatementSyntax))
                            { levels++;Collect(guard.Condition,false); }
                        break;
                    case IfStatementSyntax condition:
                        levels++; Collect(condition.Condition,condition.Statement.Span.Contains(leaf.Span));break;
                    case ConditionalExpressionSyntax ternary:
                        levels++;Collect(ternary.Condition,ternary.WhenTrue.Span.Contains(leaf.Span));break;
                    case SwitchSectionSyntax section when section.Parent is SwitchStatementSyntax sw:
                        levels++;
                        if(section.Labels.FirstOrDefault() is CaseSwitchLabelSyntax label)Compare(sw.Expression,label.Value,"==",true);
                        else if(section.Labels.Any(l=>l is DefaultSwitchLabelSyntax))
                            foreach(var other in sw.Sections.SelectMany(s=>s.Labels).OfType<CaseSwitchLabelSyntax>())Compare(sw.Expression,other.Value,"!=",true);
                        break;
                    case SwitchExpressionArmSyntax arm when arm.Parent is SwitchExpressionSyntax expr:
                        levels++;
                        if(arm.Pattern is ConstantPatternSyntax c)Compare(expr.GoverningExpression,c.Expression,"==",true);
                        if(arm.WhenClause!=null)Collect(arm.WhenClause.Condition,true);
                        break;
                    case ForStatementSyntax loop:
                        levels++;
                        if(loop.Condition is BinaryExpressionSyntax {Left:IdentifierNameSyntax index,Right:var limit} test &&
                           loop.Declaration?.Variables.FirstOrDefault(v=>v.Identifier.ValueText==index.Identifier.ValueText)?.Initializer?.Value is {} init &&
                           t.Model.GetConstantValue(init) is {Value:int start} && test.OperatorToken.Text=="<")
                            Add(limit,v=>v is int n && n>start,start+1);
                        break;
                    case ForEachStatementSyntax or DoStatementSyntax or WhileStatementSyntax or CatchClauseSyntax:levels++;break;
                }
            }
            if(levels<2 || constraints.Count==0 && mocks==null)continue;
            Variant? chain=mocks==null?null:new Variant("NestedMock");
            var names=new List<string>();
            foreach(var group in constraints.GroupBy(c=>c.Input.Ordinal).OrderByDescending(g=>g.Key))
            {
                var p=group.First().Input;
                bool collection=group.Any(c=>c.Element);
                var type=collection?Fixtures.Element(p.Type):p.Type;
                var domain=group.SelectMany(c=>Nearby(c.Boundary)).Concat(new object?[]{false,true,0,1,-1,"","sample",null}).Distinct();
                Value? chosen=null;
                foreach(var v in domain)
                {
                    if(!Compatible(type,v) || !group.All(c=>c.Accept(v)))continue;
                    string code=v==null?"null!":Literal(v);
                    if(type?.TypeKind==TypeKind.Enum)code="("+TypeName(type)+")"+code;
                    chosen=collection ? new((p.Type is IArrayTypeSymbol?"new "+TypeName(type!)+"[]":"new global::System.Collections.Generic.List<"+TypeName(type!)+">")+" { "+code+" }",new object?[]{v}) : new(code,v);
                    break;
                }
                if(chosen==null){chain=null;break;}
                chain=new("Nested",p.Ordinal,chosen,Other:chain,Choice:mocks);
                names.Add(p.Name+"="+chosen.Code);
            }
            if(chain!=null)
            {
                var name="With"+string.Join("And",names.AsEnumerable().Reverse().Select(n=>new string(n.Where(char.IsLetterOrDigit).ToArray())).Select(TestQuality.Pascal));
                var key=string.Join("|",names);
                chain=chain with {Choice=mocks};
                for(var mock=mocks;mock!=null;mock=mock.Next)key+="|"+mock.Site+"="+mock.Result;
                if(seen.Add(key))yield return chain with {Name=name};
                // Keep outer guard assignments while varying one constrained numeric input.
                foreach(var sample in samples.Where(s=>s.Boundary && s.Value?.Data is int &&
                    constraints.Any(c=>c.Input.Ordinal==s.Parameter && !c.Element && c.Accept(s.Value.Data))))
                {
                    Variant Replace(Variant node) => node.Parameter==sample.Parameter
                        ? node with {Value=sample.Value,Boundary=true}
                        : node.Other==null ? node : node with {Other=Replace(node.Other)};
                    if(seen.Add(key+"|edge|"+sample.Parameter+"="+sample.Value!.Code))
                        yield return Replace(chain) with {Name=name+"With"+TestQuality.Pascal(sample.Name)};
                }
                foreach(var decision in samples.Where(v=>v.Choice!=null && leaf.Span.Contains(v.Choice.Site)))
                    if(seen.Add(key+"|"+decision.Name+decision.Choice!.Site))
                        yield return chain with {Name=name+"_"+decision.Name,Choice=decision.Choice! with {Next=mocks}};
                if(leaf is ForEachStatementSyntax f && t.Model.GetSymbolInfo(f.Expression,ct).Symbol is IParameterSymbol input &&
                   Fixtures.Element(input.Type) is {} element && !constraints.Any(c=>c.Input.Ordinal==input.Ordinal))
                {
                    foreach(int n in new[]{0,1,2})
                    {
                        Value value;
                        try{value=Collection(input.Type,element,n);}catch(Review){continue;}
                        if(seen.Add(key+"|"+input.Ordinal+"#"+n))
                            yield return new(name+"Count"+n,input.Ordinal,value,Other:chain,Choice:mocks);
                    }
                }
            }
            void Add(ExpressionSyntax expr,Func<object?,bool> predicate,object? boundary)
            {
                var symbol=t.Model.GetSymbolInfo(expr,ct).Symbol;
                if(symbol is IParameterSymbol parameter && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol,t.Method))
                    constraints.Add(new(parameter,predicate,boundary));
                else if(symbol is ILocalSymbol local && leaf.Ancestors().OfType<ForEachStatementSyntax>().FirstOrDefault(f=>SymbolEqualityComparer.Default.Equals(t.Model.GetDeclaredSymbol(f,ct),local)) is {} loop &&
                    t.Model.GetSymbolInfo(loop.Expression,ct).Symbol is IParameterSymbol source)
                    constraints.Add(new(source,predicate,boundary,true));
            }
            void Compare(ExpressionSyntax variable,ExpressionSyntax literal,string op,bool desired)
            {
                if(t.Model.GetConstantValue(literal,ct) is not {HasValue:true} constant)return;
                Add(variable,v=>desired==(op switch {"=="=>Equals(v,constant.Value),"!="=>!Equals(v,constant.Value),
                    "<"=>v is int x && constant.Value is int y && x<y,">"=>v is int x && constant.Value is int y && x>y,
                    "<="=>v is int x && constant.Value is int y && x<=y,">="=>v is int x && constant.Value is int y && x>=y,_=>false}),constant.Value);
            }
            void Collect(ExpressionSyntax expr,bool desired)
            {
                switch(expr)
                {
                    case AwaitExpressionSyntax a:Collect(a.Expression,desired);break;
                    case InvocationExpressionSyntax call when t.Model.GetSymbolInfo(call,ct).Symbol is IMethodSymbol callee &&
                        Mockable(callee.ContainingType) && (callee.ReturnType.SpecialType==SpecialType.System_Boolean ||
                        Async(callee.ReturnType) && callee.ReturnType is INamedTypeSymbol {TypeArguments:[{SpecialType:SpecialType.System_Boolean}]}):
                        mocks=new Choice(call.SpanStart,desired,Next:mocks);break;
                    case ParenthesizedExpressionSyntax p:Collect(p.Expression,desired);break;
                    case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression):Collect(u.Operand,!desired);break;
                    case IdentifierNameSyntax:Add(expr,v=>Equals(v,desired),desired);break;
                    case BinaryExpressionSyntax b when desired && b.IsKind(SyntaxKind.LogicalAndExpression) || !desired && b.IsKind(SyntaxKind.LogicalOrExpression):
                        Collect(b.Left,desired);Collect(b.Right,desired);break;
                    case BinaryExpressionSyntax b when b.OperatorToken.Text is "==" or "!=" or ">" or ">=" or "<" or "<=":
                        Compare(b.Left,b.Right,b.OperatorToken.Text,desired);
                        Compare(b.Right,b.Left,b.OperatorToken.Text switch {">"=>"<","<"=>">",">="=>"<=","<="=>">=",var op=>op},desired);break;
                }
            }
        }
    }
    static IEnumerable<object?> Nearby(object? value)
    {
        yield return value;
        if(value is int n){if(n<int.MaxValue)yield return n+1;if(n>int.MinValue)yield return n-1;}
    }
    static bool Compatible(ITypeSymbol? type,object? v)=>type?.SpecialType switch
    {
        SpecialType.System_Boolean=>v is bool,SpecialType.System_String=>v is string or null,
        SpecialType.System_Int32=>v is int,_=>type?.TypeKind==TypeKind.Enum && v is int
    };
}
