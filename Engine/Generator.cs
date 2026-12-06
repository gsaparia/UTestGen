using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;
public record Scenario(string Name, string Status, string Evidence, string Source)
{
    public string Oracle { get; init; } = "Inferred from production code";
}
public record Output(string ClassName, string Code, List<Scenario> Scenarios, List<string> Notes)
{
    public IReadOnlyList<Scenario> AnalysisGaps { get; init; } = [];
    public IEnumerable<Scenario> Outcomes => Scenarios.Concat(AnalysisGaps);
}
internal record Variant(string Name, int Parameter = -1, Value? Value = null, Choice? Choice = null, Variant? Other = null, bool Boundary = false);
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
        var gaps = new List<Scenario>();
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
        var contractHelpers=new HashSet<string>();
        var fixtureFields = new List<string>();
        var fixtureSetup = new List<string>();
        var fieldNames = new Dictionary<(string Type,string Parameter),string>();
        var resolvedTargets=new List<Target>();
        foreach(var requested in targets.DistinctBy(t=>t.Key))
        {
            if(requested.Method.IsAbstract && requested.Method.MethodKind!=MethodKind.Constructor)
            {
                var implementations=await ImplementationTargets.Find(requested,ct);
                if(implementations.Count==0)resolvedTargets.Add(requested);
                else foreach(var implementation in implementations)notes.Add(requested.Method.ToDisplayString()+" → "+implementation.Method.ToDisplayString());
                resolvedTargets.AddRange(implementations);
            }
            else if(requested.Method.ContainingType.IsAbstract && !requested.Method.IsStatic && requested.Method.MethodKind!=MethodKind.Constructor)
            {
                var receivers=await ImplementationTargets.Receivers(requested,ct);
                if(receivers.Count==0)resolvedTargets.Add(requested);
                resolvedTargets.AddRange(receivers);
            }
            else resolvedTargets.Add(requested);
        }
        foreach (var t in resolvedTargets.DistinctBy(t => (t.Key,t.Method.ToDisplayString(),t.ReceiverType?.ToDisplayString())))
        {
            ct.ThrowIfCancellationRequested();
            int firstRow = rows.Count;
            int firstNote = notes.Count;
            bool hasContract = false;
            try
            {
                bool contract=hasContract=ContractExamples.Add(t,profile,rows,members,contractHelpers,imports,existing);
                if(t.Syntax is CompilationUnitSyntax)
                {
                    className=Clean(t.Project.Name)+"HostGeneratedTests";
                    if(contract)continue;
                    if(HostHeaders.Find(t.Syntax,t.Model).Count==0)
                    {
                        if(ControllerHost.Body(t,profile,ct) is {} hostBody)
                        {
                            if(compilation?.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory`1")==null)
                                notes.Add("Controller host tests require Microsoft.AspNetCore.Mvc.Testing. Export runnable project adds the host package.");
                            string hostName="Startup_MapsControllerActions";
                            var hostSource=Attribute(profile)+"\npublic void "+hostName+"()\n{\n"+Indent(hostBody,4)+"\n}";
                            members.Add(hostSource); rows.Add(new(hostName,"New candidate","Controller endpoint metadata",hostSource));
                            continue;
                        }
                        notes.Add(t.Project.Name+" / Application startup — Supply a host fixture and an independently expected route or startup effect.");
                        continue;
                    }
                    string? reason=compilation!=null && compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory`1")==null ?
                        "Requires Microsoft.AspNetCore.Mvc.Testing and a project reference to the web application." : null;
                    if(reason!=null){notes.Add(t.Project.Name+" / HTTP response headers — "+reason);continue;}
                    if(compilation==null)notes.Add("The host test requires Microsoft.AspNetCore.Mvc.Testing. Export runnable project adds the host package.");
                    string name="Home_ResponseContainsConfiguredHeaders";
                    var source=Attribute(profile)+"\npublic "+("async Task ")+name+"()\n{\n"+Indent(HostHeaders.Body(t,profile),4)+"\n}";
                    rows.Add(new(name,"New candidate","In-process HTTP integration",source));
                    members.Add(source);
                    continue;
                }
                if(contract && t.Method.MethodKind==MethodKind.Constructor)continue;
                Inspect(t, suite, notes, ct);
                foreach (var type in t.Method.Parameters.Select(p => p.Type).Append(t.Method.ContainingType).Append(t.Method.ReturnType).Concat(t.Method.ContainingType.InstanceConstructors.SelectMany(c => c.Parameters).Select(p => p.Type)))
                {
                    if (type.ContainingNamespace is { IsGlobalNamespace: false } ns && type.SpecialType == SpecialType.None)
                        imports.Add(ns.ToDisplayString());
                }

                List<(string Scenario,string Body)> contracts=[];
                try { contracts=await ControllerContracts.Read(t,profile,ct); }
                catch(Review blocked) { notes.Add(t.Method.Name+" / Controller fixture — "+blocked.Message); }
                var candidates=GenericTargets.IsOpen(t.Method)?await GenericTargets.Find(t,compilation,ct):[t];
                if(candidates.Count==0)notes.Add(t.Method.Name+" / Generic arguments — No accessible closed usage was found. Add a concrete example to a loaded project.");
                foreach(var candidate in candidates)
                {
                    if(candidate!=t)notes.Add(t.Method.Name+" · Concrete generic selection: "+candidate.Method.ToDisplayString());
                    try { Emit(candidate, contracts, compilation, profile, existing, missingOnly, rows, notes, members, fixtureFields, fixtureSetup, fakes, fieldNames, modernMSTest, ct); }
                    catch(Review e){notes.Add(candidate.Method.ToDisplayString()+" / Unresolved member — "+e.Message);}
                }

            }
            catch (Exception e)when (e is not OperationCanceledException)
            {
                notes.Add(t.Method.Name + " / Unresolved member — " + e.Message);
            }
            finally
            {
                bool hasTests = hasContract || rows.Count > firstRow;
                foreach (var note in notes.Skip(firstNote).Where(n => n.Contains(" / ") && n.Contains(" — ")))
                {
                    var parts = note.Split(" — ", 2);
                    gaps.Add(new Scenario(parts[0], hasTests ? "Analysis gap" : "Blocked", parts[1], string.Empty)
                        { Oracle = "Unverified" });
                }
                foreach(var group in rows.Skip(firstRow).GroupBy(row => row.Oracle))
                    notes.Add(t.Method.ToDisplayString()+" · "+group.Key+" · "+group.Count()+" generated scenarios (execution requires run evidence).");
            }
        }

        if((contractHelpers.Any(s=>s.Contains(".UseInMemoryDatabase(")) || rows.Any(r=>r.Source.Contains(".UseInMemoryDatabase("))) &&
            compilation?.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions")==null)
            notes.Add("In-memory EF scenarios require Microsoft.EntityFrameworkCore.InMemory in the test project. Export runnable project adds the provider.");
        if(rows.Any(r=>r.Source.Contains(".UseInMemoryDatabase("))) {imports.Add("Microsoft.EntityFrameworkCore"); imports.Add("System.Linq");}
        if (rows.Any(r=>r.Source.Contains(".ToArray()",StringComparison.Ordinal))) imports.Add("System.Linq");
        if(rows.Any(row=>row.Source.Contains("command.Protected()"))) { imports.Add("Moq.Protected"); imports.Add("Microsoft.EntityFrameworkCore"); }
        if (missingOnly) className += "Missing";
        var setup = "";
        if (fixtureFields.Count > 0)
        {
            var method = profile.Setup == "Constructor" || profile.Framework == "xUnit" ? "public " + className + "()" : profile.Framework == "NUnit" ? "[SetUp]\npublic void Initialize()" : "[TestInitialize]\npublic void Initialize()";
            setup = string.Join("\n", fixtureFields.Distinct()) + "\n\n" + method + "\n{\n" + string.Join("\n", fixtureSetup.Distinct().Select(x => "    " + x)) + "\n}";
        }

        var body = string.Join("\n\n", fakes.Concat(contractHelpers).Concat(new[] { setup }).Concat(members).Where(x => x.Length != 0));
        var code = string.Join("\n", imports.Select(s => SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(s)).NormalizeWhitespace().ToFullString())) + "\n\nnamespace UTestGen.Generated\n{\n" + (profile.Framework == "MSTest" ? "    [TestClass]\n" : "") + "    public class " + className + "\n    {\n" + Indent(body, 8) + "\n    }\n}\n";
        if(rows.Any(r=>r.Source.Contains("global::System.Console.SetOut(")))
        {
            var collection=className+"ConsoleCollection";
            var attribute=profile.Framework switch {"NUnit"=>"[NonParallelizable]", "MSTest"=>"[DoNotParallelize]",
                _=>"[Collection(nameof("+collection+"))]"};
            code=code.Replace("    public class "+className+"\n","    "+attribute+"\n    public class "+className+"\n",StringComparison.Ordinal);
            if(profile.Framework=="xUnit")code+="\nnamespace UTestGen.Generated\n{\n    [CollectionDefinition(nameof("+collection+"), DisableParallelization = true)]\n    public sealed class "+collection+" { }\n}\n";
        }
        code = await ReadableCode.Format(code, suite?.Project ?? targets[0].Project, rows, missingOnly, ct);
        ContractExamples.IncludeHelpers(rows,contractHelpers);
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
        if(rows.Count==0 && targets is [var selected] && selected.Method.MethodKind==MethodKind.Constructor &&
            selected.Method.ContainingType.InstanceConstructors.Count(c=>c.DeclaredAccessibility==Accessibility.Public)==1)
        {
            foreach(var member in selected.Method.ContainingType.GetMembers().OfType<IMethodSymbol>()
                .Where(m=>m.MethodKind==MethodKind.Ordinary && !m.IsStatic && m.DeclaredAccessibility==Accessibility.Public))
            {
                ct.ThrowIfCancellationRequested();
                if(member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is not MethodDeclarationSyntax syntax ||
                    !selected.Model.Compilation.ContainsSyntaxTree(syntax.SyntaxTree))continue;
                var target=new Target(member,syntax,selected.Model.Compilation.GetSemanticModel(syntax.SyntaxTree),selected.Project);
                var candidate=await Generate([target],suite,existing,missingOnly,ct);
                if(candidate.Code.Length==0 || candidate.Notes.FirstOrDefault()?.Contains("compiler error")==true)continue;
                candidate.Notes.Add("Constructor exercised through "+member.Name+" using the supplied dependencies.");
                return candidate;
            }
        }
        if(rows.Count==0 || missingOnly && rows.All(r=>r.Status=="Existing"))
        {
            code=string.Empty;
            if(rows.Count>0)notes.Add("All generated scenarios match existing tests. Clear Missing only to preview them.");
        }
        return new(className, code, rows, notes.Distinct().ToList()) { AnalysisGaps = gaps.Distinct().ToArray() };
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
        var flags=parameters.Where(p=>p.Type.SpecialType==SpecialType.System_Boolean).ToArray();
        if(flags.Length is >=3 and <=6)
            for(int mask=0;mask<1<<flags.Length;mask++)
            {
                Variant? settings=null;
                foreach(var flag in flags.Reverse())
                {
                    bool enabled=(mask&(1<<Array.IndexOf(flags,flag)))!=0;
                    settings=new(flag.Name+(enabled?"True":"False")+(settings?.Name??""),flag.Ordinal,new(Literal(enabled),enabled),Other:settings);
                }
                yield return settings!;
            }
        foreach(var p in parameters.Where(p=>p.Type.SpecialType==SpecialType.System_String))
            foreach(var length in ScenarioInputs.Lengths(t,p).Distinct())
                foreach(var (n,c) in new[]{(length,'a'),(length-1,'a'),(length+1,'a'),(length,' ')}.Where(pair=>pair.Item1>=0))
                    yield return new(p.Name+(c==' '?"WhitespaceLength":"Length")+n,p.Ordinal,
                        new("new string("+Literal(c)+", "+n+")",new string(c,n)),Boundary:true);
        yield return new("ValidInput");
        var scope = t.Syntax is TypeDeclarationSyntax td ? (SyntaxNode? )td.ParameterList ?? td : t.Syntax;
        var constants = scope.DescendantNodes().OfType<ExpressionSyntax>().Select(n => t.Model.GetConstantValue(n)).Where(x => x.HasValue).Select(x => x.Value).Distinct().Take(24).ToList();
        foreach (var p in t.Method.Parameters)
        {
            var type = p.Type;
            if(type.SpecialType==SpecialType.System_Object)
                foreach(var concrete in t.Method.TypeArguments.Where(a=>!Open(a)))
                {
                    Value sample;
                    try {sample=Make(concrete);}catch(Review){continue;}
                    yield return new(p.Name+"Is"+concrete.Name,p.Ordinal,sample);
                }
            if(type.ToDisplayString()=="System.Type")
                foreach(var kind in new[]{typeof(int),typeof(List<int>),typeof(int[]),typeof(Dictionary<string,int>),typeof(IDictionary<int,string>)})
                    yield return new(p.Name+(kind.IsArray?"Array":kind.IsGenericType?"Generic":"ValueType"),p.Ordinal,new(Literal(kind),kind));
            var name = Clean(p.Name);
            if(type is INamedTypeSymbol {TypeKind:TypeKind.Enum} enumType)
            {
                var fields = type.GetMembers().OfType<IFieldSymbol>().Where(f=>f.HasConstantValue).ToArray();
                foreach(var field in fields)
                    yield return new(name+field.Name,p.Ordinal,new(TypeName(type)+"."+Id(field.Name),field.ConstantValue));
                if (scope.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(call =>
                    t.Model.GetSymbolInfo(call).Symbol is IMethodSymbol {Name:"IsDefined",ContainingType.SpecialType:SpecialType.System_Enum}))
                {
                    var defined = fields.Select(f=>Convert.ToDecimal(f.ConstantValue)).ToHashSet();
                    var missing = Enumerable.Range(0, 128).FirstOrDefault(i=>!defined.Contains(i), -1);
                    if (missing >= 0 && Numeric(enumType.EnumUnderlyingType!.SpecialType,missing) is {} numeric)
                        yield return new(name+"Undefined",p.Ordinal,new("("+TypeName(type)+")"+missing,numeric.Data));
                }
            }
            if (type.IsReferenceType)
                yield return new(name + "Null", p.Ordinal, new("null!", null));
            if (type.SpecialType == SpecialType.System_Boolean)
                yield return new(name + "False", p.Ordinal, new("false", false));
            if (type.SpecialType == SpecialType.System_Decimal && scope.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Any(call=>t.Model.GetSymbolInfo(call).Symbol is IMethodSymbol {Name:"Round",ContainingType.SpecialType:SpecialType.System_Decimal}))
                foreach (var amount in new[]{19.95m,19.945m,19.955m,-19.945m})
                    yield return new(name+"Fraction"+Clean(Literal(amount)),p.Ordinal,new(Literal(amount),amount),Boundary:true);
            if (type.SpecialType == SpecialType.System_Decimal && scope.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>()
                .Any(b=>new[]{b.Left,b.Right}.Any(side=>SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(side).Symbol,p))))
                foreach (var amount in new[]{0.01m, 19.95m, -0.01m})
                    yield return new(name + "Fraction" + Clean(amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), p.Ordinal,
                        new(amount.ToString(System.Globalization.CultureInfo.InvariantCulture)+"m",amount),Boundary:true);
            if(type.SpecialType==SpecialType.System_Int32)
                foreach(var value in scope.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Select(n=>t.Model.GetSymbolInfo(n).Symbol).OfType<IFieldSymbol>().Where(f=>f.IsStatic && f.IsReadOnly)
                    .SelectMany(f=>f.DeclaringSyntaxReferences).Select(r=>r.GetSyntax()).OfType<VariableDeclaratorSyntax>()
                    .SelectMany(v=>v.Initializer?.Value.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>()??[])
                    .Select(l=>l.Token.Value).OfType<int>().Distinct())
                    yield return new(name+"Is"+Clean(value.ToString()),p.Ordinal,new(Literal(value),value));
            if (Numeric(type.SpecialType, 0) != null)
            {
                var boundaries=TestQuality.Neighbors(t,p).ToHashSet();
                var bounds = boundaries.Concat(new[]
                {
                    0,
                    -1,
                    1
                }).Concat(scope.DescendantNodesAndSelf().Any(n=>n is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax) ? new[]{2,3,5} : Array.Empty<int>()).Concat(constants.OfType<int>().SelectMany(x => new[] { x, unchecked(x - 1), unchecked(x + 1) })).Distinct();
                foreach (int n in bounds)
                    if (Numeric(type.SpecialType, n)is { } number)
                        yield return new(name + (n < 0 ? "Minus" : "Is") + Math.Abs((long)n), p.Ordinal, number, Boundary:boundaries.Contains(n));
            }

            if (type.SpecialType == SpecialType.System_String)
                foreach (var s in new[]
                {
                    "",
                    " "
                }.Concat(constants.OfType<string>()).Concat(constants.OfType<char>().Select(c=>"x"+c+"y")).Distinct())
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
            if(Element(type) is {SpecialType:SpecialType.System_Int32} intElement)
            {
                var elements=new[]{-1,0,1,2}.Concat(constants.OfType<int>().Take(4)).Distinct().ToArray();
                string template=type is IArrayTypeSymbol?"new int[]":"new global::System.Collections.Generic.List<int>";
                foreach(var list in new[]{elements,elements.Reverse().ToArray()})
                    yield return new(name+(list==elements?"MixedValues":"ReversedValues"),p.Ordinal,
                        new(template+" { "+string.Join(", ",list)+" }",list.Cast<object?>().ToArray()));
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

        foreach(var access in scope.DescendantNodes().Where(n=>n is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax))
            if(t.Model.GetSymbolInfo(access).Symbol is IPropertySymbol {Type.SpecialType:SpecialType.System_Boolean,ContainingType.TypeKind:TypeKind.Interface} prop)
                yield return new(prop.Name+"False",Choice:new(access.SpanStart,false));
        foreach (var call in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (t.Model.GetSymbolInfo(call).Symbol is not IMethodSymbol m || !Mockable(m.ContainingType))
                continue;
            var result = Async(m.ReturnType) ? ((INamedTypeSymbol)m.ReturnType).TypeArguments.FirstOrDefault() : m.ReturnType;
            foreach(var setting in DependencyInputs.For(t,call,m,result))yield return setting;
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

    static void Emit(Target t, List<(string Scenario,string Body)> contracts, Compilation? destination, Profile profile, IReadOnlyList<Existing> existing, bool missingOnly, List<Scenario> rows, List<string> notes, List<string> members, List<string> fields, List<string> setups, HashSet<string> fakes, Dictionary<(string Type,string Parameter),string> fieldNames, bool modernMSTest, CancellationToken ct)
    {
        var m = t.Method;
        var type = t.ReceiverType??m.ContainingType;
        if(GenericTargets.IsOpen(m))throw new Review("Concrete generic arguments are required.");
        if(m.Parameters.Any(p=>p.RefKind is not (RefKind.None or RefKind.Out)))throw new Review("A fixture must specify the incoming and outgoing values of by-reference parameters.");

        var isCtor = m.MethodKind == MethodKind.Constructor;
        var ctor = isCtor ? m : m.IsStatic ? null : type.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public || c.DeclaredAccessibility == Accessibility.Internal).OrderBy(c => c.DeclaredAccessibility == Accessibility.Public ? 0 : 1).ThenBy(c => c.Parameters.Length).FirstOrDefault();
        string construct="new "+TypeName(type);
        if(ctor?.DeclaredAccessibility==Accessibility.Internal &&
            (destination==null || !ctor.ContainingAssembly.GivesAccessTo(destination.Assembly)))
        {
            var factory=type.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(candidate =>
            {
                if(candidate.DeclaredAccessibility!=Accessibility.Public || !candidate.IsStatic || candidate.IsGenericMethod ||
                    !SymbolEqualityComparer.Default.Equals(candidate.ReturnType,type) || candidate.Parameters.Length!=ctor.Parameters.Length ||
                    candidate.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is not MethodDeclarationSyntax method ||
                    !t.Model.Compilation.ContainsSyntaxTree(method.SyntaxTree))return false;
                var body=method.ExpressionBody?.Expression ?? (method.Body?.Statements is [ReturnStatementSyntax ret]?ret.Expression:null);
                if(body is not BaseObjectCreationExpressionSyntax {ArgumentList:{} list,Initializer:null} creation ||
                    list.Arguments.Count!=ctor.Parameters.Length)return false;
                var model=t.Model.Compilation.GetSemanticModel(method.SyntaxTree);
                return SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(creation,ct).Symbol?.OriginalDefinition,ctor.OriginalDefinition) &&
                    list.Arguments.Select((arg,i)=>arg.NameColon==null && model.GetSymbolInfo(arg.Expression,ct).Symbol is IParameterSymbol p &&
                        p.Ordinal==i && SymbolEqualityComparer.Default.Equals(p.Type,ctor.Parameters[i].Type)).All(matches=>matches);
            });
            if(factory==null)throw new Review("The selected constructor requires friend access or a public factory forwarding its arguments.");
            construct=TypeName(type)+"."+Id(factory.Name);
        }
        if (!m.IsStatic && (ctor == null || type.IsAbstract || m.IsAbstract))
        {
            var examples=EffectFixture.Read(t,profile,modernMSTest,destination).ToList();
            foreach(var effect in examples)AddFixture(effect);
            if(examples.Count>0)return;
            throw new Review(m.IsAbstract || type.TypeKind==TypeKind.Interface?"No accessible concrete source implementation or destination fixture was found for this contract.":
                "No constructible receiver was found. Supply a scenario factory returning a configured Sut.");
        }
        var query = ProviderQuery.Describe(t, ctor, destination, ct);
        var relational=query?.CanRun==true ? [] : SeededReads.Read(t,ctor,destination,profile).Concat(SeededReads.StorageBoundaries(t,ctor,destination,profile)).Concat(RelationalExamples.Read(t,ctor,destination,profile)).Concat(BulkCommandTests.Read(t,ctor,profile)).ToList();
        if(relational.Count>0)
        {
            if(relational.Any(plan=>plan.Scenario.StartsWith("MissingRow_") && !plan.Body.Contains("command.Protected()")))notes.Add(m.Name+" · Generated an in-memory test for the missing-row path.");
            foreach(var (scenario,body) in relational)
            {
                var name=ReadableCode.Available(Clean(m.Name+"_"+scenario),rows.Select(r=>r.Name).ToHashSet());
                var source=Attribute(profile)+"\npublic async Task "+name+"()\n{\n"+Indent(body,4)+"\n}";
                members.Add(source);
                rows.Add(new(name,existing.Any(e=>!e.Skipped && e.Name==name && e.Calls.Contains(t.Key))?"Existing":"New candidate",body.Contains("command.Protected()")?"Recorded relational command":"Seeded in-memory EF query",source));
            }
            return;
        }
        var supplied=EffectFixture.Read(t,profile,modernMSTest,ctor?.Parameters.Any(p=>ProviderQuery.IsContext(p.Type as INamedTypeSymbol))==true ? null : destination).ToList();
        if (query != null && (query.CanRun || supplied.Count==0))
        {
            if(query.Reason!=null){notes.Add(m.Name+" / Provider query — "+query.Reason);return;}
            var name = ReadableCode.Available(Clean(m.Name) + "_SeededRows_ReturnsExpectedResults", rows.Select(r=>r.Name).ToHashSet());
            var source = Attribute(profile) + "\npublic " + "async Task " + name + "()\n{\n" + Indent(query.Body(profile), 4) + "\n}";
            var exact = existing.FirstOrDefault(e=>!e.Skipped && e.Name==name && e.Calls.Contains(t.Key));
            rows.Add(new(name, exact==null ? "New candidate" : "Existing", query.Reason ?? m.Name, source));
            members.Add(source);
            return;
        }
        var claimPlans=ClaimsResponse.Read(t,ctor,profile).ToList();
        var advanced=contracts;
        advanced.AddRange(claimPlans);
        try { advanced.AddRange(FrameworkContracts.Read(t,profile)); }
        catch(Review blocked) { notes.Add(m.Name+" / Framework fixture — "+blocked.Message); }
        try { advanced.AddRange(HttpTransportContracts.Read(t,ctor,profile)); }
        catch(Review blocked) { notes.Add(m.Name+" / HTTP transport fixture — "+blocked.Message); }
        advanced.AddRange(TokenRotation.Read(t,ctor,profile));
        advanced.AddRange(RepositoryContracts.Read(t,ctor,profile));
        foreach(var plan in advanced)
        {
            string name=ReadableCode.Available(Clean(m.Name)+"_"+plan.Scenario,rows.Select(r=>r.Name).ToHashSet());
            var source="[Fact]\npublic "+(plan.Body.Contains("await ",StringComparison.Ordinal)?"async Task ":"void ")+name+"()\n{\n"+Indent(plan.Body,4)+"\n}";
            bool covered=existing.Any(e=>!e.Skipped && e.Calls.Contains(t.Key) && e.Name==name);
            rows.Add(new(name,covered?"Existing":"New candidate",plan.Scenario,source){Oracle=plan.Scenario=="EndpointRequiresDeclaredPolicy" ? "Endpoint metadata expectation" : "Inferred from production code"});
            members.Add(source);
        }
        if(claimPlans.Count>0)return;
        var bindings=ConstructorProjection.Bindings(t).ToArray();
        bool omittedConstructor=false;
        var traces = new HashSet<string>();
        var concreteCases = new HashSet<string>();
        var projectedFields=new HashSet<(string Trace,string Path,string Value)>();
        var observedDecisions = new HashSet<string>();
        var localRows = advanced.Count;
        void AddFixture((string Name,string Outcome,string Body) effect)
        {
            var name=ReadableCode.Available(Clean(TestQuality.Name(profile,m.Name,effect.Name,effect.Outcome)),rows.Select(r=>r.Name).ToHashSet());
            var source=Attribute(profile)+"\npublic "+(effect.Body.Contains("await ",StringComparison.Ordinal)?"async Task ":"void ")+name+"()\n{\n"+Indent(effect.Body,4)+"\n}";
            rows.Add(new(name,existing.Any(e=>!e.Skipped && e.Name==name && e.Calls.Contains(t.Key))?"Existing":"New candidate",effect.Name,source){Oracle="Supplied fixture expectation"});
            members.Add(source);

        }
        foreach(var effect in supplied){AddFixture(effect);localRows++;}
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
        var qualifiedChoices=from input in single where input.Boundary && input.Value?.Data is string str && !string.IsNullOrWhiteSpace(str)
                             from decision in single where decision.Choice!=null
                             select input with {Name=input.Name+"_"+decision.Name,Choice=decision.Choice};
        var objects = PropertyInputs.For(t,notes,ct).ToList();
        var objectMocks = from input in objects from decision in single where decision.Choice!=null
                          select input with { Name=input.Name+"And"+decision.Name, Choice=decision.Choice };
        var combinedInputs = from input in objects from scalar in single
                             where scalar.Parameter>=0 && scalar.Other==null && scalar.Value!=null &&
                                 m.Parameters[scalar.Parameter].Type.SpecialType!=SpecialType.None
                             select scalar with {Name=input.Name+"And"+TestQuality.Pascal(scalar.Name),Other=input};
        IEnumerable<Variant> BoundedCombinations(IEnumerable<Variant> plans,string description)
        {
            int count=0;
            foreach(var candidate in plans)
            {
                if(++count>256){notes.Add(m.Name+" · "+description+" reached 256 combinations. Review remaining branch evidence.");yield break;}
                yield return candidate;
            }
        }
        var failures=new Dictionary<string,List<string>>();
        foreach (var variant in single.Concat(objects).Concat(BoundedCombinations(objectMocks,"Property and mock search")).Concat(BoundedCombinations(combinedInputs,"Property and scalar search")).Concat(qualifiedChoices.Take(80)).Concat(pairs).Concat(NestedInputs.For(t,single,ct)))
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
                    if(input && p.RefKind==RefKind.Out)
                    {
                        arrange.Add(TypeName(p.Type)+(p.Type.IsReferenceType && p.NullableAnnotation==NullableAnnotation.Annotated?"?":"")+" "+local+";");
                        inputs.Add("out");
                        return local;
                    }
                    Value v;
                    Variant? setting=input?variant:null;
                    while(setting!=null && setting.Parameter!=p.Ordinal)setting=setting.Other;
                    if(setting?.Value is {} selectedValue)v=selectedValue;
                    else if (!input && p.Type is INamedTypeSymbol option && option.OriginalDefinition.ToDisplayString()=="Microsoft.Extensions.Options.IOptions<TOptions>" &&
                        option.TypeArguments[0] is INamedTypeSymbol settings && settings.InstanceConstructors.Any(c=>c.Parameters.Length==0 && c.DeclaredAccessibility==Accessibility.Public) &&
                        !settings.GetMembers().OfType<IPropertySymbol>().Any(prop=>prop.IsRequired))
                    {
                        var configured = PropertyInputs.ReadFixture(t,settings);
                        arrange.Add("var "+local+" = global::Microsoft.Extensions.Options.Options.Create("+configured.Code+");");
                        env[p.Name]=new Instance(p.Type,new Dictionary<string,object?> { ["Value"] = configured.Data });
                        return local;
                    }
                    else if(FrameworkValues.Make(p.Type) is {} framework)v=framework;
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
                        if(input)
                        {
                            try { v=Make(p.Type); }
                            catch(Review) when(p.Type is INamedTypeSymbol {TypeKind:TypeKind.Class,IsAbstract:false})
                            {
                                try { v=ServiceFixture.MakeDependency(p.Type,profile); }
                                catch(Review) when(t.Syntax is MethodDeclarationSyntax declaration &&
                                    !declaration.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n=>n.Identifier.ValueText==p.Name))
                                { v=new("null!",null); }
                            }
                        }
                        else v=ServiceFixture.MakeDependency(p.Type,profile);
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
                    arrange.Add("var "+sutName+" = " + construct + "(" + string.Join(", ", ctorArgs) + ");");
                }

                var args = m.Parameters.Select(p => Bind(p, true)).ToArray();
                var explicitMember=m.ExplicitInterfaceImplementations.FirstOrDefault();
                var invocationTarget=explicitMember!=null?"(("+TypeName(explicitMember.ContainingType)+")"+sutName+")":m.IsStatic?TypeName(type):sutName;
                var callArgs=m.Parameters.Select(p=>(p.RefKind==RefKind.Out?"out ":"")+args[p.Ordinal]).ToArray();
                string call = isCtor ? construct + "(" + string.Join(", ", callArgs) + ")" : invocationTarget + "." + MethodName(explicitMember??m) + "(" + string.Join(", ", callArgs) + ")";
                if (Async(m.ReturnType))
                    call = "await " + call;
                if(t.Syntax.DescendantNodes().OfType<YieldStatementSyntax>().Any() && Element(m.ReturnType)!=null)
                    call="global::System.Linq.Enumerable.ToArray("+call+")";
                var eval = new PathEvaluator(t, env, variant.Choice, ct);
                bool fluent=false;
                var state=StateAssignments.Assertion(t,profile,sutName,args,ctor,ctorArgs,arrange,m.Parameters.Select(p=>env.TryGetValue(p.Name,out var inputValue) && inputValue==null).ToArray(),out fluent) ?? ObservableState.Assertion(t,profile,sutName,args);
                object? expected = null;
                ITypeSymbol? error = null;
                ObjectProjection? exceptionShape=null;
                try
                {
                    if(state==null)expected = eval.Run();
                    if(expected is QuerySample queryResult)expected=queryResult.Items;
                }
                catch (Raised ex)
                {
                    error = ex.Type; exceptionShape=ex.Projection;
                }

                bool async = Async(m.ReturnType);
                bool noReturn = !isCtor && (m.ReturnsVoid || async && ((INamedTypeSymbol)m.ReturnType).TypeArguments.Length == 0);
                if (isCtor && error==null && bindings.Length==0)
                {
                    omittedConstructor=true;
                    continue;
                }
                if(expected is HttpResult {ValidationErrors:not null})
                {
                    if(profile.Mock!="Moq")throw new Review("A configured MVC ProblemDetailsFactory is required for this validation response.");
                    var factory=ReadableCode.Available("problemDetailsFactory",used);
                    arrange.Add(sutName+".ControllerContext = new global::Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new global::Microsoft.AspNetCore.Http.DefaultHttpContext() };");
                    arrange.Add("var "+factory+" = new global::Moq.Mock<global::Microsoft.AspNetCore.Mvc.Infrastructure.ProblemDetailsFactory>();");
                    arrange.Add(factory+".Setup(f => f.CreateValidationProblemDetails("+sutName+".HttpContext, "+sutName+".ModelState, null, null, null, null, null)).Returns(() => new global::Microsoft.AspNetCore.Mvc.ValidationProblemDetails("+sutName+".ModelState) { Status = 400 });");
                    arrange.Add(sutName+".ProblemDetailsFactory = "+factory+".Object;");
                }
                if(eval.UserClaims.Count>0)
                {
                    var claims=string.Join(", ",eval.UserClaims.Select(kv=>"new global::System.Security.Claims.Claim("+Literal(kv.Key)+", "+Literal(kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))+")"));
                    arrange.Add(sutName+".ControllerContext = new global::Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new global::Microsoft.AspNetCore.Http.DefaultHttpContext { User = new global::System.Security.Claims.ClaimsPrincipal(new global::System.Security.Claims.ClaimsIdentity(new[] { "+claims+" }, \"Test\")) } };");
                }
                if (eval.PropertyValues.Keys.Any(k=>!eval.ManualGetters.ContainsKey(k)) && profile.Mock=="Manual")throw new Review("Provide a fake with configurable property getters.");
                foreach(var ((receiver,access),value) in eval.PropertyValues)
                    arrange.Add(profile.Mock switch {
                        "Manual"=>receiver.Local+"."+eval.ManualGetters[(receiver,access)]+" = "+value+";",
                        "Moq"=>receiver.Local+".SetupGet(x => x"+access+").Returns("+value+");",
                        "FakeItEasy"=>"A.CallTo(() => "+receiver.Local+access+").Returns("+value+");",
                        _=>receiver.Local+access+".Returns("+value+");"});
                var outChecks=new List<string>();
                if(error==null)
                    foreach(var p in m.Parameters.Where(p=>p.RefKind==RefKind.Out))
                    {
                        if(!env.TryGetValue(p.Name,out var assigned) || assigned is not (null or Type or SymbolType or string or int or bool or decimal))
                            throw new Review("Cannot establish the final value of out parameter "+p.Name+".");
                        outChecks.Add(PropertyEqual(profile,Literal(assigned),args[p.Ordinal]));
                    }
                if (eval.ConsoleLines.Count==0 && outChecks.Count==0 && state==null && error == null && noReturn && eval.Stubs.Count == 0 && !ScenarioInputs.UnreachedCalls(t,env,eval.Stubs).Any())
                    throw new Review("Void outcome needs an observable state change or interaction assertion.");
                var payload=expected is HttpResult response ? response.Payload : expected;
                var forwarded=payload!=null && error==null ? eval.Stubs.FirstOrDefault(s=>s.Result is Value value && ReferenceEquals(value.Data,payload) &&
                    (Async(s.Method.ReturnType)?((INamedTypeSymbol)s.Method.ReturnType).TypeArguments.FirstOrDefault():s.Method.ReturnType)?.IsReferenceType==true) : null;
                var returnElement=Element(m.ReturnType)??(m.ReturnType is INamedTypeSymbol {TypeArguments:[var e]} queryType && queryType.OriginalDefinition.ToDisplayString()=="System.Linq.IQueryable<T>"?e:null);
                bool sequence=expected is object?[] items && items.All(x=>x is null or int or string or bool or Type or SymbolType) && returnElement!=null;
                bool reflectedSequence=expected is object?[] reflectionItems && reflectionItems.Length>0 &&
                    reflectionItems.All(i=>i is System.Reflection.MemberInfo and not Type) &&
                    returnElement!=null && returnElement.ContainingNamespace.ToDisplayString()=="System.Reflection";
                sequence |= reflectedSequence;
                bool returnsSelf=ReferenceEquals(expected,eval.Self);
                bool emptyArray=expected is object[] {Length:0} && m.ReturnType is IArrayTypeSymbol {Rank:1};
                if (error == null && !isCtor && forwarded==null && !emptyArray && !sequence && expected is (Instance or Proxy or object[]))
                    throw new Review("Supply a domain equality assertion for the result.");
                var outcome = error != null ? "Throws" + error.Name : isCtor ? "CreatesInstance" : expected is RuntimeExpectation runtimeOutcome?runtimeOutcome.Outcome:expected is System.Linq.Expressions.Expression expressionResult?"Returns"+expressionResult.NodeType+"Expression":returnsSelf?"ReturnsSameInstance":emptyArray ? "ReturnsEmptyArray": sequence?"ReturnsSequence" : expected is ObjectProjection projected ? "Returns"+(projected.Type.IsAnonymousType?"ProjectedFields":projected.Type.Name) : forwarded!=null && expected is not HttpResult ? "ReturnsDependencyResult" : eval.ConsoleLines.Count>0?"WritesExpectedOutput":state!=null?"Updates"+(m.Parameters.FirstOrDefault() is {} changed?TestQuality.Pascal(changed.Name):"Configuration") : noReturn ? eval.Stubs.Count==0?"MakesNoDependencyCalls":"CallsDependency" : expected is HttpResult http ? "Returns"+http.Type.Split('.').Last() : expected == null ? "ReturnsNull" : expected is string text ? text.Length==0?"ReturnsEmptyString":string.IsNullOrWhiteSpace(text)?"ReturnsWhitespace":"Returns"+TestQuality.Pascal(Clean(text)) : "Returns" + Clean(expected.ToString()!);
                if(exceptionShape!=null && exceptionShape.Properties.TryGetValue("Status",out var code) && code is int statusCode && Enum.IsDefined(typeof(System.Net.HttpStatusCode),statusCode))
                    outcome="Throws"+error!.Name+"With"+(System.Net.HttpStatusCode)statusCode;
                if(expected is HttpResult { Status: 201, HasPayload:true })outcome="ReturnsCreatedWithBody";
                var signature = string.Join(",", eval.Trace) + "|" + outcome+"|"+string.Join("/",eval.Stubs.Select(s=>Index.Key(s.Method)+":"+s.Count+":"+string.Join(",",s.Arguments)));
                if(eval.ConsoleLines.Count>0)signature+="|"+string.Join("|",eval.ConsoleLines.Select(Literal));
                if(outChecks.Count>0)signature+="|"+string.Join("|",outChecks);
                if(expected is System.Linq.Expressions.Expression node)signature+="|"+node.NodeType+"|"+node.Type;
                var observations=eval.Trace.Count==0 && expected is ObjectProjection projection && projection.Properties.Values.Any(v=>v is ObjectProjection)
                    ? projection.Leaves().Select(p=>(signature,p.Path,Literal(p.Value))).ToArray() : [];
                if(observations.Length>0 && observations.All(projectedFields.Contains))continue;
                if(sequence)signature+="|"+string.Join("|",((object?[])expected!).Select(v=>reflectedSequence?ReflectionIdentity((System.Reflection.MemberInfo)v!):Literal(v)));
                if(expected is ObjectProjection shape)
                    signature+="|"+string.Join("|",shape.Leaves().OrderBy(p=>p.Path).Select(p=>p.Path+"="+Literal(p.Value)));
                var concreteKey=signature+"|inputs:"+string.Join("|",inputs.Select(value=>value.Length+":"+value));
                for(var part=variant;part!=null;part=part.Other)
                    if(part.Boundary && part.Parameter>=0)signature+="|"+part.Parameter+":"+inputs[part.Parameter];
                if(error!=null && variant.Name=="ValidInput" && single.Any(v=>v.Boundary && v.Value?.Data is string) && eval.Stubs.Count==0)continue;
                if(variant.Other!=null && m.Parameters.Length==2 && m.Parameters.All(p=>p.Type.TypeKind==TypeKind.Enum)) signature+="|"+variant.Name;
                if (concreteCases.Contains(concreteKey) || !traces.Add(signature))
                    continue;
                string expectedName=ReadableCode.Available("expectedResult",used);
                ITypeSymbol? responseType=null;
                List<(string Property,string Literal)> responseFields=[];
                foreach(var stub in eval.Stubs)
                {
                    if(ReferenceEquals(stub,forwarded) && stub.Result is Value value)
                    {
                        var resultType=Async(stub.Method.ReturnType)?((INamedTypeSymbol)stub.Method.ReturnType).TypeArguments[0]:stub.Method.ReturnType;
                        var creation=value.Code;
                        if(expected is HttpResult && profile.Framework=="xUnit")
                        {
                            responseType=resultType;
                            (creation,responseFields)=TestQuality.Payload(value,resultType);
                        }
                        arrange.Add(TypeName(resultType)+" "+expectedName+" = "+creation+";");
                        arrange.AddRange(StubCode(stub with {Result=new Value(expectedName,value.Data)},profile.Mock));
                    }
                    else arrange.AddRange(StubCode(stub,profile.Mock));
                }
                var methodName = isCtor ? type.Name : m.Name;
                var condition=TestQuality.Condition(t,variant,env,eval.Trace);
                var name=TestQuality.Name(profile,methodName,condition,outcome);
                var key = Hash(t.Key + "|" + signature);
                name=Clean(name);
                var previousName=Clean(profile.Naming.StartsWith("Should") ? "Should_"+outcome+"_When_"+variant.Name : methodName+"_"+variant.Name+"_"+outcome);
                var legacyName=previousName+"_"+key;
                if(error!=null && variant.Name=="ValidInput")
                    name=name.Replace("ValidInput",eval.PropertyValues.Keys.FirstOrDefault(k=>k.Access.StartsWith("[")).Access is {} setting ?
                        "Missing"+Clean(setting.Trim('[',']','"')) : "DefaultFixture",StringComparison.Ordinal);
                var usedMethods=rows.Select(r=>r.Name).ToHashSet();
                if(usedMethods.Contains(name))name+="_With"+(m.IsGenericMethod || m.ContainingType.IsGenericType?string.Join("And",m.ContainingType.TypeArguments.Concat(m.TypeArguments).Select(a=>Clean(a.Name))):m.Parameters.Length==0?"NoArguments":string.Join("And",m.Parameters.Select(p=>Clean(p.Type.Name))));
                name=ReadableCode.Available(name,usedMethods);
                var mapped = existing.Where(x => !x.Skipped && x.Calls.Contains(t.Key)).ToList();
                var fingerprint = error == null && !returnsSelf && !sequence && !emptyArray && !isCtor && !noReturn && forwarded==null && expected is not (HttpResult or ObjectProjection or System.Linq.Expressions.Expression or System.Reflection.MemberInfo) ? TestEvidence.Fingerprint(t.Key, inputs, eval.Stubs.Select(s => Index.Key(s.Method) + "=" + (s.Error == null ? StubLiteral(s) : s.Error.Name)), Literal(expected)) : null;
                var exact = mapped.FirstOrDefault(e => (e.Name == name || e.Name == previousName || e.Name == legacyName) || fingerprint != null && e.Evidence.Contains(fingerprint));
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
                    assert = state!=null ? state : noReturn ? string.Join("\n",eval.Stubs.Select(stub=>VerifyCall(stub,profile))) : expected is System.Linq.Expressions.Expression expression ?
                        PropertyEqual(profile,"global::System.Linq.Expressions.ExpressionType."+expression.NodeType,actualName+".NodeType")+"\n"+PropertyEqual(profile,Literal(expression.Type),actualName+".Type") :
                        expected is System.Reflection.MemberInfo info && expected is not Type ?
                        PropertyEqual(profile,Literal(info.Name),actualName+".Name")+"\n"+PropertyEqual(profile,Literal(info.DeclaringType),actualName+".DeclaringType") : returnsSelf?ReferenceAssertion(profile,sutName):emptyArray ? EmptyAssertion(profile,actualName) : reflectedSequence ? ReflectionSequenceAssertion(profile,(object?[])expected!,actualName) : sequence ? PropertyEqual(profile,"true","global::System.Linq.Enumerable.SequenceEqual("+actualName+", new "+TypeName(returnElement!)+"[] { "+string.Join(", ",((object?[])expected!).Select(Literal))+" })") : expected is ObjectProjection obj ? (obj.Type.IsAnonymousType ? AnonymousAssertions(profile,obj,actualName) : PropertyAssertions(profile,obj,m.ReturnType.SpecialType==SpecialType.System_Object || m.ReturnType.TypeKind==TypeKind.Interface ? "(("+TypeName(obj.Type)+")"+actualName+"!)" : actualName)) : expected is HttpResult responseResult ? HttpAssertion(profile,m.ReturnType,responseResult,forwarded==null ? null : expectedName,responseType,responseFields,used) : forwarded!=null ? ReferenceAssertion(profile,expectedName) : isCtor ? NonNull(profile) : Equal(profile, expected);
                }

                if(eval.ConsoleLines.Count>0 && error==null)
                {
                    var captured=ReadableCode.Available("capturedOutput",used);
                    var original=ReadableCode.Available("originalOutput",used);
                    arrange.Add("using var "+captured+" = new global::System.IO.StringWriter();");
                    arrange.Add("var "+original+" = global::System.Console.Out;");
                    act="try\n{\n    global::System.Console.SetOut("+captured+");\n    "+act+"\n}\nfinally\n{\n    global::System.Console.SetOut("+original+");\n}";
                    assert+="\n"+PropertyEqual(profile,string.Join(" + ",eval.ConsoleLines.Select(l=>Literal(l)+" + global::System.Environment.NewLine")),captured+".ToString()");
                    if(eval.Stubs.Count==0 && !ScenarioInputs.UnreachedCalls(t,env,eval.Stubs).Any())
                        assert=PropertyEqual(profile,string.Join(" + ",eval.ConsoleLines.Select(l=>Literal(l)+" + global::System.Environment.NewLine")),captured+".ToString()");
                }
                if(outChecks.Count>0)assert+="\n"+string.Join("\n",outChecks);
                if (state!=null && fluent && error==null)assert+="\n"+ReferenceAssertion(profile,sutName).Replace("actual",actualName,StringComparison.Ordinal);
                if (exceptionShape==null && expected is not ObjectProjection && (!noReturn || error != null)) assert=ReadableCode.RenameAssertion(assert,actualName,actName);
                if (isCtor && error==null && bindings.Length>0)
                    assert=string.Join("\n",bindings.Select(binding=>ValueAssertion(profile,args[binding.Parameter.Ordinal],actualName+"."+Id(binding.Property.Name))));
                if(!isCtor && (!noReturn || error!=null))
                    foreach(var observed in eval.Stubs)assert+="\n"+VerifyCall(observed,profile);
                if(!isCtor)
                    foreach(var missed in ScenarioInputs.UnreachedCalls(t,env,eval.Stubs))assert+="\n"+VerifyCall(missed,profile);
                assert=assert.TrimStart();
                if(profile.Mock=="Moq" && profile.Setup=="Arrange")
                    CompactUnusedMocks(arrange,act,assert);
                var source = "[" + decorator + "]\npublic " + (async ? "async Task " : "void ") + name + "()\n{\n" + Indent("// Arrange\n" + string.Join("\n", arrange) + "\n\n// Act\n" + act + "\n\n// Assert\n" + assert, 4) + "\n}";
                projectedFields.UnionWith(observations);
                concreteCases.Add(concreteKey);
                observedDecisions.UnionWith(eval.Trace);
                rows.Add(new(name, status, exact?.Name ?? likely?.Name ?? variant.Name, source));
                localRows++;
                members.Add(source);
            }
            catch (Review e)
            {
                if(!failures.TryGetValue(e.Message,out var variants))failures[e.Message]=variants=[];
                variants.Add(variant.Name);
            }
        }

        foreach(var (reason,variants) in failures)
            notes.Add(m.ToDisplayString()+" / "+variants[0]+(variants.Count>1?" (and "+(variants.Count-1)+" other arrangements)":"")+" — "+reason);
        if(SelectorGuard.Find(t,profile,modernMSTest) is {} guard && !rows.Any(row=>row.Name==guard.Scenario))
        {
            string source=Attribute(profile)+"\npublic void "+guard.Scenario+"()\n{\n"+Indent(guard.Body,4)+"\n}";
            var covered=existing.Any(e=>!e.Skipped && e.Name==guard.Scenario && e.Calls.Contains(t.Key));
            rows.Add(new(guard.Scenario,covered?"Existing":"New candidate","Forwarded selector null guard",source));
            members.Add(source);
            localRows++;
        }
        notes.AddRange(PathInventory.Describe(t,observedDecisions));
        if (omittedConstructor)notes.Add(type.Name+" — constructor has no independently asserted outcome. Select the class or a method that uses its dependencies.");
        if (localRows == 0 && !omittedConstructor && failures.Count==0)
        {
            var databaseReason=ProviderQuery.MissingFixture(t,ctor);
            var reason=databaseReason ?? notes.FirstOrDefault(n=>n.StartsWith(m.Name+" / "))?.Split(" — ",2).Last() ?? "An independent expected outcome is required.";
            notes.Add(m.Name+" / Unresolved scenario — "+reason);
        }
    }

    static void CompactUnusedMocks(List<string> arrange,string act,string assertion)
    {
        for(int i=arrange.Count-1;i>=0;i--)
        {
            var declaration=Regex.Match(arrange[i],@"^var (?<name>@?\w+) = new Mock<(?<type>.+)>\(\);$");
            if(!declaration.Success)continue;
            var name=declaration.Groups["name"].Value;
            var identifier=new Regex(@"(?<![\w@])"+Regex.Escape(name)+@"\b");
            if(identifier.IsMatch(act) || identifier.IsMatch(assertion))continue;
            var uses=arrange.Select((line,index)=>(line,index)).Where(x=>x.index!=i && identifier.IsMatch(x.line)).ToArray();
            if(uses.Length!=1 || !uses[0].line.Contains(name+".Object",StringComparison.Ordinal))continue;
            arrange[uses[0].index]=uses[0].line.Replace(name+".Object","Mock.Of<"+declaration.Groups["type"].Value+">()",StringComparison.Ordinal);
            arrange.RemoveAt(i);
        }
    }
    internal static string MethodName(IMethodSymbol method)=>Id(method.Name)+(method.IsGenericMethod?"<"+string.Join(", ",method.TypeArguments.Select(TypeName))+">":"");
    static string Attribute(Profile p)=>p.Framework switch {"NUnit"=>"[Test]","MSTest"=>"[TestMethod]",_=>"[Fact]"};
    internal static string PropertyEqual(Profile p,string expected,string actual)=>ValueAssertion(p,expected,actual);
    static string ReflectionIdentity(System.Reflection.MemberInfo member) =>
        member.DeclaringType?.FullName + "|" + member.MemberType + "|" + member;
    static string ReflectionSequenceAssertion(Profile profile, object?[] values, string actual)
    {
        var identities=values.Cast<System.Reflection.MemberInfo>().Select(ReflectionIdentity).Order(StringComparer.Ordinal).Select(Literal);
        var projection="global::System.Linq.Enumerable.Select("+actual+", member => member.DeclaringType?.FullName + \"|\" + member.MemberType + \"|\" + member)";
        var sorted="global::System.Linq.Enumerable.OrderBy("+projection+", identity => identity, global::System.StringComparer.Ordinal)";
        return PropertyEqual(profile,"true","global::System.Linq.Enumerable.SequenceEqual("+sorted+", new string[] { "+string.Join(", ",identities)+" })");
    }
    static string AnonymousAssertions(Profile profile, ObjectProjection projection, string body) =>
        string.Join("\n", projection.Properties.Select(p => ValueAssertion(profile, Literal(p.Value),
            (p.Value is bool ? "(bool)" : "") + body + "!.GetType().GetProperty(" + Literal(p.Key) + ")!.GetValue(" + body + ")!")));
    static string PropertyAssertions(Profile p,ObjectProjection shape,string variable)=>string.Join("\n",shape.Leaves().Select(kv=>
        ValueAssertion(p,Literal(kv.Value),variable+"."+kv.Path)));
    static string EmptyAssertion(Profile p,string actual)=>p.Assertions switch {
        "FluentAssertions"=>actual+".Should().BeEmpty();","Shouldly"=>actual+".ShouldBeEmpty();",
        _ when p.Framework=="xUnit"=>"Assert.Empty("+actual+");",_=>ValueAssertion(p,"0",actual+".Length")};
    static string ValueAssertion(Profile p,string expected,string actual)=>p.Assertions switch{
        "FluentAssertions"=>"((object?)"+actual+").Should().BeEquivalentTo("+expected+");","Shouldly"=>actual+".ShouldBe("+expected+");",
        _=>p.Framework switch{"NUnit"=>"Assert.That("+actual+", Is.EqualTo("+expected+"));","MSTest"=>"Assert.AreEqual("+expected+", "+actual+");",
            _ when expected=="null" => "Assert.Null("+actual+");", _ when expected=="true" => "Assert.True("+actual+");", _ when expected=="false" => "Assert.False("+actual+");",
            _=>"Assert.Equal("+expected+", "+actual+");"}};
    static string ReferenceAssertion(Profile p,string expected)=>p.Assertions switch{
        "FluentAssertions"=>"actual.Should().BeSameAs("+expected+");","Shouldly"=>"actual.ShouldBeSameAs("+expected+");",
        _=>p.Framework switch{"NUnit"=>"Assert.That(actual, Is.SameAs("+expected+"));","MSTest"=>"Assert.AreSame("+expected+", actual);",_=>"Assert.Same("+expected+", actual);"}};
    static string StubLiteral(Stub s) => s.Result is Value v ? v.Code : Literal(s.Result);
    static string HttpAssertion(Profile p,ITypeSymbol returnType,HttpResult result,string? expected,ITypeSymbol? responseType,List<(string Property,string Literal)> fields,HashSet<string> used)
    {
        var type=Async(returnType)?((INamedTypeSymbol)returnType).TypeArguments.FirstOrDefault():returnType;
        string actual=type is INamedTypeSymbol {Name:"ActionResult",Arity:1} n && n.ContainingNamespace.ToDisplayString()=="Microsoft.AspNetCore.Mvc"?"actual.Result":"actual";
        var assertion = p.Framework switch{
            "NUnit"=>"Assert.That("+actual+", Is.TypeOf<"+result.Type+">());",
            "MSTest"=>"Assert.IsInstanceOfType("+actual+", typeof("+result.Type+"));",
            _=>"Assert.IsType<"+result.Type+">("+actual+");"};
        var receiver="(("+result.Type+")"+actual+"!)";
        if(p.Framework=="xUnit" && (result.Status!=null || result.HasPayload))
        {
            receiver=ReadableCode.Available("response",used);
            assertion="var "+receiver+" = "+assertion;
        }
        if(result.Status is int status)assertion+="\n"+ValueAssertion(p,Literal(status),receiver+".StatusCode");
        var body=receiver+".Value";
        if(result.Action!=null)
        {
            assertion+="\n"+ValueAssertion(p,Literal(result.Action),receiver+".ActionName");
            foreach(var (name,value) in result.Route!.Properties)
                assertion+="\n"+ValueAssertion(p,Literal(value),receiver+".RouteValues!["+Literal(name)+"]");
        }
        if(result.ValidationErrors!=null)
        {
            foreach(var error in result.ValidationErrors)
                assertion+="\n"+ValueAssertion(p,Literal(error.Value),"global::System.Linq.Enumerable.Single(((global::Microsoft.AspNetCore.Mvc.ValidationProblemDetails)"+body+"!).Errors["+Literal(error.Key)+"])");
            return assertion;
        }
        if(fields.Count>0 && responseType!=null)
        {
            var dto=ReadableCode.Available("body",used);
            assertion+="\nvar "+dto+" = Assert.IsType<"+TypeName(responseType)+">("+body+");";
            foreach(var field in fields)assertion+="\n"+ValueAssertion(p,field.Literal,dto+"."+field.Property);
            return assertion;
        }
        if(result.Payload is ObjectProjection named && !named.Type.IsAnonymousType)
            return assertion+"\n"+PropertyAssertions(p,named,"(("+TypeName(named.Type)+")"+body+"!)");
        if(result.Payload is object?[] {Length:>0} values && values.All(v=>v is ObjectProjection {Type.IsAnonymousType:false}) &&
            values.Cast<ObjectProjection>().Select(v=>TypeName(v.Type)).Distinct().Count()==1)
        {
            var expectedRows=values.Cast<ObjectProjection>().ToArray();
            var items=ReadableCode.Available("items",used);
            var element=TypeName(expectedRows[0].Type);
            assertion+="\nvar "+items+" = global::System.Linq.Enumerable.ToArray((global::System.Collections.Generic.IEnumerable<"+element+">)"+body+"!);";
            assertion+="\n"+(values.Length==1 && p.Framework=="xUnit" ? "Assert.Single("+items+");" : PropertyEqual(p,values.Length.ToString(),items+".Length"));
            for(int i=0;i<values.Length;i++)assertion+="\n"+PropertyAssertions(p,expectedRows[i],items+"["+i+"]");
            return assertion;
        }
        if (result.Payload is ObjectProjection projection && projection.Type.IsAnonymousType)
            return assertion + "\n" + AnonymousAssertions(p, projection, body);
        if(expected!=null)assertion+="\n"+ReferenceAssertion(p,expected).Replace("actual",body,StringComparison.Ordinal);
        else if(result.HasPayload && result.Payload is null or string or int or bool)
            assertion+="\n"+ValueAssertion(p,Literal(result.Payload),body);
        return assertion;
    }
    static string Matcher(IParameterSymbol p, string lib) => lib switch
    {
        "Moq" => "It.IsAny<" + TypeName(p.Type) + ">()",
        "FakeItEasy" => "A<" + TypeName(p.Type) + ">._",
        _ => "Arg.Any<" + TypeName(p.Type) + ">()"
    };
    static string Lambda(Stub s)=>s.Arguments.Contains("x") ? ReadableCode.Available("mock",s.Arguments.OfType<string>().ToHashSet()) : "x";
    static string Member(Stub s, string lib) => MethodName(s.Method) + "(" + string.Join(", ", s.Method.Parameters.Select(p => s.Arguments[p.Ordinal] ?? Matcher(p, lib))) + ")";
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
            "Moq" => s.Receiver.Local + ".Verify("+Lambda(s)+" => "+Lambda(s)+"." + Member(s, lib) + ", "+(s.Count==0?"Times.Never()":s.Count==1?"Times.Once()":"Times.Exactly("+s.Count+")")+");",
            "FakeItEasy" => "A.CallTo(() => " + s.Receiver.Local + "." + Member(s, lib) + ").MustHaveHappened("+s.Count+", Times.Exactly);",
            _ => (Async(s.Method.ReturnType)?"_ = ":"") + s.Receiver.Local + ".Received("+s.Count+")." + Member(s, lib) + ";"
        };
    }

    internal static string Throws(Profile p, string type, bool async, bool modernMSTest)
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
