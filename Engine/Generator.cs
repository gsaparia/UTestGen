using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;
public record Scenario(string Name, string Status, string Evidence, string Source);
public record Output(string ClassName, string Code, List<Scenario> Scenarios, List<string> Notes);
internal record Variant(string Name, int Parameter = -1, Value? Value = null, Choice? Choice = null, Variant? Other = null);
public static class Generator
{
    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..10];
    static string Clean(string s) => Regex.Replace(s, @"[^A-Za-z0-9_]", "_");
    public static async Task<Output> Generate(IReadOnlyList<Target> targets, TestSuite? suite, IReadOnlyList<Existing> existing, bool missingOnly, CancellationToken ct)
    {
        if (targets.Count == 0)
            throw new ArgumentException("Select a file, type or member.");
        var profile = suite?.Profile ?? Profile.Default;
        var compilation = suite == null ? null : await suite.Project.GetCompilationAsync(ct);
        bool modernMSTest = compilation?.GetTypeByMetadataName("Microsoft.VisualStudio.TestTools.UnitTesting.Assert")?.GetMembers("ThrowsExactly").Any() == true;
        var rows = new List<Scenario>();
        var notes = new List<string>();
        var members = new List<string>();
        var imports = new SortedSet<string>(StringComparer.Ordinal)
        {
            "System",
            "System.Threading.Tasks",
            profile.Framework switch
            {
                "NUnit" => "NUnit.Framework",
                "MSTest" => "Microsoft.VisualStudio.TestTools.UnitTesting",
                _ => "Xunit"
            }
        };
        if (profile.Mock != "Manual")
            imports.Add(profile.Mock);
        if (profile.Assertions != "Native")
            imports.Add(profile.Assertions);
        var className = Clean(targets[0].Method.ContainingType.Name) + "GeneratedTests";
        var fakes = new HashSet<string>();
        var fixtureFields = new List<string>();
        var fixtureSetup = new List<string>();
        var fieldNames = new Dictionary<(string Type,string Parameter),string>();
        foreach (var t in targets.DistinctBy(t => t.Key))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Inspect(t, suite, notes, ct);
                foreach (var type in t.Method.Parameters.Select(p => p.Type).Append(t.Method.ContainingType).Append(t.Method.ReturnType).Concat(t.Method.ContainingType.InstanceConstructors.SelectMany(c => c.Parameters).Select(p => p.Type)))
                {
                    if (type.ContainingNamespace is { IsGlobalNamespace: false } ns && type.SpecialType == SpecialType.None)
                        imports.Add(ns.ToDisplayString());
                }

                Emit(t, compilation, profile, existing, missingOnly, rows, notes, members, fixtureFields, fixtureSetup, fakes, fieldNames, modernMSTest, ct);
            }
            catch (Exception e)when (e is not OperationCanceledException)
            {
                notes.Add(t.Method.Name + " — " + e.Message);
            }
        }

        if (rows.Any(r=>r.Source.Contains(".ToArray()",StringComparison.Ordinal))) imports.Add("System.Linq");
        if (missingOnly) className += "Missing";
        var setup = "";
        if (fixtureFields.Count > 0)
        {
            var method = profile.Setup == "Constructor" || profile.Framework == "xUnit" ? "public " + className + "()" : profile.Framework == "NUnit" ? "[SetUp]\npublic void Initialize()" : "[TestInitialize]\npublic void Initialize()";
            setup = string.Join("\n", fixtureFields.Distinct()) + "\n\n" + method + "\n{\n" + string.Join("\n", fixtureSetup.Distinct().Select(x => "    " + x)) + "\n}";
        }

        var body = string.Join("\n\n", fakes.Concat(new[] { setup }).Concat(members).Where(x => x.Length != 0));
        var code = string.Join("\n", imports.Select(s => SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(s)).NormalizeWhitespace().ToFullString())) + "\n\nnamespace UTestGen.Generated\n{\n" + (profile.Framework == "MSTest" ? "    [TestClass]\n" : "") + "    public class " + className + "\n    {\n" + Indent(body, 8) + "\n    }\n}\n";
        code = await ReadableCode.Format(code, suite?.Project ?? targets[0].Project, rows, missingOnly, ct);
        if (suite != null && compilation != null)
        {
            var tree = CSharpSyntaxTree.ParseText(code, suite.Project.ParseOptions as CSharpParseOptions, cancellationToken: ct);
            var old = compilation.SyntaxTrees.Where(x => Path.GetFileName(x.FilePath) == className + ".cs").ToArray();
            var errors = compilation.RemoveSyntaxTrees(old).AddSyntaxTrees(tree).GetDiagnostics(ct).Where(d => d.Location.SourceTree == tree && d.Severity == DiagnosticSeverity.Error).ToList();
            notes.Insert(0, errors.Count == 0 ? "Preview compiled in " + suite.Project.Name + "." : errors.Count + " compiler error(s) in preview for " + suite.Project.Name + ".");
            notes.AddRange(errors.Select(e => e.ToString()));
        }
        else
            notes.Insert(0, "No destination compilation. Preview uses the fallback profile.");
        return new(className, code, rows, notes.Distinct().ToList());
    }

    static string Indent(string s, int n) => string.Join("\n", s.Split('\n').Select(l => l.Length == 0 ? "" : new string (' ', n) + l));
    static void Inspect(Target t, TestSuite? suite, List<string> notes, CancellationToken ct)
    {
        var m = t.Method;
        if (m.DeclaredAccessibility == Accessibility.Internal || m.ContainingType.DeclaredAccessibility == Accessibility.Internal)
        {
            var targetAssembly = suite?.Project.AssemblyName;
            var friends = m.ContainingAssembly.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute").Select(a => a.ConstructorArguments.FirstOrDefault().Value?.ToString()?.Split(',')[0].Trim());
            if (!friends.Contains(targetAssembly, StringComparer.OrdinalIgnoreCase))
                notes.Add("Internal access requires InternalsVisibleTo for " + (targetAssembly ?? "the destination test assembly") + ".");
        }

        if (t.Syntax is BaseMethodDeclarationSyntax)
        {
            try
            {
                var graph = ControlFlowGraph.Create(t.Syntax, t.Model, ct);
                if (graph != null)
                {
                    notes.Add(m.Name + " — " + graph.Blocks.Length + " CFG blocks, " + graph.Blocks.Count(b => b.ConditionKind != ControlFlowConditionKind.None) + " conditional blocks.");
                    foreach (var b in graph.Blocks.Where(b => b.BranchValue != null && b.ConditionKind != ControlFlowConditionKind.None))
                        notes.Add($"Block {b.Ordinal} · {b.BranchValue!.Syntax} · {b.ConditionKind} → {b.ConditionalSuccessor?.Destination?.Ordinal}, otherwise → {b.FallThroughSuccessor?.Destination?.Ordinal}");
                }
            }
            catch (ArgumentException)
            {
                notes.Add(m.Name + " — CFG unavailable for this declaration.");
            }
        }

        var scope = t.Syntax is TypeDeclarationSyntax td ? (SyntaxNode? )td.ParameterList ?? td : t.Syntax;
        foreach (var group in scope.DescendantNodes().Where(n => n is IfStatementSyntax or ElseClauseSyntax or SwitchStatementSyntax or SwitchExpressionSyntax or ConditionalExpressionSyntax or ConditionalAccessExpressionSyntax or ForEachStatementSyntax or ForStatementSyntax or WhileStatementSyntax or QueryExpressionSyntax or ThrowStatementSyntax or ThrowExpressionSyntax || n.IsKind(SyntaxKind.CoalesceExpression)).GroupBy(n => n.Kind()))
            notes.Add(m.Name + " — " + group.Key + " on line(s) " + string.Join(", ", group.Select(n => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1)));
        foreach (var p in m.Parameters.Concat(m.ContainingType.InstanceConstructors.SelectMany(c => c.Parameters)).DistinctBy(p => p.Type.ToDisplayString()))
        {
            var type = p.Type;
            var kind = Mockable(type) ? "mock dependency" : Element(type) != null || type.IsValueType || type.SpecialType == SpecialType.System_String ? "boundary input" : "concrete fixture";
            notes.Add(type.ToDisplayString() + " — " + kind + " · " + type.ContainingAssembly?.Name);
        }

        foreach (var node in scope.DescendantNodes().Where(n => n is MemberAccessExpressionSyntax or InvocationExpressionSyntax))
        {
            var sym = t.Model.GetSymbolInfo(node, ct).Symbol;
            if (sym is IMethodSymbol or IPropertySymbol && sym.ContainingType != null && (sym.IsStatic || sym.ContainingType.IsSealed && sym.ContainingType.IsReferenceType))
                notes.Add(sym.ToDisplayString() + " — " + (sym.IsStatic ? "static call" : "sealed receiver") + "; proxy interception is unavailable.");
        }
    }

    static IEnumerable<Variant> Variants(Target t)
    {
        // Exhaust the declared states when a bounded enum decision table fits the scenario budget.
        var parameters=t.Method.Parameters;
        if(parameters.Length==2 && parameters.All(p=>p.Type.TypeKind==TypeKind.Enum))
        {
            var states=parameters.Select(p=>p.Type.GetMembers().OfType<IFieldSymbol>().Where(f=>f.HasConstantValue).ToArray()).ToArray();
            if(states[0].Length*states[1].Length is >0 and <=96)
            {
                foreach(var left in states[0])foreach(var right in states[1])
                    yield return new(left.Name+"To"+right.Name,0,new(TypeName(left.ContainingType)+"."+Id(left.Name),left.ConstantValue),
                        Other:new(right.Name,1,new(TypeName(right.ContainingType)+"."+Id(right.Name),right.ConstantValue)));
                yield break;
            }
        }
        yield return new("ValidInput");
        var scope = t.Syntax is TypeDeclarationSyntax td ? (SyntaxNode? )td.ParameterList ?? td : t.Syntax;
        var constants = scope.DescendantNodes().OfType<ExpressionSyntax>().Select(n => t.Model.GetConstantValue(n)).Where(x => x.HasValue).Select(x => x.Value).Distinct().Take(24).ToList();
        foreach (var p in t.Method.Parameters)
        {
            var type = p.Type;
            var name = Clean(p.Name);
            if (type.IsReferenceType)
                yield return new(name + "Null", p.Ordinal, new("null!", null));
            if (type.SpecialType == SpecialType.System_Boolean)
                yield return new(name + "False", p.Ordinal, new("false", false));
            if (Numeric(type.SpecialType, 0) != null)
            {
                var bounds = new[]
                {
                    0,
                    -1,
                    1
                }.Concat(constants.OfType<int>().SelectMany(x => new[] { x, unchecked(x - 1), unchecked(x + 1) })).Distinct();
                foreach (int n in bounds)
                    if (Numeric(type.SpecialType, n)is { } number)
                        yield return new(name + (n < 0 ? "Minus" : "Is") + Math.Abs((long)n), p.Ordinal, number);
            }

            if (type.SpecialType == SpecialType.System_String)
                foreach (var s in new[]
                {
                    "",
                    " "
                }.Concat(constants.OfType<string>()).Distinct())
                    yield return new(name + (s.Length == 0 ? "Empty" : string.IsNullOrWhiteSpace(s) ? "Whitespace" : "Text" + Clean(s.Length>30 ? s[..30] : s)), p.Ordinal, new(Literal(s), s));
            if(type is INamedTypeSymbol {IsRecord:true} dto)
            {
                var members=scope.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Where(a=>
                    SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(a.Expression).Symbol,p)).Select(a=>a.Name.Identifier.ValueText).Distinct();
                var tokens=scope.DescendantNodes().OfType<IfStatementSyntax>().SelectMany(i=>i.Condition.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>())
                    .Select(n=>n.Token.Value).OfType<string>().Where(v=>v.Length<=40).Distinct().Take(6).ToArray();
                foreach(var member in members)
                {
                    var prop=dto.GetMembers(member).OfType<IPropertySymbol>().FirstOrDefault();
                    if(prop?.Type.SpecialType!=SpecialType.System_String || !prop.DeclaringSyntaxReferences.Any(r=>r.GetSyntax() is ParameterSyntax))continue;
                    foreach(var sample in new string?[]{null,""}.Concat(tokens))
                    {
                        Value fixture;
                        try {fixture=Make(type,memberName:member,memberValue:new Value(sample==null?"null!":Literal(sample),sample));}
                        catch(Review){continue;}
                        yield return new(member+(sample==null?"Null":sample.Length==0?"Empty":Clean(sample)),p.Ordinal,fixture);
                    }
                }
            }
            if (Element(type)is { } element)
                foreach (var n in new[]
                {
                    0,
                    2
                }

                )
                    yield return new(name + "Count" + n, p.Ordinal, Collection(type, element, n));
        }

        foreach (var call in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (t.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol m || !Mockable(m.ContainingType))
                continue;
            var result = Async(m.ReturnType) ? ((INamedTypeSymbol)m.ReturnType).TypeArguments.FirstOrDefault() : m.ReturnType;
            if (result?.SpecialType == SpecialType.System_Boolean)
                yield return new(Clean(m.Name) + "False", Choice: new(call.SpanStart, false));
            if(result is {IsReferenceType:true,SpecialType:SpecialType.None} && (result.NullableAnnotation==NullableAnnotation.Annotated || call.Ancestors().OfType<BinaryExpressionSyntax>().Any(b=>b.IsKind(SyntaxKind.CoalesceExpression))))
                yield return new(Clean(m.Name)+"Missing",Choice:new(call.SpanStart,null));
            foreach (var handler in call.Ancestors().OfType<TryStatementSyntax>().SelectMany(tr => tr.Catches))
            {
                if (handler.Declaration != null && t.Model.GetTypeInfo(handler.Declaration.Type).Type is INamedTypeSymbol error && error.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public))
                    yield return new(Clean(m.Name) + "Throws" + error.Name, Choice: new(call.SpanStart, null, error));
            }
        }
    }

    static void Emit(Target t, Compilation? destination, Profile profile, IReadOnlyList<Existing> existing, bool missingOnly, List<Scenario> rows, List<string> notes, List<string> members, List<string> fields, List<string> setups, HashSet<string> fakes, Dictionary<(string Type,string Parameter),string> fieldNames, bool modernMSTest, CancellationToken ct)
    {
        var m = t.Method;
        var type = m.ContainingType;
        if (Open(type) || m.IsGenericMethod || m.Parameters.Any(p => p.RefKind != RefKind.None) || m.IsAbstract || type.TypeKind == TypeKind.Interface)
            throw new Review("Select concrete generic arguments, a concrete implementation or a ref/out fixture.");
        var isCtor = m.MethodKind == MethodKind.Constructor;
        var ctor = isCtor ? m : m.IsStatic ? null : type.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public || c.DeclaredAccessibility == Accessibility.Internal).OrderBy(c => c.DeclaredAccessibility == Accessibility.Public ? 0 : 1).ThenBy(c => c.Parameters.Length).FirstOrDefault();
        if (!m.IsStatic && (ctor == null || type.IsAbstract))
            throw new Review("Supply a constructible target.");
        var query = ProviderQuery.Describe(t, ctor, destination, ct);
        if (query != null)
        {
            var name = ReadableCode.Available(Clean(m.Name) + (query.CanRun ? "_SeededRows_ReturnsExpectedResults" : "_RequiresDatabaseFixture"), rows.Select(r=>r.Name).ToHashSet());
            var source = Attribute(profile, query.Reason) + "\npublic " + (query.CanRun ? "async Task " : "void ") + name + "()\n{\n" + Indent(query.Body(profile), 4) + "\n}";
            var exact = existing.FirstOrDefault(e=>!e.Skipped && e.Name==name && e.Calls.Contains(t.Key));
            rows.Add(new(name, query.CanRun ? exact==null ? "New candidate" : "Existing" : "Draft", query.Reason ?? m.Name, source));
            members.Add(source);
            if(query.Reason!=null)notes.Add(query.Reason);
            return;
        }
        bool omittedConstructor=false;
        var traces = new HashSet<string>();
        var localRows = 0;
        string? draftArrange=null, draftAct=null;
        var single = Variants(t).Take(180).ToList();
        var pairs = (
            from first in single
            where first.Parameter >= 0 && first.Other==null
            from second in single
            where second.Parameter > first.Parameter
            select first with
            {
                Name = first.Name + "And" + second.Name,
                Other = second
            }

        ).Take(96);
        foreach (var variant in single.Concat(pairs))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var env = new Dictionary<string, object?>();
                var arrange = new List<string>();
                var inputs = new List<string>();
                var used=m.Parameters.Select(p=>p.Name).ToHashSet(StringComparer.Ordinal);
                var sutName=ReadableCode.Available(used.Contains("sut")?"systemUnderTest":"sut",used);
                var actualName=ReadableCode.Available(used.Contains("actual")?"actualResult":"actual",used);
                var actName=ReadableCode.Available(used.Contains("act")?"invokeMethod":"act",used);
                string Bind(IParameterSymbol p, bool input)
                {
                    var preferred = Mockable(p.Type) ? ReadableCode.Dependency(p) : p.Name;
                    if (!input && Mockable(p.Type) && ctor!.Parameters.Count(other=>other.Type.Name==p.Type.Name)>1)
                        preferred = "_" + char.ToUpperInvariant(p.Name[0]) + p.Name[1..];
                    var local = input ? Id(p.Name) : Id(ReadableCode.Available(preferred,used));
                    Value v;
                    if (input && variant.Parameter == p.Ordinal)
                        v = variant.Value!;
                    else if (input && variant.Other?.Parameter == p.Ordinal)
                        v = variant.Other.Value!;
                    else if (Mockable(p.Type))
                    {
                        if(profile.Setup!="Arrange" && !input)
                        {
                            var fieldKey=(TypeName(p.Type),p.Name);
                            if(!fieldNames.TryGetValue(fieldKey,out var field)){
                                field=ReadableCode.Available(preferred,fieldNames.Values.ToHashSet());
                                fieldNames.Add(fieldKey,field);
                            }
                            local=field;
                        }
                        var proxy = new Proxy(p.Type, local);
                        if (profile.Mock == "Manual")
                            fakes.Add(ManualFake.Define(p.Type));
                        var declaration = Declare(proxy, profile.Mock);
                        if (profile.Setup != "Arrange" && !input)
                        {
                            var fieldType = profile.Mock == "Manual" ? ManualFake.Name(p.Type) : profile.Mock == "Moq" ? "Mock<" + TypeName(p.Type) + ">" : TypeName(p.Type);
                            fields.Add("private " + fieldType + " " + proxy.Local + " = null!;");
                            setups.Add(declaration[4..]);
                        }
                        else
                            arrange.Add(declaration);
                        if (input)
                            inputs.Add("proxy:" + TypeName(p.Type));
                        if(profile.Setup!="Arrange" && !input)proxy=proxy with {Local="this."+proxy.Local};
                        env[p.Name] = proxy;
                        return MockValue(proxy,profile.Mock);
                    }
                    else if(input && p.Type.SpecialType==SpecialType.System_String && p.Name.Equals("email",StringComparison.OrdinalIgnoreCase))
                        v=new(Literal("shopper@example.test"),"shopper@example.test");
                    else if(input && (isCtor && type.IsRecord || m.Parameters.Count(other=>other.Type.SpecialType==SpecialType.System_String)>1) && p.Type.SpecialType==SpecialType.System_String)
                        v=new(Literal(p.Name+" sample"),p.Name+" sample");
                    else if(input && (isCtor && type.IsRecord || m.Parameters.Count(other=>other.Type.SpecialType==p.Type.SpecialType)>1) && Numeric(p.Type.SpecialType,p.Ordinal+1) is {} distinct)
                        v=distinct;
                    else
                        v = Make(p.Type);
                    if (input)
                        inputs.Add(v.Code == "null!" ? "null" : v.Code);
                    arrange.Add(TypeName(p.Type) + " " + local + " = " + v.Code + ";");
                    env[p.Name] = v.Data;
                    return local;
                }

                var ctorArgs = !isCtor && ctor != null ? ctor.Parameters.Select(p => Bind(p, false)).ToArray() : [];
                if (!isCtor && ctor != null)
                {
                    foreach (var decl in ctor.DeclaringSyntaxReferences.Select(r => r.GetSyntax(ct)).OfType<ConstructorDeclarationSyntax>())
                        foreach (var assign in decl.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                        {
                            var rhs = assign.Right is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.CoalesceExpression) ? b.Left : assign.Right;
                            if (rhs is IdentifierNameSyntax id && env.TryGetValue(id.Identifier.ValueText, out var v))
                                env[assign.Left.ToString().Replace("this.", "")] = v;
                        }

                    foreach (var decl in type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(ct)).OfType<TypeDeclarationSyntax>())
                        foreach (var field in decl.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables))
                            if (field.Initializer?.Value is IdentifierNameSyntax id && env.TryGetValue(id.Identifier.ValueText, out var val))
                                env[field.Identifier.ValueText] = val;
                    arrange.Add("var "+sutName+" = new " + TypeName(type) + "(" + string.Join(", ", ctorArgs) + ");");
                }

                var args = m.Parameters.Select(p => Bind(p, true)).ToArray();
                string call = isCtor ? "new " + TypeName(type) + "(" + string.Join(", ", args) + ")" : (m.IsStatic ? TypeName(type) : sutName) + "." + Id(m.Name) + "(" + string.Join(", ", args) + ")";
                if (Async(m.ReturnType))
                    call = "await " + call;
                if(draftAct==null){draftAct=call+";";draftArrange=string.Join("\n",arrange);}
                var eval = new PathEvaluator(t, env, variant.Choice, ct);
                object? expected = null;
                ITypeSymbol? error = null;
                ObjectProjection? exceptionShape=null;
                try
                {
                    expected = eval.Run();
                }
                catch (Raised ex)
                {
                    error = ex.Type; exceptionShape=ex.Projection;
                }

                bool async = Async(m.ReturnType);
                bool noReturn = !isCtor && (m.ReturnsVoid || async && ((INamedTypeSymbol)m.ReturnType).TypeArguments.Length == 0);
                if (isCtor && error==null && !(type.IsRecord && m.Parameters.Any(p=>type.GetMembers(p.Name).OfType<IPropertySymbol>().Any(prop=>prop.DeclaringSyntaxReferences.Any(r=>r.GetSyntax(ct) is ParameterSyntax)))))
                {
                    omittedConstructor=true;
                    continue;
                }
                if(eval.UserClaims.Count>0)
                {
                    var claims=string.Join(", ",eval.UserClaims.Select(kv=>"new global::System.Security.Claims.Claim("+Literal(kv.Key)+", "+Literal(kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))+")"));
                    arrange.Add(sutName+".ControllerContext = new global::Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new global::Microsoft.AspNetCore.Http.DefaultHttpContext { User = new global::System.Security.Claims.ClaimsPrincipal(new global::System.Security.Claims.ClaimsIdentity(new[] { "+claims+" }, \"Test\")) } };");
                }
                if (eval.PropertyValues.Count>0 && profile.Mock=="Manual")throw new Review("Provide a fake with configurable property getters.");
                foreach(var ((receiver,access),value) in eval.PropertyValues)
                    arrange.Add(profile.Mock switch {
                        "Moq"=>receiver.Local+".SetupGet(x => x"+access+").Returns("+value+");",
                        "FakeItEasy"=>"A.CallTo(() => "+receiver.Local+access+").Returns("+value+");",
                        _=>receiver.Local+access+".Returns("+value+");"});
                if (error == null && noReturn && eval.Stubs.Count == 0)
                    throw new Review("Void outcome needs an observable state change or interaction assertion.");
                var forwarded=expected!=null && error==null ? eval.Stubs.FirstOrDefault(s=>s.Result is Value value && ReferenceEquals(value.Data,expected) &&
                    (Async(s.Method.ReturnType)?((INamedTypeSymbol)s.Method.ReturnType).TypeArguments.FirstOrDefault():s.Method.ReturnType)?.IsReferenceType==true) : null;
                if (error == null && !isCtor && forwarded==null && expected is Instance or Proxy or object[])
                    throw new Review("Supply a domain equality assertion for the result.");
                var outcome = error != null ? "Throws" + error.Name : isCtor ? "CreatesInstance" : expected is ObjectProjection projected ? "Returns"+projected.Type.Name : forwarded!=null ? "ReturnsDependencyResult" : noReturn ? "CallsDependency" : expected is HttpResult http ? "Returns"+http.Type.Split('.').Last() : expected == null ? "ReturnsNull" : "Returns" + Clean(expected.ToString()!);
                var signature = string.Join(",", eval.Trace) + "|" + outcome;
                if(variant.Other!=null && m.Parameters.Length==2 && m.Parameters.All(p=>p.Type.TypeKind==TypeKind.Enum)) signature+="|"+variant.Name;
                if (!traces.Add(signature))
                    continue;
                string expectedName=ReadableCode.Available("expectedResult",used);
                foreach(var stub in eval.Stubs)
                {
                    if(ReferenceEquals(stub,forwarded) && stub.Result is Value value)
                    {
                        var resultType=Async(stub.Method.ReturnType)?((INamedTypeSymbol)stub.Method.ReturnType).TypeArguments[0]:stub.Method.ReturnType;
                        arrange.Add(TypeName(resultType)+" "+expectedName+" = "+value.Code+";");
                        arrange.AddRange(StubCode(stub with {Result=new Value(expectedName,value.Data)},profile.Mock));
                    }
                    else arrange.AddRange(StubCode(stub,profile.Mock));
                }
                var methodName = isCtor ? type.Name : m.Name;
                var name = profile.Naming.StartsWith("Should") ? "Should_" + outcome + "_When_" + variant.Name : methodName + "_" + variant.Name + "_" + outcome;
                var key = Hash(t.Key + "|" + signature);
                name=Clean(name);
                var legacyName=name+"_"+key;
                if(error!=null && variant.Name=="ValidInput")
                    name=name.Replace("ValidInput",eval.PropertyValues.Keys.FirstOrDefault(k=>k.Access.StartsWith("[")).Access is {} setting ?
                        "Missing"+Clean(setting.Trim('[',']','"')) : "DefaultFixture",StringComparison.Ordinal);
                var usedMethods=rows.Select(r=>r.Name).ToHashSet();
                if(usedMethods.Contains(name))name+="_With"+(m.Parameters.Length==0?"NoArguments":string.Join("And",m.Parameters.Select(p=>Clean(p.Type.Name))));
                name=ReadableCode.Available(name,usedMethods);
                var mapped = existing.Where(x => !x.Skipped && x.Calls.Contains(t.Key)).ToList();
                var fingerprint = error == null && !isCtor && !noReturn && forwarded==null && expected is not (HttpResult or ObjectProjection) ? TestEvidence.Fingerprint(t.Key, inputs, eval.Stubs.Select(s => Index.Key(s.Method) + "=" + (s.Error == null ? StubLiteral(s) : s.Error.Name)), Literal(expected)) : null;
                var exact = mapped.FirstOrDefault(e => (e.Name == name || e.Name == legacyName) || fingerprint != null && e.Evidence.Contains(fingerprint));
                var likely = mapped.FirstOrDefault(e => !isCtor && variant.Name == "ValidInput" && Regex.IsMatch(e.Name, "Valid|Happy|Success", RegexOptions.IgnoreCase) && !e.Name.Contains("Invalid", StringComparison.OrdinalIgnoreCase));
                var status = exact != null ? "Existing" : likely != null ? "Possible overlap" : "New candidate";
                var decorator = profile.Framework switch
                {
                    "NUnit" => "Test",
                    "MSTest" => "TestMethod",
                    _ => "Fact"
                };
                string act, assert;
                if (error != null)
                {
                    act = async ? "Func<Task> "+actName+" = async () => { " + call + "; };" :  "Action "+actName+" = () => { " + call + "; };";
                    assert = Throws(profile, TypeName(error), async, modernMSTest);
                    if(exceptionShape!=null)
                    {
                        assert=ReadableCode.RenameAssertion(assert,actualName,actName);
                        var errorName=ReadableCode.Available("exception",used);
                        assert="var "+errorName+" = "+assert.TrimEnd(';')+";\n"+PropertyAssertions(profile,exceptionShape,errorName+(profile.Assertions=="FluentAssertions"?".Which":""));
                    }
                }
                else
                {
                    act = (noReturn ? "" : "var "+actualName+" = ") + call + ";";
                    assert = noReturn ? string.Join("\n",eval.Stubs.Select(stub=>VerifyCall(stub,profile))) : expected is ObjectProjection obj ? PropertyAssertions(profile,obj,actualName) : forwarded!=null ? ReferenceAssertion(profile,expectedName) : isCtor ? NonNull(profile) : expected is HttpResult mvc ? HttpAssertion(profile,m.ReturnType,mvc) : Equal(profile, expected);
                }

                if (exceptionShape==null && expected is not ObjectProjection && (!noReturn || error != null)) assert=ReadableCode.RenameAssertion(assert,actualName,actName);
                if (isCtor && error==null && type.IsRecord)
                {
                    var bindings=m.Parameters.Where(p=>type.GetMembers(p.Name).OfType<IPropertySymbol>().Any(prop=>prop.DeclaringSyntaxReferences.Any(r=>r.GetSyntax(ct) is ParameterSyntax))).ToArray();
                    if(bindings.Length>0)assert=string.Join("\n",bindings.Select(p=>ValueAssertion(profile,args[p.Ordinal],actualName+"."+Id(p.Name))));
                }
                if(error==null && !noReturn && !isCtor)
                    foreach(var observed in eval.Stubs)assert+="\n"+VerifyCall(observed,profile);
                var source = "[" + decorator + "]\npublic " + (async ? "async Task " : "void ") + name + "()\n{\n" + Indent("// Arrange\n" + string.Join("\n", arrange) + "\n\n// Act\n" + act + "\n\n// Assert\n" + assert, 4) + "\n}";
                rows.Add(new(name, status, exact?.Name ?? likely?.Name ?? variant.Name, source));
                localRows++;
                members.Add(source);
            }
            catch (Review e)
            {
                notes.Add(m.Name + " / " + variant.Name + " — " + e.Message);
            }
        }

        if (omittedConstructor)notes.Add(type.Name+" — omitted construction-only assertion.");
        if (localRows == 0 && !omittedConstructor)
        {
            var databaseReason=ProviderQuery.MissingFixture(t,ctor);
            if(databaseReason!=null)draftAct=null;
            var reason=databaseReason ?? notes.FirstOrDefault(n=>n.StartsWith(m.Name+" / ")) ?? "Review the expected behavior.";
            var skip=profile.Framework switch {"NUnit"=>"[Test, Ignore("+Literal(reason)+")]", "MSTest"=>"[TestMethod, Ignore("+Literal(reason)+")]", _=>"[Fact(Skip = "+Literal(reason)+")]"};
            var name=ReadableCode.Available(Clean(m.Name)+"_RequiresAssertion",rows.Select(r=>r.Name).ToHashSet());
            if (draftAct==null) { draftArrange="// "+reason; draftAct="// Supply the missing fixture before invoking the method."; }
            var source=skip+"\npublic "+(draftAct.StartsWith("await ",StringComparison.Ordinal)?"async Task ":"void ")+name+"()\n{\n"+Indent("// Arrange\n"+draftArrange+"\n\n// Act\n"+draftAct+"\n\n// Assert\nthrow new NotImplementedException(\"Supply the expected behavior before enabling this test.\");",4)+"\n}";
            members.Add(source);rows.Add(new(name,"Draft",reason,source));
            notes.Add(m.Name+" needs a developer assertion. Its draft is skipped by the test runner.");
        }
    }

    static string Attribute(Profile p,string? reason) => (p.Framework,reason) switch {
        ("NUnit",null)=>"[Test]", ("MSTest",null)=>"[TestMethod]", (_,null)=>"[Fact]",
        ("NUnit",_)=>"[Test, Ignore("+Literal(reason)+")]", ("MSTest",_)=>"[TestMethod, Ignore("+Literal(reason)+")]", _=>"[Fact(Skip = "+Literal(reason)+")]"};
    internal static string PropertyEqual(Profile p,string expected,string actual)=>ValueAssertion(p,expected,actual);
    static string PropertyAssertions(Profile p,ObjectProjection shape,string variable)=>string.Join("\n",shape.Properties.Select(kv=>
        ValueAssertion(p,Literal(kv.Value),variable+"."+Id(kv.Key))));
    static string ValueAssertion(Profile p,string expected,string actual)=>p.Assertions switch{
        "FluentAssertions"=>"((object?)"+actual+").Should().BeEquivalentTo("+expected+");","Shouldly"=>actual+".ShouldBe("+expected+");",
        _=>p.Framework switch{"NUnit"=>"Assert.That("+actual+", Is.EqualTo("+expected+"));","MSTest"=>"Assert.AreEqual("+expected+", "+actual+");",_=>"Assert.Equal("+expected+", "+actual+");"}};
    static string ReferenceAssertion(Profile p,string expected)=>p.Assertions switch{
        "FluentAssertions"=>"actual.Should().BeSameAs("+expected+");","Shouldly"=>"actual.ShouldBeSameAs("+expected+");",
        _=>p.Framework switch{"NUnit"=>"Assert.That(actual, Is.SameAs("+expected+"));","MSTest"=>"Assert.AreSame("+expected+", actual);",_=>"Assert.Same("+expected+", actual);"}};
    static string StubLiteral(Stub s) => s.Result is Value v ? v.Code : Literal(s.Result);
    static string HttpAssertion(Profile p,ITypeSymbol returnType,HttpResult result)
    {
        var type=Async(returnType)?((INamedTypeSymbol)returnType).TypeArguments.FirstOrDefault():returnType;
        string actual=type is INamedTypeSymbol {Name:"ActionResult",Arity:1} n && n.ContainingNamespace.ToDisplayString()=="Microsoft.AspNetCore.Mvc"?"actual.Result":"actual";
        var assertion = p.Framework switch{
            "NUnit"=>"Assert.That("+actual+", Is.TypeOf<"+result.Type+">());",
            "MSTest"=>"Assert.IsInstanceOfType("+actual+", typeof("+result.Type+"));",
            _=>"Assert.IsType<"+result.Type+">("+actual+");"};
        if(result.Status is int status)assertion+="\n"+ValueAssertion(p,Literal(status),"(("+result.Type+")"+actual+"!).StatusCode");
        return assertion;
    }
    static string Matcher(IParameterSymbol p, string lib) => lib switch
    {
        "Moq" => "It.IsAny<" + TypeName(p.Type) + ">()",
        "FakeItEasy" => "A<" + TypeName(p.Type) + ">._",
        _ => "Arg.Any<" + TypeName(p.Type) + ">()"
    };
    static string Lambda(Stub s)=>s.Arguments.Contains("x") ? ReadableCode.Available("mock",s.Arguments.OfType<string>().ToHashSet()) : "x";
    static string Member(Stub s, string lib) => Id(s.Method.Name) + "(" + string.Join(", ", s.Method.Parameters.Select(p => s.Arguments[p.Ordinal] ?? Matcher(p, lib))) + ")";
    static IEnumerable<string> StubCode(Stub s, string lib)
    {
        var proxy = s.Receiver.Local;
        var member = Member(s, lib);
        bool async = Async(s.Method.ReturnType);
        var exception = s.Error == null ? null : "new " + TypeName(s.Error) + "()";
        if (s.Method.ReturnsVoid && exception == null)
            yield break;
        if (lib == "Manual")
        {
            var body = exception != null && !async ? "throw " + exception : AsyncValue(s);
            yield return proxy + ".On_" + ManualFake.Slot(s.Method) + " = () => " + body + ";";
            yield break;
        }

        if (lib == "Moq")
        {
            var end = exception != null ? (async ? "ThrowsAsync" : "Throws") + "(" + exception + ")" : async && s.Result == null ? "Returns(" + TypeName(s.Method.ReturnType) + ".CompletedTask)" : (async ? "ReturnsAsync" : "Returns") + "(" + StubLiteral(s) + ")";
            yield return proxy + ".Setup("+Lambda(s)+" => "+Lambda(s)+"." + member + ")." + end + ";";
            yield break;
        }

        if (lib == "FakeItEasy")
        {
            var end = exception != null ? (async ? "ThrowsAsync" : "Throws") + "(" + exception + ")" : "Returns(" + AsyncValue(s) + ")";
            yield return "A.CallTo(() => " + proxy + "." + member + ")." + end + ";";
            yield break;
        }

        if (exception != null && !async)
        {
            yield return proxy + ".When("+Lambda(s)+" => "+Lambda(s)+"." + member + ").Do(_ => throw " + exception + ");";
            yield break;
        }

        yield return proxy + "." + member + ".Returns(" + AsyncValue(s) + ");";
    }

    static string AsyncValue(Stub s)
    {
        var literal = StubLiteral(s);
        if (!Async(s.Method.ReturnType))
            return literal;
        var rt = (INamedTypeSymbol)s.Method.ReturnType;
        var type = rt.TypeArguments.FirstOrDefault();
        if (s.Error != null)
            return rt.Name + ".FromException" + (type == null ? "" : "<" + TypeName(type) + ">") + "(new " + TypeName(s.Error) + "())";
        return type == null ? rt.Name + ".CompletedTask" : rt.Name + ".FromResult(" + literal + ")";
    }

    static string VerifyCall(Stub s, Profile p)
    {
        string lib = p.Mock;
        return lib switch
        {
            "Manual" => Equal(p, true).Replace("actual", "(" + s.Receiver.Local + ".Calls_" + ManualFake.Slot(s.Method) + " == "+s.Count+")"),
            "Moq" => s.Receiver.Local + ".Verify("+Lambda(s)+" => "+Lambda(s)+"." + Member(s, lib) + ", "+(s.Count==1?"Times.Once()":"Times.Exactly("+s.Count+")")+");",
            "FakeItEasy" => "A.CallTo(() => " + s.Receiver.Local + "." + Member(s, lib) + ").MustHaveHappened("+s.Count+", Times.Exactly);",
            _ => (Async(s.Method.ReturnType)?"_ = ":"") + s.Receiver.Local + ".Received("+s.Count+")." + Member(s, lib) + ";"
        };
    }

    static string Throws(Profile p, string type, bool async, bool modernMSTest)
    {
        if (p.Assertions == "FluentAssertions")
            return (async ? "await " : "") + "act.Should()." + (async ? "ThrowExactlyAsync" : "ThrowExactly") + "<" + type + ">();";
        if (p.Assertions == "Shouldly")
            return (async ? "await " : "") + "Should." + (async ? "ThrowAsync" : "Throw") + "<" + type + ">(act);";
        if (p.Framework == "NUnit")
            return "Assert." + (async ? "ThrowsAsync" : "Throws") + "<" + type + ">(" + (async ? "async () => await act()" : "() => act()") + ");";
        string api = p.Framework == "MSTest" ? (modernMSTest ? "ThrowsExactly" : "ThrowsException") : "Throws";
        return (async ? "await " : "") + "Assert." + api + (async ? "Async" : "") + "<" + type + ">(act);";
    }

    static string NonNull(Profile p) => p.Assertions switch
    {
        "FluentAssertions" => "actual.Should().NotBeNull();",
        "Shouldly" => "actual.ShouldNotBeNull();",
        _ => p.Framework switch
        {
            "NUnit" => "Assert.That(actual, Is.Not.Null);",
            "MSTest" => "Assert.IsNotNull(actual);",
            _ => "Assert.NotNull(actual);"
        }};
    static string Equal(Profile p, object? expected)
    {
        if(expected is bool flag && p.Assertions=="Native" && p.Framework=="xUnit")return flag ? "Assert.True(actual);" : "Assert.False(actual);";
        var v = Literal(expected);
        if (expected == null)
            return p.Assertions switch
            {
                "FluentAssertions" => "actual.Should().BeNull();",
                "Shouldly" => "actual.ShouldBeNull();",
                _ => p.Framework switch
                {
                    "NUnit" => "Assert.That(actual, Is.Null);",
                    "MSTest" => "Assert.IsNull(actual);",
                    _ => "Assert.Null(actual);"
                }};
        return p.Assertions switch
        {
            "FluentAssertions" => "actual.Should().Be(" + v + ");",
            "Shouldly" => "actual.ShouldBe(" + v + ");",
            _ => p.Framework switch
            {
                "NUnit" => "Assert.That(actual, Is.EqualTo(" + v + "));",
                "MSTest" => "Assert.AreEqual(" + v + ", actual);",
                _ => "Assert.Equal(" + v + ", actual);"
            }};
    }
}
