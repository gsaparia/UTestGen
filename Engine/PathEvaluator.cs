using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;
internal sealed record TupleValues(object?[] Items);
internal sealed record HttpResult(string Type,int? Status=null,object? Payload=null,bool HasPayload=false,string? Action=null,ObjectProjection? Route=null,Dictionary<string,string>? ValidationErrors=null);
internal sealed record Stub(Proxy Receiver, IMethodSymbol Method, object? Result, ITypeSymbol? Error, string?[] Arguments, int Count = 1);
internal sealed record Choice(int Site, object? Result, ITypeSymbol? Error = null,Choice? Next=null);
internal sealed class Raised(ITypeSymbol type,ObjectProjection? projection=null) : Exception
{
    public ITypeSymbol Type => type;
    public ObjectProjection? Projection => projection;
}

internal sealed class Returned(object? value) : Exception
{
    public object? Value => value;
}

// Evaluate a small, side-effect-free subset of C#. Never execute the loaded assembly.
internal sealed partial class PathEvaluator(Target t, Dictionary<string, object?> variables, Choice? choice, CancellationToken token,int helperDepth=0)
{
    readonly Dictionary<string,string> validationErrors=[];
    public List<string> ConsoleLines {get;}=[];
    public List<Stub> Stubs { get; } = [];
    public Dictionary<(Proxy Receiver,string Access),string> PropertyValues { get; } = [];
    public Dictionary<string,int> UserClaims { get; } = [];
    internal Dictionary<(Proxy,string),string> ManualGetters {get;}=[];
    public List<string> Trace { get; } = [];

    sealed class LoopBreak : Exception;
    sealed class LoopContinue : Exception;
    Raised? caught;
    bool Iteration(StatementSyntax statement)
    {
        try { Statement(statement); }
        catch(LoopContinue) {}
        catch(LoopBreak) { return false; }
        return true;
    }
    readonly List<object?> yielded=[];
    internal object Self {get;}=new();
    int budget = 512;
    void Step()
    {
        token.ThrowIfCancellationRequested();
        if (--budget == 0)
            throw new Review("Loop or expression exceeded the analysis budget.");
    }

