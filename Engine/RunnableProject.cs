using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace UTestGen.Engine;

public static class RunnableProject
{
    public static async Task<string> Export(IReadOnlyList<Target> targets,string parent,IProgress<string> progress,CancellationToken ct)
    {
        if(targets.Count==0)throw new ArgumentException("Select a file, type or member.");
        var source=targets[0].Project;
        var projects=targets.Select(t=>t.Project).DistinctBy(p=>p.Id).ToArray();
        var name=source.Name+".Generated.Tests";
        var folder=Path.Combine(parent,name);
        if(Directory.Exists(folder) || File.Exists(folder))throw new IOException("The destination already exists. Choose another parent folder.");
        foreach(var project in source.Solution.Projects.Where(p=>p.FilePath!=null))
        {
            var relative=Path.GetRelativePath(Path.GetDirectoryName(project.FilePath!)!,folder);
            if(relative=="." || !Path.IsPathRooted(relative) && relative!=".." && !relative.StartsWith(".."+Path.DirectorySeparatorChar))
                throw new IOException("Choose a folder outside source project directories so the SDK will compile generated files only in the test project.");
        }
        // Stage beside the destination so relative project references remain valid after the rename.
        var working=Path.Combine(parent,".utestgen-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(working);
        try
        {
            var includes=new XElement("ItemGroup");
            foreach(var project in projects)includes.Add(new XElement("ProjectReference",new XAttribute("Include",Path.GetRelativePath(working,project.FilePath!))));
            var binaries=projects.SelectMany(p=>p.MetadataReferences).OfType<PortableExecutableReference>()
                .Select(r=>(Reference:r,Identity:BuildReferences.RecoveredIdentity(r))).Where(pair=>pair.Identity!=null)
                .GroupBy(pair=>pair.Identity!.Name,StringComparer.OrdinalIgnoreCase);
            foreach(var group in binaries)
            {
                if(group.Select(pair=>pair.Identity!.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=1)
                    throw new IOException("Conflicting recovered versions of "+group.Key+". Select one target project.");
                includes.Add(new XElement("Reference",new XAttribute("Include",group.Key!),
                    new XElement("HintPath",Path.GetRelativePath(working,group.First().Reference.FilePath!)),new XElement("Private","true")));
            }
            void Package(string id,string version)=>includes.Add(new XElement("PackageReference",new XAttribute("Include",id),new XAttribute("Version",version)));
            Package("Microsoft.NET.Test.Sdk","17.14.1");
            Package("xunit","2.9.3");
            Package("xunit.runner.visualstudio","3.1.5");
            Package("Moq","4.20.72");
            var references=projects.SelectMany(p=>p.MetadataReferences).OfType<PortableExecutableReference>().Select(r=>Path.GetFileNameWithoutExtension(r.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if(references.Contains("Microsoft.EntityFrameworkCore"))
                Package("Microsoft.EntityFrameworkCore.InMemory",ResolvedVersion(projects,"Microsoft.EntityFrameworkCore")??"10.0.0");
            if(targets.Any(t=>t.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax))
                Package("Microsoft.AspNetCore.Mvc.Testing","10.0.0");
            var properties=new XElement("PropertyGroup",new XElement("TargetFramework",TestFramework(projects,references)),
                new XElement("ManagePackageVersionsCentrally","false"),new XElement("IsTestProject","true"),new XElement("ImplicitUsings","enable"),new XElement("Nullable","enable"));
            var path=Path.Combine(working,name+".csproj");
            new XDocument(new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),properties,includes)).Save(path);
            progress.Report("Restoring test and mock prerequisites…");
            await LocalSdk.Run(working,ct,"restore",path,"--disable-build-servers","-m:1","-v:q");
            using var index=await Index.Load(path,progress,ct);
            var suite=index.Suites.Single(s=>s.Project.Name==name);
            var keys=targets.Select(t=>t.Key).ToHashSet();
            static IEnumerable<Node> Walk(Node n)=>n.Children.SelectMany(Walk).Prepend(n);
            var mapped=Walk(index.Root).Where(n=>n.Kind=="Member").SelectMany(n=>n.Targets).Where(t=>keys.Contains(t.Key)).DistinctBy(t=>t.Key).ToArray();
            if(mapped.Length!=keys.Count)throw new IOException("The restored workspace could not resolve every selected member.");
            var messages=new List<string>();
            int count=0;
            foreach(var group in mapped.GroupBy(t=>t.Method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))
            {
                var result=await Generator.Generate(group.ToArray(),suite,[],false,ct);
                messages.AddRange(result.Notes);
                if(result.Code.Length==0)continue;
                string file=Path.Combine(working,result.ClassName+".cs");
                if(File.Exists(file))throw new IOException("Selected types produce conflicting test class names.");
                await File.WriteAllTextAsync(file,result.Code,ct);
                count+=result.Scenarios.Count;
            }
            if(count==0)throw new IOException("No executable scenario for this selection. "+(messages.LastOrDefault()??"Review Analysis."));
            progress.Report("Building the generated test project…");
            await LocalSdk.Run(working,ct,"build",path,"--no-restore","--disable-build-servers","-m:1","-v:q");
            foreach(var build in new[]{"bin","obj"})if(Directory.Exists(Path.Combine(working,build)))Directory.Delete(Path.Combine(working,build),true);
            ct.ThrowIfCancellationRequested();
            Directory.Move(working,folder);
            return Path.Combine(folder,name+".csproj");
        }
        finally {if(Directory.Exists(working))Directory.Delete(working,true);}
    }
    static string TestFramework(IEnumerable<Project> projects, HashSet<string?> references)
    {
        var platforms = new List<string>();
        foreach (var project in projects)
        {
            // The output directory identifies the evaluated target, including conditional
            // and multi-target projects whose XML also lists inactive platforms.
            var output = (project.OutputFilePath ?? "").Split(new[]{Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar}, StringSplitOptions.RemoveEmptyEntries);
            var target = output.LastOrDefault(part => System.Text.RegularExpressions.Regex.IsMatch(part,
                @"^net[0-9]+\.[0-9]+(?:-[A-Za-z]+[0-9.]*)?$"));
            if (target != null)
            {
                var separator = target.IndexOf('-');
                if (separator >= 0) platforms.Add(target[(separator + 1)..]);
                continue;
            }
            if (project.FilePath != null && XDocument.Load(project.FilePath).Descendants().Any(e =>
                (e.Name.LocalName is "TargetFramework" or "TargetFrameworks") && e.Value.Contains("-windows",StringComparison.OrdinalIgnoreCase)))
                platforms.Add("windows");
        }
        if (platforms.Count == 0 && references.Overlaps(new[]{"PresentationFramework","System.Windows.Forms"}))
            platforms.Add("windows");
        if (platforms.Count == 0) return "net10.0";
        var families = platforms.Select(p => new string(p.TakeWhile(char.IsLetter).ToArray())).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (families.Length != 1) throw new IOException("Selected projects require different platform targets. Export one platform at a time.");
        var platform = platforms.OrderByDescending(p => Version.TryParse(p[families[0].Length..],out var v) ? v : new Version(0,0)).First();
        return "net10.0-" + platform;
    }

    static string? ResolvedVersion(IEnumerable<Project> projects,string package)
    {
        foreach(var p in projects)
        {
            var file=Path.Combine(Path.GetDirectoryName(p.FilePath!)!,"obj","project.assets.json");
            if(!File.Exists(file))continue;
            using var assets=JsonDocument.Parse(File.ReadAllText(file));
            if(assets.RootElement.TryGetProperty("libraries",out var libraries))
                foreach(var lib in libraries.EnumerateObject())
                    if(lib.Name.StartsWith(package+"/",StringComparison.OrdinalIgnoreCase))return lib.Name[(package.Length+1)..];
        }
        return null;
    }
}
