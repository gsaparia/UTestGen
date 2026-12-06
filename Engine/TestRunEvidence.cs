using System.Xml;
using System.Xml.Linq;

namespace UTestGen.Engine;

public sealed class TestRunEvidence
{
    readonly ILookup<string,string> outcomes;
    TestRunEvidence(IEnumerable<(string Name,string Outcome)> rows) =>
        outcomes=rows.ToLookup(r=>r.Name,r=>r.Outcome,StringComparer.Ordinal);

    public static TestRunEvidence Load(string file)
    {
        using var reader=XmlReader.Create(file,new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=128*1024*1024 });
        var root=XDocument.Load(reader).Root;
        if(root?.Name.LocalName!="TestRun")throw new InvalidDataException("Select a VSTest TRX file.");
        var ns=root.Name.Namespace;
        var definitions=root.Element(ns+"TestDefinitions")?.Elements(ns+"UnitTest") ?? [];
        var results=root.Element(ns+"Results")?.Elements(ns+"UnitTestResult") ?? [];
        var matched=from definition in definitions
                    let method=definition.Element(ns+"TestMethod")
                    where method!=null
                    join result in results on (string?)definition.Attribute("id") equals (string?)result.Attribute("testId")
                    select ((string?)method.Attribute("className")+"."+(string?)method.Attribute("name"),(string?)result.Attribute("outcome")??"Unknown");
        return new(matched);
    }

    public IEnumerable<string> Describe(Output output,bool missingOnly)
    {
        var selected=output.Scenarios.Where(r=>!missingOnly || r.Status!="Existing").ToArray();
        int matched=0,passed=0,failed=0;
        foreach(var scenario in selected)
        {
            var evidence=outcomes["UTestGen.Generated."+output.ClassName+"."+scenario.Name].Distinct().ToArray();
            if(evidence.Length==0)continue;
            matched++;
            if(evidence is ["Passed"])passed++;
            if(evidence.Contains("Failed"))failed++;
            yield return scenario.Name+" · "+string.Join(", ",evidence);
        }
        yield return $"{selected.Length} emitted · {matched} matched in TRX · {passed} passed · {failed} failed · {selected.Length-matched} without matching execution evidence.";
    }
}
