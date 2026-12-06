using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;

namespace UTestGen.Engine;
public sealed record Target(IMethodSymbol Method, SyntaxNode Syntax, SemanticModel Model, Project Project)
{
    public INamedTypeSymbol? ReceiverType { get; init; }
    public string Key => Index.Key(Method);
}

public sealed class Node(string label, string kind)
{
    public string Label { get; } = label;
    public string Kind { get; } = kind;
    public string? SelectionHint { get; set; }
    public List<Node> Children { get; } = [];
    public List<Target> Targets { get; } = [];

    public Node Child(string name, string kind)
    {
        var node = Children.FirstOrDefault(n => n.Label == name && n.Kind == kind);
        if (node != null)
            return node;
        node = new(name, kind);
        Children.Add(node);
        return node;
    }
}

public record Existing(string Name, string Path, int Line, string Source, HashSet<string> Calls, HashSet<string> Evidence, bool Skipped = false);
public sealed record Profile(string Framework, string Mock, string Assertions, string Naming, string Setup)
{
    public static Profile Default => new("xUnit", "Moq", "Native", "Method_Scenario_Result", "Arrange");

    public override string ToString() => string.Join("  ·  ", Framework, Mock, Assertions, Naming, Setup);
}

public sealed class TestSuite(Project project)
{
    public Project Project { get; } = project;
    public Profile Profile { get; set; } = Profile.Default;
    public List<Existing> Tests { get; } = [];

    public override string ToString() => Project.Name;
}

public sealed class Index : IDisposable
{
    Workspace workspace;
    public Node Root { get; }
    public List<TestSuite> Suites { get; } = [];
    public ConcurrentQueue<string> Messages { get; } = new();

    Index(Workspace workspace, string path)
    {
        this.workspace = workspace;
        Root = new(Path.GetFileName(path), "Solution");
    }

    public static string Key(IMethodSymbol m)
    {
        var def = (m.ReducedFrom ?? m).OriginalDefinition;
        return def.ContainingAssembly.Identity.Name + "|" + def.GetDocumentationCommentId();
    }

    public static async Task<Index> Load(string path, IProgress<string> status, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        var index = new Index(new AdhocWorkspace(), path);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            Workspace loaded;
            try
            {
                var sdk = await LocalSdk.Resolve(directory, ct);
                index.Messages.Enqueue($"Selected SDK {sdk.Version} · {sdk.Directory}");
                if (BuildReferences.AlreadyBuilt(path, ct))
                    index.Messages.Enqueue("Using existing project outputs. Skipped package restore.");
                else
                {
                    status.Report("Restoring with local SDK " + sdk.Version);
                    try { await LocalSdk.Run(directory, ct, "restore", path, "--disable-build-servers", "-m:1", "-v:q"); }
                    catch (IOException ex) when (!ex.Message.Contains("NETSDK1045", StringComparison.OrdinalIgnoreCase))
                    { index.Messages.Enqueue("Restore diagnostics: " + ex.Message); }
                }
                status.Report("Loading evaluated C# projects…");
                loaded = await LoadEvaluated(path, sdk.Directory, status, index.Messages.Enqueue, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                index.Messages.Enqueue("Source-only analysis. " + ex.Message);
                status.Report("Reading C# files directly…");
                loaded = await SourceWorkspace.Load(path, index.Messages.Enqueue, ct);
            }
            index.workspace.Dispose();
            index.workspace = loaded;
            status.Report("Resolving references from build outputs…");
            var enriched = await new BuildReferences(index.Messages.Enqueue, ct).Resolve(loaded.CurrentSolution, path);
            foreach (var p in enriched.Projects.Where(p => p.Language == LanguageNames.CSharp))
            {
                ct.ThrowIfCancellationRequested();
                status.Report("Indexing " + p.Name);
                try
                {
                    await index.Scan(p, ct);
                }
                catch (Exception ex)when (ex is not OperationCanceledException)
                {
                    index.Messages.Enqueue(p.Name + " — " + ex.Message);
                }
            }

            return index;
        }
        catch
        {
            index.Dispose();
            throw;
        }
    }