    Review Unknown(SyntaxNode n)
    {
        if(n.Parent is MemberAccessExpressionSyntax member && member.Expression==n && t.Model.GetSymbolInfo(member).Symbol is IPropertySymbol {IsStatic:true})
            n=member;
        var expression = string.Join(" ", n.ToString().Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        if(expression.Length>100)expression=expression[..97]+"...";
        if(n.Parent is MemberAccessExpressionSyntax access && access.Parent is InvocationExpressionSyntax inv && t.Model.GetSymbolInfo(n).Symbol is INamedTypeSymbol)n=inv;
        var symbol = t.Model.GetSymbolInfo(n).Symbol;
        string reason = symbol switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor } ctor => "Constructor modeling is unavailable for " + ctor.ContainingType.ToDisplayString(),
            IMethodSymbol call => "No modeled invocation for " + call.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            IPropertySymbol {Name:"UtcNow" or "Now",ContainingType.Name:"DateTime" or "DateTimeOffset"} clock => "Time-dependent result from "+clock.ToDisplayString()+" requires a controlled clock or an independently bounded time assertion",
            IPropertySymbol property => "No arranged value or getter model for " + property.ToDisplayString(),
            IFieldSymbol field => "No arranged value for field " + field.ToDisplayString(),
            _ => "The evaluator cannot derive a value for " + n.Kind()
        };
        var conditions=n.Ancestors().Reverse().Select(ancestor=>ancestor switch
        {
            IfStatementSyntax branch when !branch.Condition.Span.Contains(n.Span) => branch.Condition+" = "+branch.Statement.Span.Contains(n.Span),
            SwitchSectionSyntax section => string.Join(" or ",section.Labels.Select(label=>label.ToString().TrimEnd(':'))),
            ForEachStatementSyntax loop when loop.Statement.Span.Contains(n.Span) => "iterating "+loop.Expression,
            _ => null
        }).OfType<string>().ToArray();
        var path=conditions.Length==0?"":" Enclosing path: "+string.Join(" and ",conditions)+".";
        return new Review($"{reason} at line {n.GetLocation().GetLineSpan().StartLinePosition.Line+1}: `{expression}`."+path);
    }
    void Branch(SyntaxNode site, object? result) => Trace.Add(site.SpanStart + "=" + result);
    bool Filter(CatchFilterClauseSyntax condition)
    {
        bool matches=Bool(condition.FilterExpression);
        Branch(condition,matches);
        return matches;
    }
    bool Bool(ExpressionSyntax e) => Eval(e)is bool b ? b : throw Unknown(e);
    public object? Run()
    {
        try
        {
            if (t.Syntax is BaseMethodDeclarationSyntax m)
            {
                if (m.ExpressionBody != null)
                    return Eval(m.ExpressionBody.Expression);
                if (m.Body == null)
                    throw new Review("Member has no implementation body.");
                Statement(m.Body);
            }
            else if (t.Method.MethodKind != MethodKind.Constructor)
                throw Unknown(t.Syntax);
            return t.Syntax.DescendantNodes(n=>n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)).Any(n=>n is YieldStatementSyntax)?yielded.ToArray():null;
        }
        catch (Returned r)
        {
            return r.Value is CollectionState collection?collection.Items.ToArray():r.Value;
        }
    }

    void Statement(StatementSyntax s)
    {
        Step();
        switch (s)
        {
            case BlockSyntax b:
                foreach (var item in b.Statements)
                    Statement(item);
                break;
            case LocalDeclarationStatementSyntax l:
                foreach (var v in l.Declaration.Variables)
                    variables[v.Identifier.ValueText] = v.Initializer == null ? throw Unknown(v) : Eval(v.Initializer.Value);
                break;
            case IfStatementSyntax i:
                bool yes = Bool(i.Condition);
                Branch(i.Condition, yes);
                if (yes)
                    Statement(i.Statement);
                else if (i.Else != null)
                    Statement(i.Else.Statement);
                break;
            case YieldStatementSyntax {Expression:{} element}:yielded.Add(Eval(element));break;
            case YieldStatementSyntax:throw new Returned(yielded.ToArray());
            case ReturnStatementSyntax r:
                throw new Returned(r.Expression == null ? null : Eval(r.Expression));
            case ThrowStatementSyntax thr:
                Branch(thr,"throw");
                throw thr.Expression!=null ? Throw(thr.Expression) : caught??throw Unknown(thr);
            case BreakStatementSyntax jump:
                Branch(jump,"break");throw new LoopBreak();
            case ContinueStatementSyntax jump:
                Branch(jump,"continue");throw new LoopContinue();
            case ExpressionStatementSyntax e:
                Eval(e.Expression);
                break;
            case ForEachStatementSyntax f:
                var collection=Eval(f.Expression);
                if(collection==null)throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.NullReferenceException")!);
                if(collection is CollectionState list)collection=list.Items.ToArray();
                if(collection is not object?[] items)throw Unknown(f.Expression);
                int visited=0;
                try
                {
                    foreach(var item in items)
                    {
                        visited++;
                        variables[f.Identifier.ValueText]=item;
                        if(!Iteration(f.Statement))break;
                    }
                }
                finally { Branch(f,visited); }

                break;
            case WhileStatementSyntax w:
                int n = 0;
                try { while (Bool(w.Condition))
                {
                    Step();
                    n++;
                    if(!Iteration(w.Statement))break;
                }

                } finally { Branch(w,n); }
                break;
            case DoStatementSyntax d:
                int iterations=0;
                try { do { Step(); iterations++; if(!Iteration(d.Statement))break; } while(Bool(d.Condition)); }
                finally { Branch(d,iterations); }
                break;
            case ForStatementSyntax f:
                if (f.Declaration != null)
                    foreach (var v in f.Declaration.Variables)
                        variables[v.Identifier.ValueText] = v.Initializer == null ? throw Unknown(v) : Eval(v.Initializer.Value);
                foreach (var init in f.Initializers)
                    Eval(init);
                int count = 0;
                try { while (f.Condition == null || Bool(f.Condition))
                {
                    Step();
                    count++;
                    if(!Iteration(f.Statement))break;
                    foreach (var e in f.Incrementors)
                        Eval(e);
                }

                } finally { Branch(f,count); }
                break;
            case SwitchStatementSyntax sw:
                var key = Eval(sw.Expression);
                var section = sw.Sections.FirstOrDefault(sec => sec.Labels.Any(l => l is CaseSwitchLabelSyntax c && Equals(Eval(c.Value), key) || l is CasePatternSwitchLabelSyntax p && Match(key, p.Pattern) && (p.WhenClause == null || Bool(p.WhenClause.Condition)))) ?? sw.Sections.FirstOrDefault(sec => sec.Labels.Any(l => l is DefaultSwitchLabelSyntax));
                if (section != null)
                {
                    Branch(sw, section.SpanStart);
                    try { foreach(var st in section.Statements)Statement(st); }
                    catch(LoopBreak) {}
                }
                else Branch(sw,"unmatched");
                break;
            case TryStatementSyntax tr:
                try
                {
                    try
                    {
                        Statement(tr.Block);
                    }
                    catch (Raised ex)
                    {
                        var handler = tr.Catches.FirstOrDefault(c => (c.Declaration == null || t.Model.Compilation.ClassifyConversion(ex.Type, t.Model.GetTypeInfo(c.Declaration.Type).Type!).IsImplicit) && (c.Filter==null || Filter(c.Filter)));
                        if (handler == null)
                            throw;
                        Branch(handler, ex.Type.Name);
                        var prior=caught; caught=ex;
                        try { Statement(handler.Block); } finally { caught=prior; }
                    }
                }
                finally
                {
                    if (tr.Finally != null)
                        { Branch(tr.Finally,"finally"); Statement(tr.Finally.Block); }
                }

                break;
            case EmptyStatementSyntax:
                break;
            default:
                throw Unknown(s);
        }
    }

    Raised Throw(ExpressionSyntax e)
    {
        var type=t.Model.GetTypeInfo(e).Type ?? throw Unknown(e);
        var shape=e switch{
            BaseObjectCreationExpressionSyntax c=>ObjectProjection.Read(c,t.Model,Eval),
            InvocationExpressionSyntax i=>ObjectProjection.Factory(t,i,Eval), _=>null};
        if (shape==null && type.ToDisplayString()=="System.InvalidOperationException" &&
            e is BaseObjectCreationExpressionSyntax {ArgumentList.Arguments:[var arg]} &&
            t.Model.GetConstantValue(arg.Expression) is {HasValue:true,Value:string message})
            shape=new(type,new() { ["Message"]=message });
        return new Raised(type,shape);
    }
    bool BindInt(string name,object? value)
    {
        if(value is not int number)return false;
        variables[name]=number;
        return true;
    }
    bool Match(object? value, PatternSyntax pattern) => pattern switch
    {
        DiscardPatternSyntax => true,
        RecursivePatternSyntax {Type:null,PositionalPatternClause:null,Designation:null,PropertyPatternClause:{} properties} =>
            value!=null && properties.Subpatterns.All(p=>p.NameColon!=null && Match(Property(value,p.NameColon.Name.Identifier.ValueText,p),p.Pattern)),
        DeclarationPatternSyntax when value==null => false,
        DeclarationPatternSyntax {Designation:SingleVariableDesignationSyntax d} p when t.Model.GetTypeInfo(p.Type).Type?.SpecialType==SpecialType.System_Int32 =>
            BindInt(d.Identifier.ValueText,value),
        DeclarationPatternSyntax declaration=>MatchDeclaration(value,declaration),
        TypePatternSyntax type=>IsType(value,type.Type),
        RecursivePatternSyntax {Type:{} type,PropertyPatternClause:{} props,Designation:null}=>IsType(value,type) && props.Subpatterns.All(p=>p.NameColon!=null && Match(Property(value,p.NameColon.Name.Identifier.ValueText,p),p.Pattern)),
        BinaryPatternSyntax b when b.IsKind(SyntaxKind.OrPattern) => Match(value,b.Left) || Match(value,b.Right),
        BinaryPatternSyntax b when b.IsKind(SyntaxKind.AndPattern) => Match(value,b.Left) && Match(value,b.Right),
        ParenthesizedPatternSyntax p => Match(value,p.Pattern),
        RecursivePatternSyntax { Type:null, PropertyPatternClause:null, Designation:null, PositionalPatternClause:{} pos } when value is TupleValues tuple =>
            pos.Subpatterns.Count==tuple.Items.Length && pos.Subpatterns.Select((p,i)=>Match(tuple.Items[i],p.Pattern)).All(x=>x),
        ConstantPatternSyntax c => Equals(value, Eval(c.Expression)),
        RelationalPatternSyntax p => Compare(value, Eval(p.Expression), p.OperatorToken.Text),
        UnaryPatternSyntax u when u.IsKind(SyntaxKind.NotPattern) => !Match(value, u.Pattern),
        _ => throw Unknown(pattern)};
    static bool Compare(object? a, object? b, string op)
    {
        if (a is not IConvertible || b is not IConvertible || a is string or bool || b is string or bool)
            throw new Review("Review comparison operands.");
        decimal x = Convert.ToDecimal(a), y = Convert.ToDecimal(b);
        return op switch
        {
            "<" => x < y,
            "<=" => x <= y,
            ">" => x > y,
            ">=" => x >= y,
            _ => throw new Review("Review comparison operator.")};
    }

    object? Eval(ExpressionSyntax e)
    {
        Step();
        if (e is DefaultExpressionSyntax || e.IsKind(SyntaxKind.DefaultLiteralExpression))
        {
            var type = t.Model.GetTypeInfo(e).ConvertedType;
            if (type is ITypeParameterSymbol parameter)
            {
                var arguments = parameter.TypeParameterKind == TypeParameterKind.Method
                    ? t.Method.TypeArguments : t.Method.ContainingType.TypeArguments;
                if (parameter.Ordinal < arguments.Length) type = arguments[parameter.Ordinal];
            }
            if (type?.IsReferenceType == true || type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                return null;
            var runtime = FrameworkValues.RuntimeType(type);
            if (runtime != null && (runtime.IsPrimitive || runtime == typeof(decimal)))
                return Array.CreateInstance(runtime, 1).GetValue(0);
        }
        var constant = t.Model.GetConstantValue(e);
        if (constant.HasValue)
            return constant.Value;
        switch (e)
        {
            case AnonymousObjectCreationExpressionSyntax anonymous:
                var shape = new Dictionary<string, object?>();
                foreach (var field in anonymous.Initializers)
                {
                    var fieldName = field.NameEquals?.Name.Identifier.ValueText ??
                        (t.Model.GetSymbolInfo(field.Expression).Symbol?.Name);
                    var fieldValue = Eval(field.Expression);
                    if (fieldName == null || fieldValue is not (null or string or int or bool or long or decimal))
                        throw Unknown(field);
                    shape[fieldName] = fieldValue;
                }
                if (shape.Count == 0) throw Unknown(anonymous);
                return new ObjectProjection(t.Model.GetTypeInfo(anonymous).Type!, shape);
            case ThisExpressionSyntax:return Self;
            case TypeOfExpressionSyntax typeOf:
                var denoted=ClosedType(typeOf.Type)??throw Unknown(e);
                return (object?)FrameworkValues.RuntimeType(denoted)??new SymbolType(denoted);
            case CastExpressionSyntax cast:return Cast(cast);
            case InterpolatedStringExpressionSyntax text when text.Contents.All(n=>n is InterpolatedStringTextSyntax or InterpolationSyntax {FormatClause:null,AlignmentClause:null}):
                return string.Concat(text.Contents.Select(n=>n is InterpolatedStringTextSyntax literal?literal.TextToken.ValueText:Eval(((InterpolationSyntax)n).Expression) switch {null=>"",string str=>str,int number=>number.ToString(),_=>throw Unknown(e)}));
            case IdentifierNameSyntax id when variables.TryGetValue(id.Identifier.ValueText, out var val):
                return val;
            case IdentifierNameSyntax identifier when TryReadClaim(identifier,out var claimValue):
                return claimValue;
            case ParenthesizedExpressionSyntax p:
                return Eval(p.Expression);
            case AwaitExpressionSyntax a:
                return Eval(a.Expression);
            case ThrowExpressionSyntax th:
                Branch(th,"throw");throw Throw(th.Expression);
            case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression):
                return !Bool(u.Operand);
            case PrefixUnaryExpressionSyntax u when u.Operand is IdentifierNameSyntax ident && Eval(ident) is int prior && u.OperatorToken.Text is "++" or "--":
                return variables[ident.Identifier.ValueText]=u.OperatorToken.Text=="++"?prior+1:prior-1;
            case PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return Eval(p.Operand);
            case PostfixUnaryExpressionSyntax p when p.Operand is IdentifierNameSyntax id && Eval(id)is int old:
                variables[id.Identifier.ValueText] = p.OperatorToken.Text == "++" ? old + 1 : old - 1;
                return old;
            case AssignmentExpressionSyntax a:
            {
                var rhs = Eval(a.Right);
                var name = a.Left is IdentifierNameSyntax i ? i.Identifier.ValueText : a.Left is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m ? m.Name.Identifier.ValueText : throw Unknown(a);
                if (a.IsKind(SyntaxKind.AddAssignmentExpression) && variables.GetValueOrDefault(name)is int left && rhs is int right)
                    rhs = left + right;
                else if (!a.IsKind(SyntaxKind.SimpleAssignmentExpression))
                    throw Unknown(a);
                return variables[name] = rhs;
            }

            case BaseObjectCreationExpressionSyntax c: return Create(c);
            case ImplicitArrayCreationExpressionSyntax implicitArray when implicitArray.Commas.Count==0:
                return implicitArray.Initializer.Expressions.Select(Eval).ToArray();
            case IdentifierNameSyntax or MemberAccessExpressionSyntax when t.Model.GetSymbolInfo(e).Symbol is IFieldSymbol {IsStatic:true,IsReadOnly:true} field &&
                field.ContainingType.StaticConstructors.All(c=>c.IsImplicitlyDeclared) &&
                field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax {Initializer.Value:BaseObjectCreationExpressionSyntax initializer} &&
                t.Model.Compilation.ContainsSyntaxTree(initializer.SyntaxTree):
                var sampleModel=t.Model.Compilation.GetSemanticModel(initializer.SyntaxTree);
                return ObjectProjection.Read(initializer,sampleModel,x=>sampleModel.GetConstantValue(x) is {HasValue:true} constantValue?constantValue.Value:throw Unknown(e))??throw Unknown(e);
            case ArrayCreationExpressionSyntax {Initializer:null,Type.RankSpecifiers:[var rank]} when rank.Sizes is [var size] && Eval(size) is 0:
                return Array.Empty<object?>();
            case TupleExpressionSyntax tuple: return new TupleValues(tuple.Arguments.Select(a=>Eval(a.Expression)).ToArray());
            case IsPatternExpressionSyntax p:
                return Match(Eval(p.Expression), p.Pattern);
            case ConditionalExpressionSyntax c:
                var test = Bool(c.Condition);
                Branch(c, test);
                return Eval(test ? c.WhenTrue : c.WhenFalse);
            case ConditionalAccessExpressionSyntax c:
                var receiver = Eval(c.Expression);
                Branch(c, receiver == null);
                if (receiver == null)
                    return null;
                if(receiver is string str && c.WhenNotNull is InvocationExpressionSyntax {ArgumentList.Arguments.Count:0,Expression:MemberBindingExpressionSyntax mb})
                    return StringCall(str,mb.Name.Identifier.ValueText,c);
                if (c.WhenNotNull is MemberBindingExpressionSyntax binding)
                    return Property(receiver, binding.Name.Identifier.ValueText, binding);
                var previousReceiver=conditionalReceiver;
                conditionalReceiver=receiver;
                try { return Eval(c.WhenNotNull); }
                finally { conditionalReceiver=previousReceiver; }
            case MemberBindingExpressionSyntax bindingAccess:
                return Property(conditionalReceiver,bindingAccess.Name.Identifier.ValueText,bindingAccess);
            case QueryExpressionSyntax q when Eval(q.FromClause.Expression)is object? [] source:
                if (q.Body.Continuation != null || q.Body.SelectOrGroup is not SelectClauseSyntax select || q.Body.Clauses.Any(c => c is not WhereClauseSyntax))
                    throw Unknown(q);
                var results = new List<object?>();
                Branch(q, source.Length);
                foreach (var item in source)
                {
                    variables[q.FromClause.Identifier.ValueText] = item;
                    if (q.Body.Clauses.OfType<WhereClauseSyntax>().All(c => Bool(c.Condition)))
                        results.Add(Eval(select.Expression));
                }

                return results.ToArray();
            case SwitchExpressionSyntax sw:
                var value = Eval(sw.GoverningExpression);
                foreach (var arm in sw.Arms)
                    if (Match(value, arm.Pattern) && (arm.WhenClause == null || Bool(arm.WhenClause.Condition)))
                    {
                        Branch(sw, arm.SpanStart);
                        return Eval(arm.Expression);
                    }

                throw Unknown(sw);
            case MemberAccessExpressionSyntax m when m.Expression is ThisExpressionSyntax && variables.ContainsKey(m.Name.Identifier.ValueText):
                return variables[m.Name.Identifier.ValueText];
            case MemberAccessExpressionSyntax completed when t.Model.GetSymbolInfo(completed).Symbol is IPropertySymbol {Name:"CompletedTask",IsStatic:true} task &&
                task.ContainingType.ToDisplayString()=="System.Threading.Tasks.Task":return null;
            case MemberAccessExpressionSyntax m:
                return Property(Eval(m.Expression), m.Name.Identifier.ValueText, m);
            case ElementAccessExpressionSyntax setting when t.Model.GetSymbolInfo(setting).Symbol is IPropertySymbol key &&
                key.ContainingType.ToDisplayString()=="Microsoft.Extensions.Configuration.IConfiguration" &&
                Eval(setting.Expression) is Proxy config && Eval(setting.ArgumentList.Arguments.Single().Expression) is string settingName:
                PropertyValues[(config,"["+Fixtures.Literal(settingName)+"]")]="(string?)null";
                return null;
            case ElementAccessExpressionSyntax ix when Eval(ix.Expression)is object? [] arr && Eval(ix.ArgumentList.Arguments.Single().Expression)is int pos && pos >= 0 && pos < arr.Length:
                return arr[pos];
            case InvocationExpressionSyntax call:
                return Invoke(call);
            case BinaryExpressionSyntax b:
            {
                var a = Eval(b.Left);
                string op = b.OperatorToken.Text;
                if(op=="is" && b.Right is TypeSyntax tested)return IsType(a,tested);
                if(op=="as" && b.Right is TypeSyntax desired)return IsType(a,desired)?a:null;
                if (op == "??")
                {
                    Branch(b, a == null);
                    return a ?? Eval(b.Right);
                }

                if (op == "&&" && a is bool andLeft)
                    { Branch(b,andLeft); return andLeft && Bool(b.Right); }
                if (op == "||" && a is bool orLeft)
                    { Branch(b,orLeft); return orLeft || Bool(b.Right); }
                var other = Eval(b.Right);
                if (a is Instance && other is Instance)
                    throw Unknown(b);
                if (t.Model.GetTypeInfo(b).Type?.SpecialType==SpecialType.System_Decimal && op is "+" or "-" or "*" &&
                    a is decimal or int or long && other is decimal or int or long)
                {
                    var left=Convert.ToDecimal(a);
                    var right=Convert.ToDecimal(other);
                    return op switch { "+"=>left+right, "-"=>left-right, _=>left*right };
                }
                return op switch
                {
                    "==" => Equals(a, other),
                    "!=" => !Equals(a, other),
                    "<" or ">" or "<=" or ">=" => Compare(a, other, op),
                    "+" when t.Model.GetTypeInfo(b).Type?.SpecialType==SpecialType.System_String && a is null or string && other is null or string => (string?)a+(string?)other,
                    "+" when a is int x && other is int y => x + y,
                    "-" when a is int x && other is int y => x - y,
                    "*" when a is int x && other is int y => x * y,
                    "/" or "%" when a is int && other is 0 => throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.DivideByZeroException")!),
                    "/" when a is int x && other is int y => x/y,
                    "%" when a is int x && other is int y => x%y,
                    _ => throw Unknown(b)};
            }

            default:
                throw Unknown(e);
        }
    }

    bool TryReadClaim(IdentifierNameSyntax identifier,out int value)
    {
        value=0;
        if(t.Model.GetSymbolInfo(identifier).Symbol is not IPropertySymbol property ||
           property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is not PropertyDeclarationSyntax {ExpressionBody.Expression:InvocationExpressionSyntax parse})return false;
        var model=t.Model.Compilation.GetSemanticModel(parse.SyntaxTree);
        if(model.GetSymbolInfo(parse).Symbol is not IMethodSymbol {Name:"Parse",ContainingType.SpecialType:SpecialType.System_Int32} ||
           parse.ArgumentList.Arguments.FirstOrDefault()?.Expression is not MemberAccessExpressionSyntax {Name.Identifier.ValueText:"Value"} access)return false;
        var receiver=access.Expression is PostfixUnaryExpressionSyntax postfix ? postfix.Operand : access.Expression;
        if(receiver is not InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax {Expression:IdentifierNameSyntax user},ArgumentList.Arguments:[var key]} call ||
           model.GetSymbolInfo(user).Symbol is not IPropertySymbol {Name:"User"} principal || principal.ContainingType.ToDisplayString()!="Microsoft.AspNetCore.Mvc.ControllerBase" ||
           model.GetSymbolInfo(call).Symbol is not IMethodSymbol {Name:"FindFirst"} lookup || lookup.ContainingType.ToDisplayString()!="System.Security.Claims.ClaimsPrincipal" ||
           model.GetConstantValue(key.Expression) is not {Value:string claim})return false;
        if(!UserClaims.TryGetValue(claim,out value))UserClaims[claim]=value=47+UserClaims.Count;
        return true;
    }
    object? conditionalReceiver;
    object? Property(object? value, string name, SyntaxNode site) => (name, value) switch
    {
        (_,Proxy proxy) when t.Model.GetSymbolInfo(site).Symbol is IPropertySymbol {GetMethod:{} getter} property &&
            (getter.IsVirtual || getter.IsAbstract || property.ContainingType.TypeKind==TypeKind.Interface)=>ArrangeGetter(proxy,property,site),
        (_,null) when t.Model.GetSymbolInfo(site).Symbol is IPropertySymbol {IsStatic:false} prop && prop.ContainingType.OriginalDefinition.SpecialType!=SpecialType.System_Nullable_T=>throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.NullReferenceException")!),
        ("Value",_) when t.Model.GetSymbolInfo(site).Symbol is IPropertySymbol nullable && nullable.ContainingType.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T=>
            value??throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.InvalidOperationException")!),
        (_,ObjectProjection projection) when projection.Properties.TryGetValue(name,out var projected)=>projected,
        (_, Instance { Members: { } members })when members.ContainsKey(name) => members[name],
        (_,TupleValues tuple) when name.StartsWith("Item") && int.TryParse(name.AsSpan(4),out var index) && index>0 && index<=tuple.Items.Length=>tuple.Items[index-1],
        ("Count",CollectionState list)=>list.Items.Count,
        ("Name",SymbolType token)=>token.Type.MetadataName,
        ("IsGenericType",SymbolType token)=>token.Type is INamedTypeSymbol {IsGenericType:true},
        ("Name",System.Reflection.MemberInfo m)=>m.Name,
        ("DeclaringType",System.Reflection.MemberInfo m)=>m.DeclaringType,
        ("IsDynamic",System.Reflection.Assembly assembly)=>assembly.IsDynamic,
        ("IsValueType",Type reflected)=>reflected.IsValueType,
        ("IsArray",Type reflected)=>reflected.IsArray,
        ("BaseType",Type reflected)=>reflected.BaseType,
        ("Assembly",Type reflected)=>reflected.Assembly,
        ("SetMethod",System.Reflection.PropertyInfo property)=>property.SetMethod,
        ("GetMethod",System.Reflection.PropertyInfo property)=>property.GetMethod,
        ("Parameters",System.Linq.Expressions.LambdaExpression lambda)=>lambda.Parameters.Cast<object?>().ToArray(),
        ("IsGenericType",Type type)=>type.IsGenericType,
        ("IsGenericTypeDefinition",Type type)=>type.IsGenericTypeDefinition,
        ("IsInterface",Type type)=>type.IsInterface,
        ("PropertyType",System.Reflection.PropertyInfo p)=>p.PropertyType,
        ("Type",System.Linq.Expressions.Expression expr)=>expr.Type,
        ("NodeType",System.Linq.Expressions.Expression expr)=>(int)expr.NodeType,
        ("Count" or "Length", object? [] a) => a.Length,
        ("Length", string s) => s.Length,
        _ => throw Unknown(site)};
    object? ArrangeGetter(Proxy proxy,IPropertySymbol property,SyntaxNode site)
    {
        var sample=Fixtures.Make(property.Type);
        if(property.Type.SpecialType==SpecialType.System_Boolean && choice?.Site==site.SpanStart)
            sample=new Value("false",false);
        var key=(proxy,"."+Fixtures.Id(property.Name));
        if(PropertyValues.TryGetValue(key,out var old) && old!=sample.Code)throw Unknown(site);
        PropertyValues[key]=sample.Code;
        ManualGetters[key]=ManualFake.PropertySlot(property);
        return sample.Data;
    }
    string StringCall(string receiver,string method,SyntaxNode site)=>method switch{
        "Trim"=>receiver.Trim(),"ToLowerInvariant"=>receiver.ToLowerInvariant(),"ToUpperInvariant"=>receiver.ToUpperInvariant(),_=>throw Unknown(site)};
    object? Invoke(InvocationExpressionSyntax call)
    {
        var m = t.Model.GetSymbolInfo(call).Symbol as IMethodSymbol ?? throw Unknown(call);
        var args = call.ArgumentList.Arguments;
        // C# evaluates arguments before checking the receiver of an instance call.
        if (!m.IsStatic && m.ReducedFrom == null && m.ContainingType.IsReferenceType &&
            call.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax directReceiver } &&
            variables.TryGetValue(directReceiver.Identifier.ValueText, out var receiverValue) && receiverValue == null)
        {
            foreach (var argument in args) Eval(argument.Expression);
            throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.NullReferenceException")!);
        }
        if(m.ContainingType.ToDisplayString()=="System.Console" && m.Name=="WriteLine" && helperDepth==0 &&
            t.Method.ReturnsVoid && m.Parameters is [{Type.SpecialType:SpecialType.System_String}] && args.Count==1)
        {
            var line=Eval(args[0].Expression);
            if(line is not (null or string))throw Unknown(call);
            ConsoleLines.Add((string?)line??"");
            return null;
        }
        bool ModelState(ExpressionSyntax e)=>t.Model.GetSymbolInfo(e).Symbol is IPropertySymbol {Name:"ModelState",ContainingType.Name:"ControllerBase"} state && state.ContainingNamespace.ToDisplayString()=="Microsoft.AspNetCore.Mvc";
        if(m.Name=="AddModelError" && m.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary" &&
            call.Expression is MemberAccessExpressionSyntax addError && ModelState(addError.Expression) && args.Count==2 &&
            Eval(args[0].Expression) is string errorKey && Eval(args[1].Expression) is string message)
        { if(!validationErrors.TryAdd(errorKey,message))throw Unknown(call); return null; }
        if(m.Name=="ValidationProblem" && m.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Mvc.ControllerBase" &&
            args.Count==1 && ModelState(args[0].Expression) && validationErrors.Count>0)
            return new HttpResult("global::Microsoft.AspNetCore.Mvc.BadRequestObjectResult",400,ValidationErrors:new(validationErrors));
        if(m.Name=="CreatedAtAction" && m.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Mvc.ControllerBase" &&
            args.Count==3 && args.All(a=>a.NameColon==null) && Eval(args[0].Expression) is string action &&
            Eval(args[1].Expression) is ObjectProjection route && route.Properties.Values.All(v=>v is null or int or string or bool))
            return new HttpResult(Fixtures.TypeName(m.ReturnType),201,Eval(args[2].Expression),true,action,route);
        if(TryFrameworkCall(m,call,out var modeled))return modeled;
        if (m.ContainingType.SpecialType == SpecialType.System_Decimal && m.Name == "Round" &&
            m.Parameters is [{Type.SpecialType:SpecialType.System_Decimal}, {Type.SpecialType:SpecialType.System_Int32}] &&
            args.All(a=>a.NameColon==null) && Eval(args[0].Expression) is decimal amount && Eval(args[1].Expression) is int digits)
        {
            if (digits is < 0 or > 28) throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!);
            return decimal.Round(amount, digits);
        }
        if (m.ContainingType.SpecialType == SpecialType.System_Enum && m.Name == "IsDefined" &&
            m.TypeArguments is [INamedTypeSymbol {TypeKind:TypeKind.Enum} enumeration] && args.Count == 1)
        {
            var value = Eval(args[0].Expression);
            if (value is Instance || value == null) throw Unknown(call);
            return enumeration.GetMembers().OfType<IFieldSymbol>().Any(f=>f.HasConstantValue && Equals(f.ConstantValue,value));
        }
        if(args.Count==1 && m.IsStatic && m.ContainingType.ToDisplayString()=="System.Convert" && m.Name=="ToHexString" && Eval(args[0].Expression) is byte[] bytes)
            return Convert.ToHexString(bytes);
        if(args.Count==1 && m.IsStatic && m.ContainingType.ToDisplayString()=="System.Security.Cryptography.SHA256" && m.Name=="HashData" && Eval(args[0].Expression) is byte[] data)
            return System.Security.Cryptography.SHA256.HashData(data);
        if(args.Count==1 && m.ContainingType.ToDisplayString()=="System.Text.Encoding" && m.Name=="GetBytes" &&
           call.Expression is MemberAccessExpressionSyntax get && t.Model.GetSymbolInfo(get.Expression).Symbol is IPropertySymbol {IsStatic:true,Name:"UTF8"} &&
           Eval(args[0].Expression) is string plain)return System.Text.Encoding.UTF8.GetBytes(plain);
        if (m.ContainingType.ToDisplayString()is "System.ArgumentNullException" or "System.ArgumentException" or "System.ArgumentOutOfRangeException" && args.Count > 0)
        {
            var val = Eval(args[0].Expression);
            bool fail = m.Name switch
            {
                "ThrowIfNull" => val == null,
                "ThrowIfNullOrEmpty" => val == null || val is "",
                "ThrowIfNegative" => val is int x && x < 0,
                "ThrowIfZero" => Equals(val, 0),
                _ => throw Unknown(call)};
            Branch(call, fail);
            if (fail)
            {
                var error=val == null && m.Name=="ThrowIfNullOrEmpty"?t.Model.Compilation.GetTypeByMetadataName("System.ArgumentNullException")!:m.ContainingType;
                var operation=t.Model.GetOperation(call) as Microsoft.CodeAnalysis.Operations.IInvocationOperation;
                var name=operation?.Arguments.FirstOrDefault(a=>a.Parameter?.Name=="paramName");
                var shape=name?.Value.ConstantValue is {Value:string parameter}
                    ? new ObjectProjection(error,new(){{"ParamName",parameter}}) : null;
                throw new Raised(error,shape);
            }
            return null;
        }

        if (m.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Mvc.ControllerBase" &&
            m.Name is "StatusCode" or "Ok" or "NotFound" or "BadRequest" or "NoContent" or "Unauthorized" or "Conflict" or "UnprocessableEntity")
        {
            var values=args.Select(argument=>Eval(argument.Expression)).ToArray();
            bool hasBody=m.Parameters.LastOrDefault()?.Type.SpecialType==SpecialType.System_Object;
            return new HttpResult(Fixtures.TypeName(m.ReturnType),m.Name=="StatusCode" && t.Model.GetConstantValue(args[0].Expression).Value is int status ? status : null,hasBody ? values.Last() : null,hasBody);
        }
        if(m.ContainingType.SpecialType==SpecialType.System_Decimal && m.Name=="ToInt64" && args.Count==1 && Eval(args[0].Expression) is decimal number)
            return decimal.ToInt64(number);
        if (m.ContainingType.ToDisplayString() == "System.Threading.Tasks.Task" && m.Name == "FromResult")
            return Eval(args[0].Expression);
        if (m.ContainingType.SpecialType == SpecialType.System_String && m.Name is "IsNullOrEmpty" or "IsNullOrWhiteSpace")
        {
            var str = (string? )Eval(args[0].Expression);
            return m.Name == "IsNullOrEmpty" ? string.IsNullOrEmpty(str) : string.IsNullOrWhiteSpace(str);
        }

        var definition=m.ReducedFrom??m;
        bool ownInstance=!m.IsStatic && (call.Expression is IdentifierNameSyntax or GenericNameSyntax || call.Expression is MemberAccessExpressionSyntax {Expression:ThisExpressionSyntax});
        if(helperDepth<6 && (definition.IsStatic || ownInstance && !m.IsVirtual && !m.IsAbstract) && !definition.ReturnsVoid &&
            definition.Parameters.All(p=>p.RefKind==RefKind.None) &&
            definition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is MethodDeclarationSyntax decl &&
            t.Model.Compilation.ContainsSyntaxTree(decl.SyntaxTree) && !decl.DescendantNodes().Any(n=>n is AssignmentExpressionSyntax or YieldStatementSyntax) &&
            t.Model.GetOperation(call) is Microsoft.CodeAnalysis.Operations.IInvocationOperation helperCall)
        {
            var locals=ownInstance?new Dictionary<string,object?>(variables):new Dictionary<string,object?>();
            foreach(var arg in helperCall.Arguments)
            {
                if(arg.Parameter==null)throw Unknown(call);
                if(arg.Value.ConstantValue.HasValue)locals[arg.Parameter.Name]=arg.Value.ConstantValue.Value;
                else if(arg.IsImplicit && arg.Value is Microsoft.CodeAnalysis.Operations.IArrayCreationOperation {Initializer:{} init})
                    locals[arg.Parameter.Name]=init.ElementValues.Select(element=>element.Syntax is ExpressionSyntax expr?Eval(expr):throw Unknown(call)).ToArray();
                else if(arg.Value.Syntax is ExpressionSyntax expression && expression!=call)locals[arg.Parameter.Name]=Eval(expression);
                else throw Unknown(call);
            }
            var helper=new PathEvaluator(new Target(definition,decl,t.Model.Compilation.GetSemanticModel(decl.SyntaxTree),t.Project),locals,null,token,helperDepth+1);
            try{return helper.Run();}
            finally{foreach(var pair in helper.validationErrors)if(!validationErrors.TryAdd(pair.Key,pair.Value))throw Unknown(call); if(helper.Stubs.Count!=0 || helper.PropertyValues.Count!=0 || helper.UserClaims.Count!=0)throw Unknown(call);}
        }
        if (call.Expression is MemberAccessExpressionSyntax member)
        {
            var receiver = Eval(member.Expression);
            if(receiver is CollectionState list && m.ContainingType.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.HashSet<T>" or "System.Collections.Generic.List<T>")
            {
                if(m.Name=="Add" && args.Count==1)return list.Add(Eval(args[0].Expression));
                if(m.Name=="Contains" && args.Count==1)return list.Items.Contains(Eval(args[0].Expression));
                if(m.Name=="Clear" && args.Count==0){list.Items.Clear();return null;}
            }
            if (receiver is Proxy environment && m.Name=="IsDevelopment" &&
                m.ContainingType.ToDisplayString()=="Microsoft.Extensions.Hosting.HostEnvironmentEnvExtensions")
            {
                PropertyValues[(environment,".EnvironmentName")]="\"Production\"";
                return false;
            }
            if(receiver==null && !m.IsStatic && m.ContainingType.SpecialType==SpecialType.System_String)
                throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.NullReferenceException")!);
            if (receiver is decimal money && m.Name=="ToString" && args.Count==1 &&
                m.ContainingType.SpecialType==SpecialType.System_Decimal && Eval(args[0].Expression) is string format &&
                System.Text.RegularExpressions.Regex.IsMatch(format,@"^0(\.0{1,8})?$"))
            {
                var fixedText=money.ToString(format,System.Globalization.CultureInfo.InvariantCulture);
                // Localize the independent literal using the culture of the executing test.
                var literal=Fixtures.Literal(fixedText.TrimStart('-'));
                var localized=literal+".Replace(\".\", global::System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator)";
                return new RuntimeExpectation((fixedText.StartsWith('-')?"global::System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NegativeSign + ":"")+localized,"ReturnsFormattedAmount");
            }
            if (receiver is string separated && m.Name=="Split" && m.ContainingType.SpecialType==SpecialType.System_String &&
                m.Parameters is [{Type.SpecialType:SpecialType.System_Char}, {HasExplicitDefaultValue:true}] && args.Count==1 &&
                Eval(args[0].Expression) is char delimiter)
                return separated.Split(delimiter).Cast<object?>().ToArray();
            if (receiver is string splitText && m.ContainingType.SpecialType == SpecialType.System_String && m.Name=="Split" &&
                m.Parameters is [{Type.SpecialType:SpecialType.System_Char},var optionsParameter] &&
                optionsParameter.Type.ToDisplayString()=="System.StringSplitOptions" && args.Count==2 && args.All(a=>a.NameColon==null) &&
                Eval(args[0].Expression) is char separator && Eval(args[1].Expression) is int flags && (flags & ~3)==0)
                return splitText.Split(separator,(StringSplitOptions)flags).Cast<object?>().ToArray();
            if (receiver is string inputText && m.ContainingType.ToDisplayString()=="System.Linq.Enumerable" &&
                m.Name=="Any" && args.Count==1 && t.Model.GetSymbolInfo(args[0].Expression).Symbol is IMethodSymbol predicate &&
                predicate.ContainingType.SpecialType==SpecialType.System_Char && predicate.Parameters is [{Type.SpecialType:SpecialType.System_Char}])
                return predicate.Name switch { "IsControl"=>inputText.Any(char.IsControl), "IsDigit"=>inputText.Any(char.IsDigit),
                    "IsWhiteSpace"=>inputText.Any(char.IsWhiteSpace), _=>throw Unknown(call) };
            if (receiver is string characters && m.ContainingType.SpecialType == SpecialType.System_String &&
                m.Name == "Contains" && m.Parameters is [{Type.SpecialType:SpecialType.System_Char}] && Eval(args[0].Expression) is char ch)
                return characters.Contains(ch);
            if(receiver is string input && m.ContainingType.SpecialType==SpecialType.System_String && args.Count==2 &&
               m.Parameters[1].Type.ToDisplayString()=="System.StringComparison" && Eval(args[1].Expression) is int comparison &&
               (StringComparison)comparison is StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase && Eval(args[0].Expression) is string term)
                return m.Name switch {"StartsWith"=>input.StartsWith(term,(StringComparison)comparison),"EndsWith"=>input.EndsWith(term,(StringComparison)comparison),
                    "Contains"=>input.Contains(term,(StringComparison)comparison),_=>throw Unknown(call)};
            if(receiver is string text && args.Count==0 && m.ContainingType.SpecialType==SpecialType.System_String)return StringCall(text,m.Name,call);
            if(receiver==null && m.ReducedFrom!=null && m.ContainingType.ToDisplayString() is "System.Linq.Queryable" or "System.Linq.Enumerable")
                throw new Raised(t.Model.Compilation.GetTypeByMetadataName("System.ArgumentNullException")!);
            if(m.ContainingType.ToDisplayString()=="System.Linq.Enumerable" && receiver is object?[] sequence && m.Name=="Distinct" && args.Count==0)
                return sequence.Distinct().ToArray();
            if(m.ContainingType.ToDisplayString()=="System.Linq.Enumerable" && receiver is object?[] leftItems &&
                m.Name=="Concat" && args.Count==1 && Eval(args[0].Expression) is object?[] rightItems)
                return leftItems.Concat(rightItems).ToArray();
            if(receiver is QuerySample sample)receiver=sample.Items;
            if (receiver is object? [] items && m.ContainingType.ToDisplayString() is "System.Linq.Enumerable" or "System.Linq.Queryable")
            {
                Branch(call, items.Length);
                if (args.Count == 0)
                    return m.Name switch
                    {
                        "Any" => items.Length != 0,
                        "Count" => items.Length,
                        "First" when items.Length > 0 => items[0],
                        "Sum" => items.Cast<int>().Sum(),
                        "ToList" or "ToArray" => items,
                        _ => throw Unknown(call)};
                if(m.Name=="Select" && args.Count==1 && helperDepth<6 && t.Model.GetSymbolInfo(args[0].Expression).Symbol is IMethodSymbol
                    {IsStatic:true,Parameters:[var parameter]} selector && selector.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is MethodDeclarationSyntax
                    {ExpressionBody:{} expressionBody} declaration && t.Model.Compilation.ContainsSyntaxTree(declaration.SyntaxTree) &&
                    !expressionBody.DescendantNodes().Any(n=>n is InvocationExpressionSyntax or AssignmentExpressionSyntax))
                {
                    var projectionTarget=new Target(selector,declaration,t.Model.Compilation.GetSemanticModel(declaration.SyntaxTree),t.Project);
                    return items.Select(item=>new PathEvaluator(projectionTarget,new(){[parameter.Name]=item},null,token,helperDepth+1).Run()).ToArray();
                }
                if (args.Count == 1 && args[0].Expression is SimpleLambdaExpressionSyntax lambda && lambda.Body is ExpressionSyntax body)
                {
                    var key = lambda.Parameter.Identifier.ValueText;
                    object? Apply(object? v)
                    {
                        variables[key] = v;
                        return Eval(body);
                    }

                    return m.Name switch
                    {
                        "Select" when m.ContainingType.ToDisplayString()=="System.Linq.Queryable" && m.ReturnType is INamedTypeSymbol {TypeArguments:[var projected]} =>
                            new QuerySample(Fixtures.TypeName(projected),items.Select(Apply).ToArray()),
                        "Where" when m.ContainingType.ToDisplayString()=="System.Linq.Queryable" && m.ReturnType is INamedTypeSymbol {TypeArguments:[var filtered]} =>
                            new QuerySample(Fixtures.TypeName(filtered),items.Where(v=>Apply(v)is true).ToArray()),
                        "Select" => items.Select(Apply).ToArray(),
                        "Where" => items.Where(v => Apply(v)is true).ToArray(),
                        "Count" => items.Count(v => Apply(v)is true),
                        "FirstOrDefault" => items.FirstOrDefault(v=>Apply(v)is true),
                        "Any" => items.Any(v => Apply(v)is true),
                        "All" => items.All(v => Apply(v)is true),
                        _ => throw Unknown(call)};
                }

                throw Unknown(call);
            }

            if (receiver is Proxy proxy)
            {
                if (m.TypeArguments.Any(Fixtures.Open) || m.Parameters.Any(p => p.RefKind != RefKind.None) || m.ContainingType.TypeKind != TypeKind.Interface && !m.IsAbstract && !m.IsVirtual)
                    throw Unknown(call);
                var matchers = new string?[m.Parameters.Length];
                if(t.Model.GetOperation(call) is Microsoft.CodeAnalysis.Operations.IInvocationOperation invocation)
                    foreach(var implicitArg in invocation.Arguments.Where(a=>a.ArgumentKind==Microsoft.CodeAnalysis.Operations.ArgumentKind.DefaultValue))
                        if(implicitArg.Parameter is {} formal && implicitArg.Value.ConstantValue is {HasValue:true} constant)
                            matchers[formal.Ordinal]=constant.Value==null?"("+Fixtures.TypeName(formal.Type)+")null!":
                                formal.Type.TypeKind==TypeKind.Enum?"("+Fixtures.TypeName(formal.Type)+")"+Fixtures.Literal(constant.Value):Fixtures.Literal(constant.Value);
                foreach (var argument in args)
                {
                    var argumentValue=Eval(argument.Expression);
                    if(t.Model.GetOperation(argument) is not Microsoft.CodeAnalysis.Operations.IArgumentOperation {Parameter:{} param})continue;
                    var expr=argument.Expression;
                    if(expr is IdentifierNameSyntax id && t.Model.GetSymbolInfo(id).Symbol is IParameterSymbol original &&
                        SymbolEqualityComparer.Default.Equals(original.ContainingSymbol,t.Method) && !Fixtures.Mockable(original.Type) &&
                        !t.Syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a=>a.Left.ToString()==id.ToString()))
                        matchers[param.Ordinal]=Fixtures.Id(original.Name);
                    else if(expr is BaseObjectCreationExpressionSyntax creation && argumentValue is ObjectProjection shape &&
                        shape.Type.IsRecord && t.Model.GetSymbolInfo(creation).Symbol is IMethodSymbol ctor && ctor.Parameters.All(p=>shape.Properties.ContainsKey(p.Name)))
                        matchers[param.Ordinal]="new "+Fixtures.TypeName(shape.Type)+"("+string.Join(", ",ctor.Parameters.Select(p=>Fixtures.Literal(shape.Properties[p.Name])))+")";
                    else if(expr is IdentifierNameSyntax claim && argumentValue is int && TryReadClaim(claim,out int principalId))matchers[param.Ordinal]=Fixtures.Literal(principalId);
                    else if(argumentValue is string or int or bool && param.Type.TypeKind!=TypeKind.Enum)
                        matchers[param.Ordinal]=Fixtures.Literal(argumentValue);
                    else if(t.Model.GetConstantValue(expr) is {HasValue:true} c)
                        matchers[param.Ordinal]=c.Value==null?"("+Fixtures.TypeName(param.Type)+")null!":param.Type.TypeKind==TypeKind.Enum?"("+Fixtures.TypeName(param.Type)+")"+Fixtures.Literal(c.Value):Fixtures.Literal(c.Value);
                }
                var async = Fixtures.Async(m.ReturnType);
                var rt = async ? (m.ReturnType as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() : m.ReturnType;
                var selected=choice;
                while(selected!=null && selected.Site!=call.SpanStart)selected=selected.Next;
                object? result = rt?.SpecialType switch
                {
                    SpecialType.System_Boolean => selected?.Result ?? true,
                    SpecialType.System_Int32 => selected?.Result ?? 1,
                    SpecialType.System_String => selected?.Result ?? "sample",
                    null or SpecialType.System_Void => null,
                    _ when rt!.IsReferenceType && selected is {Result:null,Error:null} => new Value("("+Fixtures.TypeName(rt)+")null!",null),
                    _ when rt!.IsReferenceType => PropertyInputs.ReadFixture(t,rt),
                    _ => throw Unknown(call)};
                var stub = new Stub(proxy, m, result, selected?.Error, matchers);
                var previous=Stubs.FirstOrDefault(s=>s.Receiver==proxy && SymbolEqualityComparer.Default.Equals(s.Method,m));
                if(previous==null)Stubs.Add(stub);
                else if(!Equals(previous.Result,result) || !SymbolEqualityComparer.Default.Equals(previous.Error,selected?.Error) || !previous.Arguments.SequenceEqual(matchers))
                    throw new Review("Repeated dependency calls require sequence-specific setup.");
                else Stubs[Stubs.IndexOf(previous)]=previous with {Count=previous.Count+1};
                Branch(call, selected?.Error?.Name ?? result);
                if (selected?.Error is { } error)
                    throw new Raised(error);
                return result is Value value ? value.Data : result;
            }
        }

        throw Unknown(call);
    }
}
