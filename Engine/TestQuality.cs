using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal static class TestQuality
{
    public static string Pascal(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    public static string Name(Profile profile, string method, string condition, string outcome) =>
        profile.Naming.StartsWith("Should", StringComparison.Ordinal)
            ? $"Should_{outcome}_When_{Pascal(condition)}"
            : $"{method}_{Pascal(condition)}_{outcome}";

    // Only constants compared with this parameter establish its contractual boundaries.
    public static IEnumerable<int> Neighbors(Target t, IParameterSymbol input)
    {
        foreach (var comparison in t.Syntax.DescendantNodes().OfType<BinaryExpressionSyntax>())
        {
            if (comparison.OperatorToken.Text is not ("<" or "<=" or ">" or ">=" or "==" or "!=")) continue;
            foreach (var (operand, limit) in new[]{(comparison.Left,comparison.Right),(comparison.Right,comparison.Left)})
            {
                if (!SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(operand).Symbol, input) ||
                    t.Model.GetConstantValue(limit) is not {Value:int threshold}) continue;
                if (threshold > int.MinValue) yield return threshold-1;
                yield return threshold;
                if (threshold < int.MaxValue) yield return threshold+1;
            }
        }
    }

    // Populate writable, source-declared scalar auto-properties only. Assigning through
    // a custom setter could change the path being tested.
    public static (string Creation, List<(string Property,string Literal)> Fields) Payload(Value value, ITypeSymbol type)
    {
        var fields = new List<(string Property,string Literal)>();
        if (value.Data is not Instance || !value.Code.EndsWith("()",StringComparison.Ordinal) ||
            !value.Code.StartsWith("new ",StringComparison.Ordinal)) return (value.Code,fields);
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                property.SetMethod?.DeclaredAccessibility != Accessibility.Public ||
                !property.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is PropertyDeclarationSyntax {AccessorList:{} list}
                    && list.Accessors.All(a=>a.Body==null && a.ExpressionBody==null))) continue;
            var ordinal = fields.Count + 1;
            string? sample = property.Type.SpecialType switch
            {
                SpecialType.System_String => Literal(property.Name+" example"),
                SpecialType.System_Int32 => Literal(40+ordinal),
                SpecialType.System_Decimal => Literal(19.95m+ordinal),
                SpecialType.System_Boolean => "true",
                _ => null
            };
            if (sample!=null) fields.Add((Id(property.Name),sample));
            if (fields.Count==8) break;
        }
        return (fields.Count==0 ? value.Code : value.Code+" { "+string.Join(", ",fields.Select(f=>f.Property+" = "+f.Literal))+" }",fields);
    }

    public static string Condition(Target target, Variant variant, Dictionary<string, object?> values, IReadOnlyCollection<string> trace)
    {
        foreach (var guard in target.Syntax.DescendantNodes().OfType<IfStatementSyntax>())
        {
            if (guard.Condition is not BinaryExpressionSyntax {OperatorToken.Text:"==" or "!="} test ||
                target.Model.GetSymbolInfo(test.Left).Symbol is not IParameterSymbol left ||
                target.Model.GetSymbolInfo(test.Right).Symbol is not IParameterSymbol right ||
                !trace.Contains(test.SpanStart+"="+(test.OperatorToken.Text=="=="?"True":"False"))) continue;
            return Pascal(left.Name)+"Matches"+Pascal(right.Name);
        }
        if (variant.Name != "ValidInput") return Pascal(variant.Name);
        var method = target.Method;
        if (method.Parameters.Length == 1 && values.TryGetValue(method.Parameters[0].Name,out var value) && value is int or bool)
            return Pascal(method.Parameters[0].Name)+"Is"+value;
        return variant.Name;
    }
}