    static async Task<Workspace> LoadEvaluated(string path, string sdk, IProgress<string> status, Action<string> warn, CancellationToken ct)
    {
        if (LocalSdk.Register(sdk))
        {
            var ws = MSBuildWorkspace.Create();
            ws.RegisterWorkspaceFailedHandler(e => warn(e.Diagnostic.Message));
            try
            {
                if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    await ws.OpenProjectAsync(path, cancellationToken: ct);
                else await ws.OpenSolutionAsync(path, cancellationToken: ct);
                if (ws.CurrentSolution.Projects.Any(p=>p.Language==LanguageNames.CSharp && p.Documents.Any()))
                    return ws;
                warn("The workspace returned no C# source files.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { warn(ex.Message); }
            catch { ws.Dispose(); throw; }
            ws.Dispose();
        }
        return await DesignTimeFallback.Load(path, status, warn, ct);
    }

    async Task Scan(Project p, CancellationToken ct)
    {
        var compilation = await p.GetCompilationAsync(ct);
        if (compilation == null)
            return;
        foreach (var d in compilation.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).Take(16))
            Messages.Enqueue(d.ToString());
        var refs = string.Join(" ", compilation.ReferencedAssemblyNames.Select(x => x.Name));
        var test = p.Name.Contains("Tests", StringComparison.OrdinalIgnoreCase) || p.Name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase) || new[]
        {
            "xunit",
            "nunit.framework",
            "TestPlatform.TestFramework",
            "MSTest.TestFramework"
        }.Any(x => refs.Contains(x, StringComparison.OrdinalIgnoreCase));
        var suite = new TestSuite(p);
        if (test)
            Suites.Add(suite);
        var learner = new Learner();
        var projectNode = Root.Child(p.Name, "Project");
        foreach (var doc in p.Documents)
        {
            ct.ThrowIfCancellationRequested();
            if (doc.FilePath == null || doc.FilePath.Split(Path.DirectorySeparatorChar).Contains("obj"))
                continue;
            var root = await doc.GetSyntaxRootAsync(ct);
            var model = await doc.GetSemanticModelAsync(ct);
            if (root == null || model == null)
                continue;
            var folder = projectNode;
            foreach (var f in doc.Folders)
                folder = folder.Child(f, "Folder");
            var file = folder.Child(doc.Name, "File");
            if(root.ChildNodes().Any(n=>n is GlobalStatementSyntax))
            {
                if(model.Compilation.GetEntryPoint(ct) is {} entry && (HostHeaders.Find(root,model).Count>0 || root.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i=>model.GetSymbolInfo(i,ct).Symbol is IMethodSymbol {Name:"CreateBuilder",ContainingType.Name:"WebApplication"})))
                {
                    var target=new Target(entry,root,model,p);
                    file.Child("Application startup", "Member").Targets.Add(target);
                    file.Targets.Add(target);
                }
                else
                {
                    file.SelectionHint="Top-level startup and middleware require a host-level test. Select a declared type or method for unit generation.";
                    Messages.Enqueue(p.Name+"/"+doc.Name+" — "+file.SelectionHint);
                }
            }
            foreach (var td in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(td, ct)is not INamedTypeSymbol type)
                    continue;
                var ns = file.Child(type.ContainingNamespace.IsGlobalNamespace ? "(global)" : type.ContainingNamespace.ToDisplayString(), "Namespace");
                var parents = new Stack<INamedTypeSymbol>();
                for (var parent = type.ContainingType; parent != null; parent = parent.ContainingType)
                    parents.Push(parent);
                var branch = ns;
                foreach (var outer in parents)
                    branch = branch.Child(outer.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), "Type");
                var cls = branch.Child(type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), "Type");
                if (td.ParameterList != null)
                {
                    var primary = type.InstanceConstructors.FirstOrDefault(c => c.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == td.SyntaxTree && r.Span == td.Span));
                    if (primary != null)
                        Add(primary, td);
                }

                foreach (var md in td.Members.OfType<BaseMethodDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(md, ct)is not IMethodSymbol method)
                        continue;
                    if (test && md is MethodDeclarationSyntax && Learner.IsTest(method))
                    {
                        var calls = new HashSet<string>();
                        foreach (var expr in md.DescendantNodes().OfType<ExpressionSyntax>().Where(x => x is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
                            if (model.GetSymbolInfo(expr, ct).Symbol is IMethodSymbol called)
                                calls.Add(Key(called));
                        suite.Tests.Add(new(method.Name, doc.FilePath, md.GetLocation().GetLineSpan().StartLinePosition.Line + 1, md.ToString(), calls, TestEvidence.Read(md, model), Learner.IsSkipped(method)));
                        learner.Observe(method, td, md, model);
                    }

                    Add(method, md);
                }

                void Add(IMethodSymbol m, SyntaxNode syntax)
                {
                    if (m.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor) || m.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                        return;
                    var t = new Target(m, syntax, model, p);
                    cls.Child(m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), "Member").Targets.Add(t);
                    cls.Targets.Add(t);
                    file.Targets.Add(t);
                }
            }
        }

        if (test)
            suite.Profile = learner.Build(refs);
    }

    public TestSuite? Preferred(Target t) => Suites.OrderByDescending(s => s.Tests.Count(x => x.Calls.Contains(t.Key))).ThenByDescending(s => s.Project.ProjectReferences.Any(r => r.ProjectId == t.Project.Id)).FirstOrDefault();
    public IEnumerable<Existing> ExistingFor(IEnumerable<Target> targets)
    {
        var keys = targets.Select(t => t.Key).ToHashSet();
        return Suites.SelectMany(s => s.Tests).Where(e => e.Calls.Overlaps(keys));
    }

    public void Dispose() => workspace.Dispose();
}
