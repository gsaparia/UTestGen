using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

internal static class RelationalExamples
{
    internal static IEnumerable<(string Scenario,string Body)> Read(Target t, IMethodSymbol? ctor, Compilation? destination, Profile profile)
    {
        if(ctor?.Parameters is not [{Type:INamedTypeSymbol context}] || t.Method.Parameters.Length > 1)yield break;
        var calls=t.Syntax.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        if(calls.Count!=4 || calls.Select(c=>(t.Model.GetSymbolInfo(c).Symbol as IMethodSymbol)?.Name).ToArray()
           is not ["ToListAsync","OrderBy" or "OrderByDescending","Where","AsNoTracking"])yield break;
        if(calls[1].ArgumentList.Arguments.SingleOrDefault()?.Expression is not SimpleLambdaExpressionSyntax {Body:MemberAccessExpressionSyntax ordering} ||
           calls[2].ArgumentList.Arguments.SingleOrDefault()?.Expression is not SimpleLambdaExpressionSyntax filter ||
           t.Model.GetSymbolInfo(ordering).Symbol is not IPropertySymbol {SetMethod.DeclaredAccessibility:Accessibility.Public} sort ||
           calls[3].Expression is not MemberAccessExpressionSyntax {Expression:MemberAccessExpressionSyntax setAccess} ||
           t.Model.GetSymbolInfo(setAccess).Symbol is not IPropertySymbol {Type:INamedTypeSymbol {TypeArguments:[INamedTypeSymbol entity]}} set ||
           entity.IsAbstract || !entity.InstanceConstructors.Any(c=>c.Parameters.IsEmpty && c.DeclaredAccessibility==Accessibility.Public))yield break;
        var flag=t.Method.Parameters.FirstOrDefault();
        var predicate=filter.Body;
        if(flag!=null)
        {
            if(flag.Type.SpecialType!=SpecialType.System_Boolean || predicate is not BinaryExpressionSyntax binary ||
                !binary.IsKind(SyntaxKind.LogicalOrExpression) || !SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(binary.Left).Symbol,flag))yield break;
            predicate=binary.Right;
        }
        if(predicate is not MemberAccessExpressionSyntax condition || t.Model.GetSymbolInfo(condition).Symbol is not IPropertySymbol
            {Type.SpecialType:SpecialType.System_Boolean,SetMethod.DeclaredAccessibility:Accessibility.Public} active ||
            entity.GetMembers().OfType<IPropertySymbol>().Any(p=>p.IsRequired && p.Name!=sort.Name && p.Name!=active.Name))yield break;
        object[] values=sort.Type.SpecialType switch
        {
            SpecialType.System_String => ["Alpha","Middle","Zulu"],
            SpecialType.System_Decimal => [2.25m,0.50m,19.95m],
            _ => []
        };
        if(values.Length==0)yield break;
        bool descending=((MemberAccessExpressionSyntax)calls[1].Expression).Name.Identifier.ValueText=="OrderByDescending";
        foreach(bool all in flag==null ? new[]{false} : new[]{false,true})
        {
            var names=values.Where((v,i)=>all || i!=1).Order().ToArray();
            if(descending)Array.Reverse(names);
            var db=TypeName(context);
            var key=entity.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p=>p.Type.SpecialType==SpecialType.System_Int32 &&
                p.SetMethod?.DeclaredAccessibility==Accessibility.Public && (p.Name=="Id" || p.Name==entity.Name+"Id"));
            string identity(object value)=> (31+Array.IndexOf(values,value)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string row(object value,bool visible)=>"new "+TypeName(entity)+" { "+Id(sort.Name)+" = "+Literal(value)+", "+Id(active.Name)+" = "+Literal(visible)+(key==null?"":", "+Id(key.Name)+" = "+identity(value))+" }";
            var body="// Arrange\nvar options = new global::Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<"+db+">().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;\n"+
                "await using var db = new "+db+"(options);\nawait db.Database.EnsureCreatedAsync();\n"+
                "db."+Id(set.Name)+".AddRange("+row(values[2],true)+", "+row(values[1],false)+", "+row(values[0],true)+");\nawait db.SaveChangesAsync();\ndb.ChangeTracker.Clear();\n"+
                "var sut = new "+TypeName(t.Method.ContainingType)+"(db);\n\n// Act\nvar actual = await sut."+Id(t.Method.Name)+"("+(flag==null?"":Literal(all))+");\n\n// Assert\n"+
                ProviderQuery.AssertTrue(profile,"actual.Select(row => row."+Id(sort.Name)+").SequenceEqual(new[] { "+string.Join(", ",names.Select(n=>Literal(n)))+" })");
            if(key!=null)body+="\n"+ProviderQuery.AssertTrue(profile,"actual.Select(row => row."+Id(key.Name)+").SequenceEqual(new[] { "+string.Join(", ",names.Select(identity))+" })");
            yield return ((flag==null?active.Name+"Only":flag.Name+(all?"True":"False"))+"_ReturnsOrderedRows",body);
        }
    }
}
