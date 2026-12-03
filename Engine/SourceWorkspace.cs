using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace UTestGen.Engine;

// Best-effort semantic indexing for SDK-style C# projects whose build tools cannot evaluate the entry.
internal static class SourceWorkspace
{
    internal static IEnumerable<string> Entries(string path)
    {
        if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return [path];
        var dir = Path.GetDirectoryName(path)!;
        IEnumerable<string> files = path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            ? XDocument.Load(path).Descendants("Project").Select(p => (string?)p.Attribute("Path") ?? "")
            : File.ReadLines(path).Select(l => Regex.Match(l, "(?i)^Project\\(.*?=\\s*\"[^\"]*\",\\s*\"([^\"]+\\.csproj)\"").Groups[1].Value);
        return files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Select(f => Full(dir, f));
    }

    static string Full(string dir, string relative) => Path.GetFullPath(relative.Replace('\\', Path.DirectorySeparatorChar), dir);

    static IEnumerable<string> Sources(string dir, bool root, CancellationToken ct)
    {
        if (!root && Directory.EnumerateFiles(dir,"*.csproj").Any()) yield break;
        foreach (var file in Directory.EnumerateFiles(dir,"*.cs")) yield return file;
        foreach (var child in Directory.EnumerateDirectories(dir))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetFileName(child) is "bin" or "obj" or "node_modules" || Path.GetFileName(child).StartsWith('.') ||
                File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var file in Sources(child,false,ct)) yield return file;
        }
    }

    static bool Matches(string file,string pattern)
    {
        var regex = Regex.Escape(pattern.Replace('\\','/')).Replace(@"\*\*/","(?:.*/)?").Replace(@"\*\*",".*").Replace(@"\*","[^/]*").Replace(@"\?","[^/]");
        return Regex.IsMatch(file.Replace('\\','/'), "^"+regex+"$",RegexOptions.IgnoreCase);
    }

    internal static PortableExecutableReference[] FrameworkReferences()
    {
        var runtime = RuntimeEnvironment.GetRuntimeDirectory();
        var root = Directory.GetParent(runtime.TrimEnd(Path.DirectorySeparatorChar))!.Parent!;
        var assemblies = Directory.GetFiles(runtime,"*.dll").ToList();
        var asp = Path.Combine(root.FullName,"Microsoft.AspNetCore.App");
        if (Directory.Exists(asp))
        {
            var best = Directory.GetDirectories(asp).Select(d => (Dir:d,V:Version.TryParse(Path.GetFileName(d).Split('-')[0],out var v)?v:null))
                .Where(x=>x.V!=null && x.V.Major<=Environment.Version.Major).OrderByDescending(x=>x.V).FirstOrDefault();
            if(best.Dir!=null) assemblies.AddRange(Directory.GetFiles(best.Dir,"*.dll"));
        }
        return assemblies.DistinctBy(Path.GetFileName,StringComparer.OrdinalIgnoreCase)
            .Where(f=>{try{System.Reflection.AssemblyName.GetAssemblyName(f);return true;}catch(BadImageFormatException){return false;}})
            .Select(f=>MetadataReference.CreateFromFile(f)).ToArray();
    }

    internal static async Task<Workspace> Load(string entry,Action<string> warn,CancellationToken ct)
    {
        warn("Using local framework metadata and project source. Conditional build items, generated code and NuGet-only symbols may be unresolved.");
        var ws = new AdhocWorkspace();
        try
        {
            var solution = ws.CurrentSolution;
            var projects = new Dictionary<string,ProjectId>(StringComparer.OrdinalIgnoreCase);
            var edges = new List<(ProjectId From,string To)>();
            var pending = new Queue<string>(Entries(entry));
            var refs = FrameworkReferences();
            while(pending.TryDequeue(out var project))
            {
                ct.ThrowIfCancellationRequested();
                if(projects.ContainsKey(project)) continue;
                if(!File.Exists(project)){warn("Missing reference: "+project);continue;}
                var xml=XDocument.Load(project);
                var dir=Path.GetDirectoryName(project)!;
                var id=ProjectId.CreateNewId();
                projects.Add(project,id);
                var name=Path.GetFileNameWithoutExtension(project);
                var assembly=xml.Descendants("AssemblyName").LastOrDefault()?.Value ?? name;
                solution=solution.AddProject(ProjectInfo.Create(id,VersionStamp.Create(),name,assembly,LanguageNames.CSharp,
                    filePath:project,metadataReferences:refs,parseOptions:new CSharpParseOptions(LanguageVersion.Preview),
                    compilationOptions:new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
                foreach(var item in xml.Descendants("ProjectReference"))
                {
                    if((string?)item.Attribute("Include") is not string include || !include.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase))continue;
                    var dep=Full(dir,include);edges.Add((id,dep));pending.Enqueue(dep);
                }
                var items=xml.Descendants("Compile").ToArray();
                var includeDefault=xml.Descendants("EnableDefaultCompileItems").LastOrDefault()?.Value!="false";
                var all=Sources(dir,true,ct).ToArray();
                var files=new HashSet<string>(includeDefault?all:[],StringComparer.OrdinalIgnoreCase);
                foreach(var item in items)
                {
                    foreach(var include in ((string?)item.Attribute("Include")??"").Split(';',StringSplitOptions.RemoveEmptyEntries)){
                        if(include.IndexOfAny(['*','?'])>=0) files.UnionWith(all.Where(f=>Matches(Path.GetRelativePath(dir,f),include)));
                        else if(File.Exists(Full(dir,include)))files.Add(Full(dir,include));
                    }
                    foreach(var remove in ((string?)item.Attribute("Remove")??"").Split(';',StringSplitOptions.RemoveEmptyEntries))
                        files.RemoveWhere(f=>Matches(Path.GetRelativePath(dir,f),remove));
                }
                foreach(var file in files){
                    ct.ThrowIfCancellationRequested();
                    solution=solution.AddDocument(DocumentId.CreateNewId(id),Path.GetFileName(file),SourceText.From(await File.ReadAllTextAsync(file,ct)),
                        Path.GetRelativePath(dir,file).Split(Path.DirectorySeparatorChar).SkipLast(1),filePath:file);
                }
                if(xml.Descendants("ImplicitUsings").LastOrDefault()?.Value!="disable")
                    solution=solution.AddDocument(DocumentId.CreateNewId(id),"ImplicitUsings.g.cs",SourceText.From(
                        "global using System; global using System.Collections.Generic; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;"));
            }
            foreach(var (from,to) in edges)
                if(projects.TryGetValue(to,out var target)) solution=solution.AddProjectReference(from,new ProjectReference(target));
            if(!projects.Any() || !ws.TryApplyChanges(solution)) throw new IOException("No readable C# projects in "+entry);
            return ws;
        }
        catch {ws.Dispose();throw;}
    }
}
