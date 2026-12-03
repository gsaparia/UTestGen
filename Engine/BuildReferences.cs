using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace UTestGen.Engine;

internal sealed class BuildReferences(Action<string> log, CancellationToken ct)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly EnumerationOptions Recursive = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    private sealed record Binary(string Path, AssemblyName Identity, AssemblyName[] Dependencies);
    private readonly Dictionary<string, List<Binary>> folders = new(Names);
    private readonly Dictionary<string, PortableExecutableReference> references = new(Names);

    private static bool Unreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or BadImageFormatException;

    internal static bool AlreadyBuilt(string entry)
    {
        try
        {
            var projects = SourceWorkspace.Entries(entry).ToArray();
            return projects.Length > 0 && projects.All(p =>
            {
                var bin = Path.Combine(Path.GetDirectoryName(p)!, "bin");
                return Directory.Exists(bin) && Directory.EnumerateFiles(bin,"*.dll",Recursive).Any();
            });
        }
        catch (Exception ex) when (Unreadable(ex) || ex is System.Xml.XmlException) { return false; }
    }

    private string? ReadFolder()
    {
        var file = Path.Combine(AppContext.BaseDirectory,"appsettings.json");
        if (!File.Exists(file)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file),new JsonDocumentOptions { CommentHandling=JsonCommentHandling.Skip, AllowTrailingCommas=true });
            if (!json.RootElement.TryGetProperty("ReferenceResolution",out var section) ||
                !section.TryGetProperty("AdditionalReferenceFolder",out var property)) return null;
            var value = property.GetString()?.Trim();
            return string.IsNullOrEmpty(value) ? null : Environment.ExpandEnvironmentVariables(value);
        }
        catch (Exception ex) when (Unreadable(ex) || ex is JsonException or InvalidOperationException)
        {
            log($"Cannot read {file}: {ex.Message}. Continuing with project output folders.");
            return null;
        }
    }

    private List<Binary> ScanFolder(string directory)
    {
        if (folders.TryGetValue(directory,out var cached)) return cached;
        var result = new List<Binary>();
        folders.Add(directory,result);
        if (!Directory.Exists(directory)) return result;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory,"*.dll",Recursive))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var stream = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var pe = new PEReader(stream);
                    if (!pe.HasMetadata) continue;
                    var md = pe.GetMetadataReader();
                    if (!md.IsAssembly) continue;
                    var name = md.GetAssemblyDefinition().GetAssemblyName();
                    if (!string.IsNullOrEmpty(name.CultureName) || name.Name!.EndsWith(".resources",StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(new(path,name,md.AssemblyReferences.Select(r => md.GetAssemblyReference(r).GetAssemblyName()).ToArray()));
                }
                catch (Exception ex) when (Unreadable(ex)) { log($"Skipping {path}: {ex.Message}"); }
            }
        }
        catch (Exception ex) when (Unreadable(ex)) { log($"Cannot finish searching {directory}: {ex.Message}"); }
        return result;
    }

    // Return a derived Roslyn snapshot. Never apply these synthetic references to a user's MSBuild project.
    internal async Task<Solution> Resolve(Solution solution, bool solutionEntry)
    {
        var setting = ReadFolder();
        PortableExecutableReference[]? framework = null;
        var siblingBinaries = solutionEntry
            ? solution.Projects.Where(p=>p.Language==LanguageNames.CSharp && p.FilePath!=null)
                .Select(p=>Path.Combine(Path.GetDirectoryName(p.FilePath!)!,"bin")).Distinct(Names)
                .SelectMany(ScanFolder).OrderBy(b=>b.Path,Names).ToLookup(b=>b.Identity.Name!,Names)
            : Enumerable.Empty<Binary>().ToLookup(b=>b.Identity.Name!,Names);
        foreach (var id in solution.GetProjectDependencyGraph().GetTopologicallySortedProjects(ct))
        {
            var project = solution.GetProject(id)!;
            if (project.Language!=LanguageNames.CSharp || project.FilePath is not {} projectFile) continue;
            ct.ThrowIfCancellationRequested();
            var dir = Path.GetDirectoryName(projectFile)!;
            var bin = Path.Combine(dir,"bin");
            string? extra = null;
            if (setting!=null)
            {
                try { extra=Path.GetFullPath(setting,dir); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                { log($"{project.Name}: invalid additional reference folder. {ex.Message}"); }
            }
            log($"{project.Name}: searching {bin}"+(extra==null ? "" : $" and {extra}"+(Directory.Exists(extra)?"":" (missing)")));
            var local = ScanFolder(bin);
            var own = local.Where(b=>Names.Equals(b.Identity.Name,project.AssemblyName))
                .OrderByDescending(b=>Names.Equals(b.Path,project.OutputFilePath))
                .ThenByDescending(b=>File.GetLastWriteTimeUtc(b.Path)).ThenBy(b=>b.Path,Names).FirstOrDefault();
            var preferredDir = Path.GetDirectoryName(own?.Path);
            var available = local.OrderByDescending(b=>Names.Equals(Path.GetDirectoryName(b.Path),preferredDir))
                .ThenBy(b=>b.Path,Names).Concat(extra==null?[]:ScanFolder(extra).OrderBy(b=>b.Path,Names))
                .DistinctBy(b=>b.Path,Names).ToLookup(b=>b.Identity.Name!,Names);
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation==null) continue;
            if (compilation.GetSpecialType(SpecialType.System_Object).TypeKind == TypeKind.Error)
            {
                // An older SDK can return documents and still omit the entire framework reference set.
                framework ??= SourceWorkspace.FrameworkReferences();
                var resolved=compilation.ReferencedAssemblyNames.Select(a=>a.Name).ToHashSet(Names);
                project=project.AddMetadataReferences(framework.Where(r=>!resolved.Contains(Path.GetFileNameWithoutExtension(r.FilePath)!)));
                solution=project.Solution;
                compilation=(await project.GetCompilationAsync(ct))!;
                log($"{project.Name}: SDK evaluation omitted core types; using local runtime framework metadata.");
            }
            if (available.Count==0 && siblingBinaries.Count==0) continue;
            var known = compilation.ReferencedAssemblyNames.Select(n=>n.Name).ToHashSet(Names);
            known.Add(project.AssemblyName!);
            var pending = new Queue<AssemblyName>(own?.Dependencies ?? []);
            // An explicit reference can still matter when the last binary is stale or unavailable.
            try
            {
                foreach (var item in XDocument.Load(projectFile).Descendants().Where(e=>e.Name.LocalName=="Reference"))
                {
                    if ((string?)item.Attribute("Include") is not string include || include.Contains('$')) continue;
                    try { pending.Enqueue(new AssemblyName(include)); } catch (Exception ex) when (ex is ArgumentException or FileLoadException) { }
                }
            }
            catch (Exception ex) when (Unreadable(ex) || ex is System.Xml.XmlException) { log(ex.Message); }
            var visited = new HashSet<string>(Names);
            var added = new List<MetadataReference>();
            void ResolvePending()
            {
                while(pending.TryDequeue(out var want))
                {
                    ct.ThrowIfCancellationRequested();
                    if(!visited.Add(want.FullName)) continue;
                    var options=available[want.Name!].Concat(siblingBinaries[want.Name!]);
                    if(!options.Any())continue;
                    var binary=want.Version==null ? options.First() : options.FirstOrDefault(b=>Names.Equals(b.Identity.FullName,want.FullName));
                    if(binary==null)
                    {
                        if(!known.Contains(want.Name!))log($"{project.Name}: no matching identity for {want.FullName} in the searched folders.");
                        continue;
                    }
                    foreach(var dep in binary.Dependencies)pending.Enqueue(dep);
                    if(known.Contains(binary.Identity.Name!))continue;
                    try
                    {
                        if(!references.TryGetValue(binary.Path,out var reference))references[binary.Path]=reference=MetadataReference.CreateFromFile(binary.Path);
                        added.Add(reference); known.Add(binary.Identity.Name!);
                        log($"{project.Name}: added {binary.Identity.FullName} from {binary.Path}");
                    }
                    catch(Exception ex) when(Unreadable(ex)){log($"{project.Name}: {ex.Message}");}
                }
            }
            ResolvePending();
            // If source has changed since the build, look for its unresolved type names in candidate metadata.
            var current=compilation.AddReferences(added);
            var missing=new HashSet<string>(StringComparer.Ordinal);
            foreach(var d in current.GetDiagnostics(ct).Where(d=>d.Severity==DiagnosticSeverity.Error))
            {
                foreach(var ident in current.GetUnreferencedAssemblyIdentities(d))pending.Enqueue(new AssemblyName(ident.GetDisplayName()));
                if(d.Id is "CS0246" or "CS0234" && d.Location.SourceTree is {} tree)
                    missing.Add(tree.GetRoot(ct).FindToken(d.Location.SourceSpan.Start).ValueText);
            }
            ResolvePending();
            if(missing.Count>0)
            {
                foreach(var group in available.Where(g=>!known.Contains(g.Key)))
                {
                    foreach(var b in group)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            using var stream=File.OpenRead(b.Path);
                            using var pe=new PEReader(stream);
                            var md=pe.GetMetadataReader();
                            bool matches=md.TypeDefinitions.Any(h=>{
                                var def=md.GetTypeDefinition(h);
                                if((def.Attributes & TypeAttributes.VisibilityMask) is not (TypeAttributes.Public or TypeAttributes.NestedPublic))return false;
                                return missing.Contains(md.GetString(def.Name).Split('`')[0]);
                            });
                            if(matches){pending.Enqueue(b.Identity);break;}
                        }
                        catch(Exception ex) when(Unreadable(ex)){log($"{project.Name}: {ex.Message}");}
                    }
                }
                ResolvePending();
            }
            if(added.Count>0)solution=project.AddMetadataReferences(added).Solution;
        }
        return solution;
    }
}
