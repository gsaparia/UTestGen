using System.Xml;
using System.Xml.Linq;

namespace UTestGen.Engine;

public sealed class ExecutedCoverage
{
    record Entry(string Assembly,string File,int Line,long Hits,string? Conditions);
    readonly ILookup<string,Entry> entries;
    ExecutedCoverage(IEnumerable<Entry> rows)=>entries=rows.ToLookup(e=>e.Assembly,StringComparer.OrdinalIgnoreCase);
    public static ExecutedCoverage Load(string path)
    {
        using var reader=XmlReader.Create(path,new XmlReaderSettings{DtdProcessing=DtdProcessing.Ignore,XmlResolver=null,MaxCharactersInDocument=128*1024*1024});
        var root=XDocument.Load(reader).Root;
        if(root?.Name!="coverage")throw new InvalidDataException("Select a Cobertura XML coverage report.");
        var rows=from package in root.Elements("packages").Elements("package")
                 from cls in package.Elements("classes").Elements("class")
                 from line in cls.Elements("lines").Elements("line")
                 where int.TryParse((string?)line.Attribute("number"),out _) && long.TryParse((string?)line.Attribute("hits"),out _)
                 select new Entry((string?)package.Attribute("name")??"",((string?)cls.Attribute("filename")??"").Replace('\\','/'),
                     (int)line.Attribute("number")!,(long)line.Attribute("hits")!, (string?)line.Attribute("condition-coverage"));
        return new(rows);
    }
    public IEnumerable<string> Describe(IEnumerable<Target> targets)
    {
        foreach(var t in targets.DistinctBy(t=>t.Key))
        {
            var path=t.Syntax.SyntaxTree.FilePath.Replace('\\','/');
            var proj=t.Project.FilePath;
            var relative=proj==null?path:Path.GetRelativePath(Path.GetDirectoryName(proj)!,t.Syntax.SyntaxTree.FilePath).Replace('\\','/');
            var span=t.Syntax.GetLocation().GetLineSpan();
            var lines=entries[t.Project.AssemblyName??""].Where(e=>(path.Equals(e.File,StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/"+e.File,StringComparison.OrdinalIgnoreCase) || e.File.EndsWith("/"+relative,StringComparison.OrdinalIgnoreCase)) &&
                e.Line>=span.StartLinePosition.Line+1 && e.Line<=span.EndLinePosition.Line+1).GroupBy(e=>e.Line).OrderBy(g=>g.Key).ToList();
            if(lines.Count==0){yield return t.Method.Name+" · No matching instrumented lines.";continue;}
            yield return $"{t.Method.ToDisplayString()} · {lines.Count(g=>g.Any(e=>e.Hits>0))}/{lines.Count} instrumented lines executed.";
            // Cobertura may repeat a source line for generated state-machine types.
            // Keep conflicting figures on their original line instead of adding them twice.
            var branchRows=lines.Select(g=>g.Select(e=>e.Conditions).OfType<string>().Distinct().ToArray())
                .Where(values=>values.Length>0).ToArray();
            var counts=branchRows.Select(values=>values.Length==1 ?
                System.Text.RegularExpressions.Regex.Match(values[0],@"\((\d+)/(\d+)\)") : null).ToArray();
            if(counts.Length>0 && counts.All(m=>m?.Success==true))
                yield return $"  Executed branch outcomes · {counts.Sum(m=>long.Parse(m!.Groups[1].Value))}/{counts.Sum(m=>long.Parse(m!.Groups[2].Value))} recorded by Cobertura.";
            else if(counts.Length==0) yield return "  Executed branches · no branch measurements in this member.";
            else yield return "  Executed branches · see the individual source-line measurements.";
            foreach(var g in lines)
            {
                if(g.All(e=>e.Hits==0))yield return $"  Line {g.Key} · unexecuted";
                foreach(var condition in g.Select(e=>e.Conditions).OfType<string>().Distinct().Where(s=>!s.StartsWith("100%",StringComparison.Ordinal)))
                    yield return $"  Line {g.Key} · branch coverage {condition}";
            }
        }
    }
}
