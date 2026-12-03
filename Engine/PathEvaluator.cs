using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;
internal sealed record TupleValues(object?[] Items);
internal sealed record HttpResult(string Type,int? Status=null);
internal sealed record Stub(Proxy Receiver, IMethodSymbol Method, object? Result, ITypeSymbol? Error, string?[] Arguments, int Count = 1);
internal sealed record Choice(int Site, object? Result, ITypeSymbol? Error = null);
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
internal sealed class PathEvaluator(Target t, Dictionary<string, object?> variables, Choice? choice, CancellationToken token)
{
    public List<Stub> Stubs { get; } = [];
    public Dictionary<(Proxy Receiver,string Access),string> PropertyValues { get; } = [];
    public Dictionary<string,int> UserClaims { get; } = [];
    public List<string> Trace { get; } = [];

    int budget = 512;
    void Step()
    {
        token.ThrowIfCancellationRequested();
        if (--budget == 0)
            throw new Review("Loop or expression exceeded the analysis budget.");
    }

    static Review Unknown(SyntaxNode n)
    {
        var expression = string.Join(" ", n.ToString().Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        if(expression.Length>100)expression=expression[..97]+"...";
        return new Review("Supply a fixture or expected behavior for `"+expression+"` on line "+(n.GetLocation().GetLineSpan().StartLinePosition.Line+1)+".");
    }
    void Branch(SyntaxNode site, object? result) => Trace.Add(site.SpanStart + "=" + result);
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
            return null;
        }
        catch (Returned r)
        {
            return r.Value;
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
            case ReturnStatementSyntax r:
                throw new Returned(r.Expression == null ? null : Eval(r.Expression));
            case ThrowStatementSyntax { Expression: { } e }:
                throw Throw(e);
            case ExpressionStatementSyntax e:
                Eval(e.Expression);
                break;
            case ForEachStatementSyntax f when Eval(f.Expression)is object? [] items:
                Branch(f, items.Length);
                foreach (var item in items)
                {
                    variables[f.Identifier.ValueText] = item;
                    Statement(f.Statement);
                }

                break;
            case WhileStatementSyntax w:
                int n = 0;
                while (Bool(w.Condition))
                {
                    Step();
                    Statement(w.Statement);
                    n++;
                }

                Branch(w, n);
                break;
            case ForStatementSyntax f:
                if (f.Declaration != null)
                    foreach (var v in f.Declaration.Variables)
                        variables[v.Identifier.ValueText] = v.Initializer == null ? throw Unknown(v) : Eval(v.Initializer.Value);
                foreach (var init in f.Initializers)
                    Eval(init);
                int count = 0;
                while (f.Condition == null || Bool(f.Condition))
                {
                    Step();
                    Statement(f.Statement);
                    foreach (var e in f.Incrementors)
                        Eval(e);
                    count++;
                }

                Branch(f, count);
                break;
            case SwitchStatementSyntax sw:
                var key = Eval(sw.Expression);
                var section = sw.Sections.FirstOrDefault(sec => sec.Labels.Any(l => l is CaseSwitchLabelSyntax c && Equals(Eval(c.Value), key) || l is CasePatternSwitchLabelSyntax p && Match(key, p.Pattern) && (p.WhenClause == null || Bool(p.WhenClause.Condition)))) ?? sw.Sections.FirstOrDefault(sec => sec.Labels.Any(l => l is DefaultSwitchLabelSyntax));
                if (section != null)
                {
                    Branch(sw, section.SpanStart);
                    foreach (var st in section.Statements)
                    {
                        if (st is BreakStatementSyntax)
                            break;
                        Statement(st);
                    }
                }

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
                        var handler = tr.Catches.FirstOrDefault(c => c.Filter == null && (c.Declaration == null || t.Model.Compilation.ClassifyConversion(ex.Type, t.Model.GetTypeInfo(c.Declaration.Type).Type!).IsImplicit));
                        if (handler == null)
                            throw;
                        Branch(handler, ex.Type.Name);
                        Statement(handler.Block);
                    }
                }
                finally
                {
                    if (tr.Finally != null)
                        Statement(tr.Finally.Block);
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
        DeclarationPatternSyntax when value==null => false,
        DeclarationPatternSyntax {Designation:SingleVariableDesignationSyntax d} p when t.Model.GetTypeInfo(p.Type).Type?.SpecialType==SpecialType.System_Int32 =>
            BindInt(d.Identifier.ValueText,value),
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
        var constant = t.Model.GetConstantValue(e);
        if (constant.HasValue)
            return constant.Value;
        switch (e)
        {
            case IdentifierNameSyntax id when variables.TryGetValue(id.Identifier.ValueText, out var val):
                return val;
            case IdentifierNameSyntax identifier when TryReadClaim(identifier,out var claimValue):
                return claimValue;
            case ParenthesizedExpressionSyntax p:
                return Eval(p.Expression);
            case AwaitExpressionSyntax a:
                return Eval(a.Expression);
            case ThrowExpressionSyntax th:
                throw Throw(th.Expression);
            case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression):
                return !Bool(u.Operand);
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

            case BaseObjectCreationExpressionSyntax c: return ObjectProjection.Read(c,t.Model,Eval) ?? throw Unknown(c);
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
                    return Property(receiver, binding.Name.Identifier.ValueText, c);
                throw Unknown(c);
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
                if (op == "??")
                {
                    Branch(b, a == null);
                    return a ?? Eval(b.Right);
                }

                if (op == "&&" && a is bool andLeft)
                    return andLeft && Bool(b.Right);
                if (op == "||" && a is bool orLeft)
                    return orLeft || Bool(b.Right);
                var other = Eval(b.Right);
                if (a is Instance && other is Instance)
                    throw Unknown(b);
                return op switch
                {
                    "==" => Equals(a, other),
                    "!=" => !Equals(a, other),
                    "<" or ">" or "<=" or ">=" => Compare(a, other, op),
                    "+" when a is int x && other is int y => x + y,
                    "-" when a is int x && other is int y => x - y,
                    "*" when a is int x && other is int y => x * y,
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
    static object? Property(object? value, string name, SyntaxNode site) => (name, value) switch
    {
        (_, Instance { Members: { } members })when members.ContainsKey(name) => members[name],
        ("Count" or "Length", object? [] a) => a.Length,
        ("Length", string s) => s.Length,
        _ => throw Unknown(site)};
    static string StringCall(string receiver,string method,SyntaxNode site)=>method switch{
        "Trim"=>receiver.Trim(),"ToLowerInvariant"=>receiver.ToLowerInvariant(),"ToUpperInvariant"=>receiver.ToUpperInvariant(),_=>throw Unknown(site)};
    object? Invoke(InvocationExpressionSyntax call)
    {
        var m = t.Model.GetSymbolInfo(call).Symbol as IMethodSymbol ?? throw Unknown(call);
        var args = call.ArgumentList.Arguments;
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
                throw new Raised(val == null && m.Name == "ThrowIfNullOrEmpty" ? t.Model.Compilation.GetTypeByMetadataName("System.ArgumentNullException")! : m.ContainingType);
            return null;
        }

        if (m.ContainingType.ToDisplayString()=="Microsoft.AspNetCore.Mvc.ControllerBase" &&
            m.Name is "StatusCode" or "Ok" or "NotFound" or "BadRequest" or "NoContent" or "Unauthorized" or "Conflict" or "UnprocessableEntity")
        {
            foreach(var argument in args)Eval(argument.Expression);
            return new HttpResult(Fixtures.TypeName(m.ReturnType),m.Name=="StatusCode" && t.Model.GetConstantValue(args[0].Expression).Value is int status ? status : null);
        }
        if (m.ContainingType.ToDisplayString() == "System.Threading.Tasks.Task" && m.Name == "FromResult")
            return Eval(args[0].Expression);
        if (m.ContainingType.SpecialType == SpecialType.System_String && m.Name is "IsNullOrEmpty" or "IsNullOrWhiteSpace")
        {
            var str = (string? )Eval(args[0].Expression);
            return m.Name == "IsNullOrEmpty" ? string.IsNullOrEmpty(str) : string.IsNullOrWhiteSpace(str);
        }

        if (call.Expression is MemberAccessExpressionSyntax member)
        {
            var receiver = Eval(member.Expression);
            if (receiver is Proxy environment && m.Name=="IsDevelopment" &&
                m.ContainingType.ToDisplayString()=="Microsoft.Extensions.Hosting.HostEnvironmentEnvExtensions")
            {
                PropertyValues[(environment,".EnvironmentName")]="\"Production\"";
                return false;
            }
            if(receiver is string text && args.Count==0 && m.ContainingType.SpecialType==SpecialType.System_String)return StringCall(text,m.Name,call);
            if (receiver is object? [] items && m.ContainingType.ToDisplayString() == "System.Linq.Enumerable")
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
                        "Select" => items.Select(Apply).ToArray(),
                        "Where" => items.Where(v => Apply(v)is true).ToArray(),
                        "Count" => items.Count(v => Apply(v)is true),
                        "Any" => items.Any(v => Apply(v)is true),
                        "All" => items.All(v => Apply(v)is true),
                        _ => throw Unknown(call)};
                }

                throw Unknown(call);
            }

            if (receiver is Proxy proxy)
            {
                if (m.IsGenericMethod || m.Parameters.Any(p => p.RefKind != RefKind.None) || m.ContainingType.TypeKind != TypeKind.Interface && !m.IsAbstract && !m.IsVirtual)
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
                    else if(expr is IdentifierNameSyntax claim && argumentValue is int && TryReadClaim(claim,out int principalId))matchers[param.Ordinal]=Fixtures.Literal(principalId);
                    else if(t.Model.GetConstantValue(expr) is {HasValue:true} c)
                        matchers[param.Ordinal]=c.Value==null?"("+Fixtures.TypeName(param.Type)+")null!":param.Type.TypeKind==TypeKind.Enum?"("+Fixtures.TypeName(param.Type)+")"+Fixtures.Literal(c.Value):Fixtures.Literal(c.Value);
                }
                var async = Fixtures.Async(m.ReturnType);
                var rt = async ? (m.ReturnType as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() : m.ReturnType;
                var selected = choice?.Site == call.SpanStart ? choice : null;
                object? result = rt?.SpecialType switch
                {
                    SpecialType.System_Boolean => selected?.Result ?? true,
                    SpecialType.System_Int32 => 1,
                    SpecialType.System_String => "sample",
                    null or SpecialType.System_Void => null,
                    _ when rt!.IsReferenceType && selected is {Result:null,Error:null} => new Value("("+Fixtures.TypeName(rt)+")null!",null),
                    _ when rt!.IsReferenceType => Fixtures.Make(rt),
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
