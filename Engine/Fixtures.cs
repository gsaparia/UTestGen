using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;
internal record Value(string Code, object? Data);
internal sealed record Instance(ITypeSymbol Type, IReadOnlyDictionary<string, object?>? Members = null);
internal sealed record Proxy(ITypeSymbol Type, string Local);
internal sealed class Review(string message) : Exception(message);
internal static class Fixtures
{
    public static string TypeName(ITypeSymbol t) => t.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    public static string Id(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    public static string Literal(object? v) => v == null ? "null" : v is RuntimeExpectation calculation?calculation.Code:v is SymbolType token?"typeof("+TypeName(token.Type)+")":v is Type rt ? "typeof("+FrameworkValues.TypeCode(rt)+")" : v is decimal amount ? amount.ToString(CultureInfo.InvariantCulture)+"m" : SymbolDisplay.FormatPrimitive(v, true, false) ?? throw new Review("Unsupported constant type.");
    public static bool Async(ITypeSymbol t) => t is INamedTypeSymbol n && n.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" && n.Name is "Task" or "ValueTask";
    public static bool Open(ITypeSymbol t) => t is ITypeParameterSymbol || t is INamedTypeSymbol n && (n.TypeArguments.Any(Open) || n.ContainingType != null && Open(n.ContainingType));
    public static ITypeSymbol? Element(ITypeSymbol t) => t is IArrayTypeSymbol { Rank: 1 } a ? a.ElementType : t is INamedTypeSymbol { TypeArguments.Length: 1 } n && n.ContainingNamespace.ToDisplayString() == "System.Collections.Generic" && n.Name is "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" ? n.TypeArguments[0] : null;
    public static Value Make(ITypeSymbol t, int depth = 0, string? memberName=null, Value? memberValue=null)
    {
        string type = TypeName(t);
        if (Open(t))
            throw new Review("Choose a concrete fixture for " + type);
        if(FrameworkValues.Make(t, depth) is {} framework)return framework;
        if (t.SpecialType == SpecialType.System_String)
            return new("\"sample\"", "sample");
        if (t.SpecialType == SpecialType.System_Boolean)
            return new("true", true);
        if (Numeric(t.SpecialType, 1)is { } number)
            return number;
        if (t.SpecialType == SpecialType.System_Char)
            return new("'a'", 'a');
        if (depth > 6 && t.IsReferenceType) throw new Review("Constructor graph exceeds six levels at " + type + ". Supply a bounded instance.");
        if (Element(t)is { } element)
            return Collection(t, element, 1, depth);
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            return new("null", null);
        if(t is INamedTypeSymbol {IsTupleType:true} tuple)
        {
            var items=tuple.TupleElements.Select(p=>Make(p.Type,depth+1)).ToArray();
            return new("("+string.Join(", ",items.Select(i=>i.Code))+")",new TupleValues(items.Select(i=>i.Data).ToArray()));
        }
        if (t.IsValueType)
            return new("default(" + type + ")", new Instance(t));
        if(t is INamedTypeSymbol {TypeArguments:[INamedTypeSymbol func]} expression &&
            expression.OriginalDefinition.ToDisplayString()=="System.Linq.Expressions.Expression<TDelegate>" &&
            func.DelegateInvokeMethod is {Parameters:[var receiver]} invoke && receiver.Type is INamedTypeSymbol input)
        {
            var property=Members(input).OfType<IPropertySymbol>().FirstOrDefault(p=>!p.IsStatic && !p.IsIndexer &&
                p.GetMethod?.DeclaredAccessibility==Accessibility.Public && SymbolEqualityComparer.Default.Equals(p.Type,invoke.ReturnType));
            static IEnumerable<ISymbol> Members(INamedTypeSymbol type)
            {
                for(var current=type;current!=null;current=current.BaseType)
                    foreach(var member in current.GetMembers()) yield return member;
            }
            if(property==null && invoke.ReturnType.SpecialType==SpecialType.System_Object)
                property=Members(input).OfType<IPropertySymbol>().FirstOrDefault(p=>!p.IsStatic && !p.IsIndexer &&
                    p.GetMethod?.DeclaredAccessibility==Accessibility.Public && p.Type.SpecialType==SpecialType.System_String);
            if(property==null && SymbolEqualityComparer.Default.Equals(receiver.Type,invoke.ReturnType))return new("item => item",new Instance(t));
            if(property!=null)return new("item => item."+Id(property.Name)+(property.Type.NullableAnnotation==NullableAnnotation.Annotated?"!":""),new Instance(t));
            if(Members(input).OfType<IFieldSymbol>().FirstOrDefault(f=>!f.IsStatic && f.DeclaredAccessibility==Accessibility.Public &&
                SymbolEqualityComparer.Default.Equals(f.Type,invoke.ReturnType)) is {} field)
                return new("item => item."+Id(field.Name),new Instance(t));
        }
        if(t is INamedTypeSymbol {TypeKind:TypeKind.Delegate,DelegateInvokeMethod:{} fn} &&
            fn.Parameters.All(p=>p.RefKind==RefKind.None) && !fn.ReturnsByRef && !fn.ReturnsByRefReadonly)
        {
            var args="("+string.Join(", ",fn.Parameters.Select((p,i)=>Id(p.Name)))+")";
            return new(args+" => "+(fn.ReturnsVoid?"{ }":"default("+TypeName(fn.ReturnType)+")!"),new Instance(t));
        }
        if (t is INamedTypeSymbol {IsAbstract:true,TypeKind:TypeKind.Class} abstractType && !abstractType.IsStatic && depth<4)
        {
            // For source-declared base classes prefer a real, accessible concrete subtype.
            var assembly=abstractType.ContainingAssembly;
            if(abstractType.Locations.Any(l=>l.IsInSource))
            {
                IEnumerable<INamedTypeSymbol> Candidates(INamespaceSymbol ns)
                {
                    foreach(var child in ns.GetNamespaceMembers())foreach(var item in Candidates(child))yield return item;
                    foreach(var item in ns.GetTypeMembers().Where(n=>!n.IsAbstract && n.Arity==0 && n.DeclaredAccessibility==Accessibility.Public))yield return item;
                }
                foreach(var item in Candidates(assembly.GlobalNamespace))
                {
                    for(var parent=item.BaseType;parent!=null;parent=parent.BaseType)
                        if(SymbolEqualityComparer.Default.Equals(parent,abstractType))
                        {
                            try{return Make(item,depth+1);}catch(Review){break;}
                        }
                }
            }
        }
        if (t is INamedTypeSymbol named && !named.IsAbstract && named.TypeKind == TypeKind.Class && !named.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
        {
            var ctor = named.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.All(p => p.RefKind == RefKind.None)).OrderBy(c => c.Parameters.Length).FirstOrDefault();
            if (ctor != null)
            {
                var args = ctor.Parameters.Select(p => p.Name==memberName && memberValue!=null ? memberValue : ScenarioInputs.ConstructorValue(p, depth + 1)).ToArray();
                var members = new Dictionary<string, object?>();
                if (named.IsRecord)
                    foreach (var p in ctor.Parameters)
                    {
                        var property = named.GetMembers(p.Name).OfType<IPropertySymbol>().FirstOrDefault();
                        if (property?.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax) == true)
                            members[p.Name] = args[p.Ordinal].Data;
                    }

                if(ctor.IsImplicitlyDeclared && ctor.Parameters.IsEmpty && !named.IsRecord && depth<5)
                {
                    var assignments = new List<string>();
                    foreach(var property in named.GetMembers().OfType<IPropertySymbol>())
                    {
                        if(property.IsStatic || property.IsIndexer || property.IsVirtual || property.IsOverride ||
                            property.SetMethod?.DeclaredAccessibility!=Accessibility.Public ||
                            property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not PropertyDeclarationSyntax
                                {AccessorList:{} accessors} || accessors.Accessors.Any(a=>a.Body!=null || a.ExpressionBody!=null))continue;
                        var scalar=property.Type is INamedTypeSymbol {OriginalDefinition.SpecialType:SpecialType.System_Nullable_T, TypeArguments:[var underlying]} ? underlying : property.Type;
                        if(scalar.SpecialType is not (SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Decimal or SpecialType.System_Boolean))continue;
                        var value=Make(scalar,depth+1);
                        assignments.Add(Id(property.Name)+" = "+value.Code);
                        members[property.Name]=value.Data;
                    }
                    if(assignments.Count>0)return new("new "+type+" { "+string.Join(", ",assignments)+" }",new Instance(t,members));
                }
                return new("new " + type + "(" + string.Join(", ", args.Select(v => v.Code)) + ")", new Instance(t, members));
            }
        }

        if(t is INamedTypeSymbol {TypeKind:TypeKind.Class} opaque)
        {
            foreach(var member in opaque.GetMembers().OfType<IPropertySymbol>())
                if(member.IsStatic && member.Name is "Default" or "Empty" && member.GetMethod?.DeclaredAccessibility==Accessibility.Public &&
                    member.Type.NullableAnnotation!=NullableAnnotation.Annotated && SymbolEqualityComparer.Default.Equals(member.Type,t))
                    return new(type+"."+Id(member.Name),new Instance(t));
        }
        if(t is INamedTypeSymbol {TypeKind:TypeKind.Class} context && depth<4)
        {
            foreach(var factory in context.GetMembers("Create").OfType<IMethodSymbol>().Where(m=>m.IsStatic && !m.IsGenericMethod &&
                m.DeclaredAccessibility==Accessibility.Public && SymbolEqualityComparer.Default.Equals(m.ReturnType,context) &&
                m.Parameters.All(p=>p.RefKind==RefKind.None && p.Type.SpecialType is SpecialType.System_Int32 or SpecialType.System_String or SpecialType.System_Boolean)))
            {
                if(factory.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax declaration)continue;
                var body=declaration.ExpressionBody?.Expression ?? (declaration.Body?.Statements is [ReturnStatementSyntax ret]?ret.Expression:null);
                if(body is not BaseObjectCreationExpressionSyntax {Initializer:null} creation ||
                    creation.ArgumentList?.Arguments.Any(a=>a.Expression is not IdentifierNameSyntax and not LiteralExpressionSyntax)==true)continue;
                var values=factory.Parameters.Select(p=>Make(p.Type,depth+1)).ToArray();
                return new(type+"."+Id(factory.Name)+"("+string.Join(", ",values.Select(v=>v.Code))+")",new Instance(t));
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
            SpecialType.System_Int16 when n is >=short.MinValue and <=short.MaxValue => (short)n,
            SpecialType.System_Byte when n is >=0 and <=byte.MaxValue => (byte)n,
            SpecialType.System_SByte when n is >=sbyte.MinValue and <=sbyte.MaxValue => (sbyte)n,
            SpecialType.System_UInt32 when n >= 0 => (uint)n,
            SpecialType.System_UInt64 when n >= 0 => (ulong)n,
            SpecialType.System_UInt16 when n is >=0 and <=ushort.MaxValue => (ushort)n,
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
