using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

internal sealed record ProviderQuery(Target Target, IMethodSymbol? Factory, IPropertySymbol? Expected,
    ITypeSymbol? ElementType, string? Reason, string[]? Arguments=null, bool Ordered=true)
{
    public bool CanRun => Reason == null;

    // Reuse a fixture in the selected test assembly. Never execute it while inspecting the solution.
    public static ProviderQuery? Describe(Target target, IMethodSymbol? ctor, Compilation? destination, CancellationToken ct)
    {
        if (ctor?.Parameters is not [{ Type: INamedTypeSymbol context }] || !IsContext(context) ||
            target.Syntax is not MethodDeclarationSyntax method ||
            target.Method.ReturnType is not INamedTypeSymbol task || !Async(task) ||
            task.TypeArguments.FirstOrDefault() is not {} list || Element(list) is not {} element)
            return null;
        ExpressionSyntax? body = method.ExpressionBody?.Expression ??
            (method.Body?.Statements is [ReturnStatementSyntax ret] ? ret.Expression : null);
        if (body is AwaitExpressionSyntax awaited) body = awaited.Expression;
        if (body is not InvocationExpressionSyntax end ||
            target.Model.GetSymbolInfo(end,ct).Symbol is not IMethodSymbol {Name:"ToListAsync" or "ToArrayAsync"} terminal ||
            terminal.ContainingType.ToDisplayString()!="Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions")
            return null;
        var reads = body.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Select(n=>target.Model.GetSymbolInfo(n,ct).Symbol).OfType<IPropertySymbol>().ToArray();
        var sets = reads.Where(p=>p.Type is INamedTypeSymbol n && n.OriginalDefinition.ToDisplayString()=="Microsoft.EntityFrameworkCore.DbSet<TEntity>")
            .Select(p=>p.Name).Distinct().ToArray();
        if (sets.Length==0) return null;
        var navigations = reads.Where(p=>Element(p.Type)?.TypeKind==TypeKind.Class && Element(p.Type)?.SpecialType==SpecialType.None)
            .Select(p=>p.Name).Distinct();
        var methodName = target.Method.Name;
        var expectedName = "Expected" + (methodName.EndsWith("Async",StringComparison.Ordinal) ? methodName[..^5] : methodName);
        var prefix = expectedName["Expected".Length..];
        bool IsToken(IParameterSymbol p) => p.Type.ToDisplayString()=="System.Threading.CancellationToken";
        var inputNames = target.Method.Parameters.Select(p=>prefix+char.ToUpperInvariant(p.Name[0])+p.Name[1..]).ToArray();
        var requiredInputs=target.Method.Parameters.Where(p=>!IsToken(p)).Select(p=>inputNames[p.Ordinal]).ToArray();
        var reason = $"Requires a database-free {context.Name} fixture with fake {string.Join(" and ",sets.Concat(navigations))} and independently specified {expectedName} rows." + (requiredInputs.Length==0 ? "" : " Supply fixture input "+string.Join(", ",requiredInputs)+".");
        if (destination==null) return new(target,null,null,element,reason);
        var properties = destination.GetSymbolsWithName(expectedName,SymbolFilter.Member,ct).OfType<IPropertySymbol>()
            .Where(p=>p.IsStatic && p.GetMethod!=null && destination.IsSymbolAccessibleWithin(p.GetMethod,destination.Assembly) &&
                Element(p.Type) is {} e && SameType(e,element));
        var matches = (from expected in properties
                       from factory in expected.ContainingType.GetMembers().OfType<IMethodSymbol>()
                       where factory.IsStatic && factory.MethodKind==MethodKind.Ordinary && !factory.IsGenericMethod &&
                             !Open(factory.ContainingType) && factory.Parameters.Length==0 &&
                             destination.IsSymbolAccessibleWithin(factory,destination.Assembly) &&
                             SameType(Async(factory.ReturnType) && factory.ReturnType is INamedTypeSymbol {TypeArguments.Length:1} a ? a.TypeArguments[0] : factory.ReturnType, context)
                       select (factory,expected)).Take(2).ToArray();
        if (matches.Length!=1) return new(target,null,null,element,reason + (matches.Length>1 ? " Multiple matching factories were found." : ""));
        if (!Scalar(element) && !Properties(element).Any()) return new(target,null,null,element,"Requires a comparable projection for "+element.Name+".");
        var fixture=matches[0].factory.ContainingType;
        foreach(var p in target.Method.Parameters)
            if(!IsToken(p) && !fixture.GetMembers(inputNames[p.Ordinal]).OfType<IPropertySymbol>().Any(prop=>prop.IsStatic && prop.GetMethod!=null &&
                destination.IsSymbolAccessibleWithin(prop.GetMethod,destination.Assembly) && SameType(prop.Type,p.Type)))
                return new(target,null,null,element,reason);
        // Only operators on the outer query impose an order on its returned rows.
        ExpressionSyntax chain=end;
        bool ordered=false;
        while(chain is InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax op} invocation)
        {
            if(target.Model.GetSymbolInfo(invocation,ct).Symbol is IMethodSymbol ordering &&
                ordering.ContainingType.ToDisplayString()=="System.Linq.Queryable" && ordering.Name is "OrderBy" or "OrderByDescending")
                ordered=true;
            chain=op.Expression;
        }
        return new(target,matches[0].factory,matches[0].expected,element,null,inputNames,ordered);
    }

    public static string? MissingFixture(Target target, IMethodSymbol? ctor)
    {
        if(ctor?.Parameters.Select(p=>p.Type).OfType<INamedTypeSymbol>().FirstOrDefault(IsContext) is not {} db)
            return null;
        var properties=target.Syntax.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Select(n=>target.Model.GetSymbolInfo(n).Symbol).OfType<IPropertySymbol>()
            .Where(p=>p.Type is INamedTypeSymbol n && n.OriginalDefinition.ToDisplayString()=="Microsoft.EntityFrameworkCore.DbSet<TEntity>")
            .Select(p=>p.Name).Distinct().ToArray();
        var procedure=target.Syntax.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(i=>i.ArgumentList.Arguments.FirstOrDefault()?.Expression).OfType<LiteralExpressionSyntax>()
            .FirstOrDefault(l=>l.Token.ValueText.StartsWith("sp_",StringComparison.OrdinalIgnoreCase));
        if(procedure!=null)
        {
            var guards=procedure.Ancestors().OfType<IfStatementSyntax>().Reverse().Select(i=>
                (i.Statement.Span.Contains(procedure.Span)?"":"!(")+i.Condition+(i.Statement.Span.Contains(procedure.Span)?"":")")).ToArray();
            var scope=guards.Length==0?"":" On the path where "+string.Join(" and ",guards)+",";
            return $"Requires an injectable command or repository boundary.{scope} Provide a fake command executor for {procedure.Token.ValueText} with scripted response rows.";
        }
        if(properties.Length>0)return $"Requires an in-memory {db.Name} fixture with fake rows for {string.Join(", ",properties)} and an expected outcome for {target.Method.Name}.";
        return null;
    }
    internal static bool IsContext(INamedTypeSymbol? type) =>
        type!=null && (type.ToDisplayString()=="Microsoft.EntityFrameworkCore.DbContext" || IsContext(type.BaseType));
    static bool SameType(ITypeSymbol left,ITypeSymbol right) => TypeName(left)==TypeName(right) &&
        left.ContainingAssembly?.Identity.Name==right.ContainingAssembly?.Identity.Name;
    static bool Scalar(ITypeSymbol type) => type.SpecialType!=SpecialType.None || type.TypeKind==TypeKind.Enum ||
        type.ToDisplayString() is "System.Guid" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly" ||
        type is INamedTypeSymbol {OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable && Scalar(nullable.TypeArguments[0]);
    static IEnumerable<IPropertySymbol> Properties(ITypeSymbol type) => type.GetMembers().OfType<IPropertySymbol>()
        .Where(p=>!p.IsStatic && !p.IsIndexer && p.GetMethod?.DeclaredAccessibility==Accessibility.Public &&
            (Scalar(p.Type) || p.Type is IArrayTypeSymbol {Rank:1} a && Scalar(a.ElementType)));

    internal static string AssertTrue(Profile p,string expression) => p.Assertions switch
    {
        "FluentAssertions"=>"("+expression+").Should().BeTrue();","Shouldly"=>"("+expression+").ShouldBeTrue();",
        _=>p.Framework switch {"NUnit"=>"Assert.That("+expression+", Is.True);","MSTest"=>"Assert.IsTrue("+expression+");",_=>"Assert.True("+expression+");"}
    };

    public string Body(Profile profile)
    {
        if (Reason!=null) throw new Review(Reason);
        string fixture=TypeName(Factory!.ContainingType);
        var lines=new List<string> {
            "// Arrange",
            "await using var db = "+(Async(Factory.ReturnType)?"await ":"")+fixture+"."+Id(Factory.Name)+"();",
            "var expected = "+fixture+"."+Id(Expected!.Name)+".ToArray();",
            "var sut = new "+TypeName(Target.Method.ContainingType)+"(db);",
            "", "// Act", "var actual = (await sut."+Id(Target.Method.Name)+"("+string.Join(", ",Arguments!.Select((name,i)=>Target.Method.Parameters[i].Type.ToDisplayString()=="System.Threading.CancellationToken" ? "global::System.Threading.CancellationToken.None" : fixture+"."+Id(name)))+")).ToArray();",
            "", "// Assert", AssertTrue(profile,"expected.Length > 0"),
            Generator.PropertyEqual(profile,"expected.Length","actual.Length")
        };
        if(!Ordered)
        {
            var match=Scalar(ElementType!) ? "object.Equals(row, expectedRow)" : string.Join(" && ",Properties(ElementType!).Select(p=>
                p.Type is IArrayTypeSymbol ? "global::System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(row."+Id(p.Name)+", expectedRow."+Id(p.Name)+")" :
                "object.Equals(row."+Id(p.Name)+", expectedRow."+Id(p.Name)+")"));
            lines.AddRange(["var remaining = actual.ToList();","foreach (var expectedRow in expected)","{",
                "    var index = remaining.FindIndex(row => "+match+");","    "+AssertTrue(profile,"index >= 0"),"    remaining.RemoveAt(index);","}"]);
            return string.Join("\n",lines);
        }
        lines.AddRange(["for (var i = 0; i < expected.Length; i++)","{"]);
        if(Scalar(ElementType!)) lines.Add("    "+Generator.PropertyEqual(profile,"expected[i]","actual[i]"));
        else foreach(var p in Properties(ElementType!))
        {
            var lhs="expected[i]."+Id(p.Name); var rhs="actual[i]."+Id(p.Name);
            lines.Add("    "+(p.Type is IArrayTypeSymbol ?
                AssertTrue(profile,"global::System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals("+lhs+", "+rhs+")"):
                Generator.PropertyEqual(profile,lhs,rhs)));
        }
        lines.Add("}");
        return string.Join("\n",lines);
    }
}
