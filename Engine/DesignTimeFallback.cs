using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace UTestGen.Engine;
// Recover ordinary SDK C# projects when Roslyn's out-of-process build host cannot start.
internal static class DesignTimeFallback
{
    public static async Task<Workspace> Load(string path, IProgress<string> progress, Action<string> warn, CancellationToken ct)
    {
        string cwd = Path.GetDirectoryName(path)!;
        var paths = path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? new[]
        {
            path
        }

        : (await LocalSdk.Run(cwd, ct, "sln", path, "list")).Split('\n').Select(x => x.Trim()).Where(x => x.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Select(x => Path.GetFullPath(x.Replace('\\', Path.DirectorySeparatorChar), cwd)).ToArray();
        var pending = new Queue<string>(paths);
        var ws = new AdhocWorkspace();
        var sol = ws.CurrentSolution;
        var items = new Dictionary<string, (ProjectId Id, string[] References)>(StringComparer.OrdinalIgnoreCase);
        var metadata = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (pending.TryDequeue(out var file))
            {
                ct.ThrowIfCancellationRequested();
                if (items.ContainsKey(file))
                    continue;
                var id = ProjectId.CreateNewId();
                items[file] = (id, []);
                progress.Report("Recovering " + Path.GetFileName(file));
                JsonDocument json;
                try
                {
                    var output = await LocalSdk.Run(Path.GetDirectoryName(file)!, ct, "msbuild", file, "-nologo", "-m:1", "-t:ResolveReferences", "-p:DesignTimeBuild=true", "-p:BuildProjectReferences=false", "-getProperty:AssemblyName,DefineConstants,TargetPath,OutputType,Nullable,CompilerGeneratedFilesOutputPath,IntermediateOutputPath", "-getItem:Compile,ReferencePath,ProjectReference,Using,Page,ApplicationDefinition");
                    json = JsonDocument.Parse(output[output.IndexOf('{')..]);
                }
                catch (Exception ex)when (ex is not OperationCanceledException)
                {
                    warn(file + " — " + ex.Message);
                    continue;
                }

                using (json)
                {
                    var data = json.RootElement.GetProperty("Items");
                    var props = json.RootElement.GetProperty("Properties");
                    string[] Get(string group, string key) => data.GetProperty(group).EnumerateArray().Select(v => v.GetProperty(key).GetString()!).ToArray();
                    var refs = Get("ProjectReference", "FullPath");
                    items[file] = (id, refs);
                    foreach (var dep in refs.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                        pending.Enqueue(dep);
                    var parse = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: props.GetProperty("DefineConstants").GetString()!.Split(';', StringSplitOptions.RemoveEmptyEntries));
                    sol = sol.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), Path.GetFileNameWithoutExtension(file), props.GetProperty("AssemblyName").GetString()!, LanguageNames.CSharp, filePath: file, outputFilePath: props.GetProperty("TargetPath").GetString(), parseOptions: parse, compilationOptions: new CSharpCompilationOptions(props.GetProperty("OutputType").GetString()?.ToLowerInvariant() is "exe" or "winexe" ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: Enum.TryParse<NullableContextOptions>(props.GetProperty("Nullable").GetString(),true,out var nullable) ? nullable : NullableContextOptions.Disable)));
                    foreach (var reference in data.GetProperty("ReferencePath").EnumerateArray())
                    {
                        var full = reference.GetProperty("FullPath").GetString()!;
                        if (!File.Exists(full) || reference.TryGetProperty("ReferenceSourceTarget", out var src) && src.GetString() == "ProjectReference")
                            continue;
                        if (!metadata.TryGetValue(full, out var meta))
                            metadata[full] = meta = MetadataReference.CreateFromFile(full);
                        sol = sol.AddMetadataReference(id, meta);
                    }

                    var usings = Get("Using", "Identity");
                    if (usings.Length > 0)
                        sol = sol.AddDocument(DocumentId.CreateNewId(id), "ImplicitUsings.g.cs", SourceText.From(string.Join("\n", usings.Select(u => "global using " + u + ";"))));
                    var projectDir = Path.GetDirectoryName(file)!;
                    var sources = Get("Compile", "FullPath").ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var emitted = props.GetProperty("CompilerGeneratedFilesOutputPath").GetString();
                    if (!string.IsNullOrWhiteSpace(emitted))
                    {
                        var folder = Path.GetFullPath(emitted, projectDir);
                        if (Directory.Exists(folder))
                            sources.UnionWith(Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories));
                    }
                    var intermediate = props.GetProperty("IntermediateOutputPath").GetString();
                    if (!string.IsNullOrWhiteSpace(intermediate))
                        foreach (var page in Get("Page", "Identity").Concat(Get("ApplicationDefinition", "Identity")))
                            if (!Path.IsPathRooted(page) && !page.StartsWith("..", StringComparison.Ordinal))
                                sources.Add(Path.GetFullPath(Path.Combine(intermediate, Path.ChangeExtension(page, ".g.cs")), projectDir));
                    foreach (var doc in sources.Where(File.Exists))
                    {
                        var rel = Path.GetRelativePath(Path.GetDirectoryName(file)!, doc);
                        var folders = rel.StartsWith("..") ? [] : rel.Split(Path.DirectorySeparatorChar).SkipLast(1).ToArray();
                        sol = sol.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(doc), SourceText.From(await File.ReadAllTextAsync(doc, ct)), folders, filePath: doc);
                    }
                }
            }

            foreach (var item in items.Values.Where(x => sol.ContainsProject(x.Id)))
                foreach (var dep in item.References)
                    if (items.TryGetValue(dep, out var other) && sol.ContainsProject(other.Id))
                        sol = sol.AddProjectReference(item.Id, new ProjectReference(other.Id));
            if (!sol.ProjectIds.Any() || !ws.TryApplyChanges(sol))
                throw new IOException("The fallback could not load any C# projects.");
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }
}
