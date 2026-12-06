using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;
internal static class ManualFake
{
    static string Identifier(string type) => System.Text.RegularExpressions.Regex.Replace(type.Replace("global::",""),@"[^\p{L}\p{Nd}_]+","_").Trim('_');
    public static string Name(ITypeSymbol t) => "Fake_" + Identifier(TypeName(t));
    public static string Slot(IMethodSymbol m)
    {
        var name = Identifier(TypeName(m.ContainingType)) + "_" + m.Name;
        if (m.ContainingType.GetMembers(m.Name).OfType<IMethodSymbol>().Count()>1)
            name += m.Parameters.IsEmpty ? "_WithoutArguments" : "_With_" + string.Join("_And_",m.Parameters.Select(p=>Identifier(TypeName(p.Type))));
        return name;
    }
    internal static string PropertySlot(IPropertySymbol p)=> "Value_"+Identifier(TypeName(p.ContainingType))+"_"+p.Name;
    public static string Define(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named || named.TypeKind != TypeKind.Interface)
            throw new Review("Supply a concrete manual fake for " + TypeName(type));
        var members = named.AllInterfaces.Prepend(named).SelectMany(i => i.GetMembers()).Where(m => !m.IsImplicitlyDeclared).ToList();
        var lines = new List<string>
        {
            "private sealed class " + Name(type) + " : " + TypeName(type),
            "{"
        };
        foreach (var member in members)
        {
            if (member.IsStatic)
            {
                if (member.IsAbstract)
                    throw new Review("Static abstract members require a hand-written fake.");
                continue;
            }

            var owner = TypeName(member.ContainingType) + ".";
            if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary } m)
            {
                if (m.IsGenericMethod || m.ReturnsByRef || m.ReturnsByRefReadonly || m.Parameters.Any(x => x.RefKind != RefKind.None || x.Type.IsRefLikeType))
                    throw new Review("Supply a manual implementation of " + m.ToDisplayString());
                var slot = Slot(m);
                var rt = TypeName(m.ReturnType);
                lines.Add("    public int Calls_" + slot + " { get; private set; }");
                lines.Add("    public " + (m.ReturnsVoid ? "Action" : "Func<" + rt + ">") + " On_" + slot + " { get; set; } = " + (m.ReturnsVoid ? "() => { };" : "() => default!;"));
                lines.Add("    " + rt + " " + owner + Id(m.Name) + "(" + string.Join(", ", m.Parameters.Select(x => TypeName(x.Type) + " " + Id(x.Name))) + ")");
                lines.Add("    {");
                lines.Add("        Calls_" + slot + "++;");
                lines.Add("        " + (m.ReturnsVoid ? "" : "return ") + "On_" + slot + "();");
                lines.Add("    }");
            }
            else if (member is IPropertySymbol p && !p.IsIndexer)
            {
                string storage=PropertySlot(p);
                lines.Add("    public "+TypeName(p.Type)+" "+storage+" { get; set; } = default!;");
                lines.Add("    " + TypeName(p.Type) + " " + owner + Id(p.Name) + " { " + (p.GetMethod != null ? "get => "+storage+"; " : "") + (p.SetMethod != null ? (p.SetMethod.IsInitOnly ? "init" : "set") + " => "+storage+" = value; " : "") + "}");
            }
            else if (member is IEventSymbol ev)
                lines.Add("    event " + TypeName(ev.Type) + " " + owner + Id(ev.Name) + " { add { } remove { } }");
            else if (member is not IMethodSymbol)
                throw new Review("Supply a manual implementation of " + member.ToDisplayString());
        }

        lines.Add("}");
        return string.Join("\n", lines);
    }
}
