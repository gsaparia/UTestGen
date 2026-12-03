using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace UTestGen.Engine;
internal record Value(string Code, object? Data);
internal sealed record Instance(ITypeSymbol Type, IReadOnlyDictionary<string, object?>? Members = null);
internal sealed record Proxy(ITypeSymbol Type, string Local);
internal sealed class Review(string message) : Exception(message);
internal static class Fixtures
{
    public static string TypeName(ITypeSymbol t) => t.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    public static string Id(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    public static string Literal(object? v) => v == null ? "null" : SymbolDisplay.FormatPrimitive(v, true, false) ?? throw new Review("Unsupported constant type.");
    public static bool Async(ITypeSymbol t) => t is INamedTypeSymbol n && n.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" && n.Name is "Task" or "ValueTask";
    public static bool Open(ITypeSymbol t) => t is ITypeParameterSymbol || t is INamedTypeSymbol n && (n.TypeArguments.Any(Open) || n.ContainingType != null && Open(n.ContainingType));
    public static ITypeSymbol? Element(ITypeSymbol t) => t is IArrayTypeSymbol { Rank: 1 } a ? a.ElementType : t is INamedTypeSymbol { TypeArguments.Length: 1 } n && n.ContainingNamespace.ToDisplayString() == "System.Collections.Generic" && n.Name is "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" ? n.TypeArguments[0] : null;
    public static Value Make(ITypeSymbol t, int depth = 0, string? memberName=null, Value? memberValue=null)
    {
        string type = TypeName(t);
        if (depth > 4 || Open(t))
            throw new Review("Choose a concrete fixture for " + type);
        if (t.SpecialType == SpecialType.System_String)
            return new("\"sample\"", "sample");
        if (t.SpecialType == SpecialType.System_Boolean)
            return new("true", true);
        if (Numeric(t.SpecialType, 1)is { } number)
            return number;
        if (t.SpecialType == SpecialType.System_Char)
            return new("'a'", 'a');
        if (Element(t)is { } element)
            return Collection(t, element, 1, depth);
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            return new("null", null);
        if (t.IsValueType)
            return new("default(" + type + ")", new Instance(t));
        if (t is INamedTypeSymbol named && !named.IsAbstract && named.TypeKind == TypeKind.Class && !named.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
        {
            var ctor = named.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.All(p => p.RefKind == RefKind.None)).OrderBy(c => c.Parameters.Length).FirstOrDefault();
            if (ctor != null)
            {
                var args = ctor.Parameters.Select(p => p.Name==memberName && memberValue!=null ? memberValue : Make(p.Type, depth + 1)).ToArray();
                var members = new Dictionary<string, object?>();
                if (named.IsRecord)
                    foreach (var p in ctor.Parameters)
                    {
                        var property = named.GetMembers(p.Name).OfType<IPropertySymbol>().FirstOrDefault();
                        if (property?.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax) == true)
                            members[p.Name] = args[p.Ordinal].Data;
                    }

                return new("new " + type + "(" + string.Join(", ", args.Select(v => v.Code)) + ")", new Instance(t, members));
            }
        }

        throw new Review("Supply a fixture for " + type + ".");
    }

    public static Value? Numeric(SpecialType t, int n)
    {
        object? value = t switch
        {
            SpecialType.System_Int32 => n,
            SpecialType.System_Int64 => (long)n,
            SpecialType.System_Int16 => (short)n,
            SpecialType.System_Byte when n >= 0 => (byte)n,
            SpecialType.System_SByte => (sbyte)n,
            SpecialType.System_UInt32 when n >= 0 => (uint)n,
            SpecialType.System_UInt64 when n >= 0 => (ulong)n,
            SpecialType.System_UInt16 when n >= 0 => (ushort)n,
            SpecialType.System_Decimal => (decimal)n,
            SpecialType.System_Double => (double)n,
            SpecialType.System_Single => (float)n,
            _ => null
        };
        return value == null ? null : new(Literal(value), value);
    }

    public static Value Collection(ITypeSymbol type, ITypeSymbol element, int count, int depth = 0)
    {
        var values = Enumerable.Range(0, count).Select(i => Make(element, depth + 1)).ToArray();
        string concrete = type is IArrayTypeSymbol ? TypeName(element) + "[]" : "global::System.Collections.Generic.List<" + TypeName(element) + ">";
        return new("new " + concrete + " { " + string.Join(", ", values.Select(x => x.Code)) + " }", values.Select(x => x.Data).ToArray());
    }

    public static bool Mockable(ITypeSymbol t) => t.TypeKind == TypeKind.Interface || t.IsAbstract && !t.IsStatic;
    public static string MockValue(Proxy p, string library) => library == "Moq" ? p.Local + ".Object" : p.Local;
    public static string Declare(Proxy p, string lib)
    {
        string type = TypeName(p.Type);
        if (p.Type.TypeKind == TypeKind.Class && p.Type is INamedTypeSymbol cls && !cls.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
            throw new Review("Abstract dependency requires constructor arguments: " + type);
        var expr = lib switch
        {
            "Manual" => "new " + ManualFake.Name(p.Type) + "()",
            "Moq" => "new Mock<" + type + ">()",
            "NSubstitute" => "Substitute.For<" + type + ">()",
            "FakeItEasy" => "A.Fake<" + type + ">()",
            _ => throw new Review("Provide the team's manual fake for " + type)};
        return "var " + p.Local + " = " + expr + ";";
    }
}
