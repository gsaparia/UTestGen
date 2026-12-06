using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// Recognize a small set of relational read contracts. Use fresh, process-local fake data for each test.
internal static class SeededReads
{
    static IPropertySymbol[] Properties(INamedTypeSymbol type)=>type.GetMembers().OfType<IPropertySymbol>()
        .Where(p=>!p.IsStatic && !p.IsIndexer && p.SetMethod?.DeclaredAccessibility==Accessibility.Public).ToArray();
    static IPropertySymbol? Key(INamedTypeSymbol entity)=>Properties(entity).FirstOrDefault(p=>
        p.Type.SpecialType==SpecialType.System_Int32 && (p.Name==entity.Name+"Id" || p.Name=="Id"));
    static bool Constructible(INamedTypeSymbol entity)=>!entity.IsAbstract && entity.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.IsEmpty);
    static string Seed(INamedTypeSymbol entity,int id,string label,Dictionary<string,string>? overrides=null)
    {
        var values=new Dictionary<string,string>();
        if(Key(entity) is {} key)values[key.Name]=Literal(id);
        foreach(var p in Properties(entity).Where(p=>p.Type.SpecialType==SpecialType.System_String))values[p.Name]=Literal(label+" "+p.Name);
        foreach(var (k,v) in overrides??[])values[k]=v;
        return "new "+TypeName(entity)+" { "+string.Join(", ",values.Select(p=>Id(p.Key)+" = "+p.Value))+" }";
    }
    static string Start(Target t,INamedTypeSymbol context)=>"// Arrange\nvar options = new global::Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<"+TypeName(context)+">().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;\nawait using var db = new "+TypeName(context)+"(options);\nawait db.Database.EnsureCreatedAsync();\n";
    static string Act(Target t,string args)=>"await db.SaveChangesAsync();\ndb.ChangeTracker.Clear();\nvar sut = new "+TypeName(t.Method.ContainingType)+"(db);\n\n// Act\nvar actual = await sut."+Id(t.Method.Name)+"("+args+");\n\n// Assert\n";
    public static IEnumerable<(string Scenario,string Body)> Read(Target t,IMethodSymbol? ctor,Compilation? destination,Profile profile)
    {
        if(ctor?.Parameters is not [{Type:INamedTypeSymbol context}] || t.Syntax is not MethodDeclarationSyntax {ExpressionBody.Expression:{} expr})yield break;
        if(expr is AwaitExpressionSyntax a)expr=a.Expression;
        var chain=new List<InvocationExpressionSyntax>();
        while(expr is InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax receiver} c)
        {chain.Add(c);expr=receiver.Expression;}
        if(chain.Count==0 || expr is not MemberAccessExpressionSyntax || t.Model.GetSymbolInfo(expr).Symbol is not IPropertySymbol {Type:INamedTypeSymbol {TypeArguments:[INamedTypeSymbol entity]} setType} set ||
           setType.OriginalDefinition.ToDisplayString()!="Microsoft.EntityFrameworkCore.DbSet<TEntity>" || !Constructible(entity) || Key(entity) is not {} key)yield break;
        var ops=chain.Select(c=>t.Model.GetSymbolInfo(c).Symbol as IMethodSymbol).ToArray();
        if(ops.Any(op=>op==null || op.ContainingType.ToDisplayString() is not ("Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions" or "System.Linq.Queryable")))yield break;
        var names=ops.Select(op=>op!.Name).ToArray();
        ExpressionSyntax? Lambda(int i)=>(chain[i].ArgumentList.Arguments.FirstOrDefault()?.Expression as SimpleLambdaExpressionSyntax)?.Body as ExpressionSyntax;
        string add="db."+Id(set.Name)+".AddRange(";
        bool hasToken=t.Method.Parameters.LastOrDefault()?.Type.ToDisplayString()=="System.Threading.CancellationToken";
        var filters=t.Method.Parameters.Where(p=>!hasToken || p.Ordinal!=t.Method.Parameters.Length-1).ToArray();
        if(names is ["ToListAsync","OrderBy","AsNoTracking"] && filters.Length==0 && Lambda(1) is {} orderExpression &&
            SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(orderExpression).Symbol,key))
        {
            foreach(bool empty in new[]{false,true})
            {
                string arrange=Start(t,context)+(empty?"":add+Seed(entity,29,"Second")+", "+Seed(entity,17,"First")+");\n");
                yield return (empty?"EmptySet_ReturnsEmptyList":"SeededRows_ReturnsAscendingKeys",arrange+Act(t,hasToken?"global::System.Threading.CancellationToken.None":"")+
                    ProviderQuery.AssertTrue(profile,"actual.Select(row => row."+Id(key.Name)+").SequenceEqual("+(empty?"Array.Empty<int>()":"new[] { 17, 29 }")+")"));
            }
            yield break;
        }
        if(names is ["SingleOrDefaultAsync","AsNoTracking"] && filters is [var filterParameter] && Lambda(0) is BinaryExpressionSyntax condition && condition.IsKind(SyntaxKind.EqualsExpression) &&
           t.Model.GetSymbolInfo(condition.Right).Symbol is IParameterSymbol parameter && SymbolEqualityComparer.Default.Equals(parameter,filterParameter) &&
           t.Model.GetSymbolInfo(condition.Left).Symbol is IPropertySymbol field && (field.Name==key.Name || field.Type.SpecialType==SpecialType.System_String))
        {
            foreach(var present in new[]{true,false})
            {
                var input=field.Name==key.Name?Literal(present?29:73):Literal((present?"Second":"Absent")+" "+field.Name);
                var arrange=Start(t,context)+add+Seed(entity,17,"First")+", "+Seed(entity,29,"Second")+");\n";
                yield return (present?"MatchingKey_ReturnsStoredEntity":"UnknownKey_ReturnsNull",arrange+Act(t,input+(hasToken?", global::System.Threading.CancellationToken.None":""))+(present?
                    Generator.PropertyEqual(profile,"29","actual!."+Id(key.Name)):ProviderQuery.AssertTrue(profile,"actual is null")));
            }
        }
        if(names is ["ToListAsync","OrderBy","Where","AsNoTracking"] && Lambda(1) is {} ordering &&
           t.Model.GetSymbolInfo(ordering).Symbol is IPropertySymbol orderKey && orderKey.Name==key.Name &&
           Lambda(2) is BinaryExpressionSyntax predicate && predicate.IsKind(SyntaxKind.EqualsExpression) &&
           t.Method.Parameters is [{Type.SpecialType:SpecialType.System_Int32} owner] &&
           SymbolEqualityComparer.Default.Equals(t.Model.GetSymbolInfo(predicate.Right).Symbol,owner) &&
           t.Model.GetSymbolInfo(predicate.Left).Symbol is IPropertySymbol {Type.SpecialType:SpecialType.System_Int32} foreignKey)
        {
            var navigation=Properties(entity).FirstOrDefault(p=>p.Type is INamedTypeSymbol principalType &&
                Constructible(principalType) && Key(principalType)!=null && p.Name+"Id"==foreignKey.Name);
            if(navigation?.Type is INamedTypeSymbol principalType)
            {
                string row(int id,int parent)=>Seed(entity,id,"Row"+id,new(){[foreignKey.Name]=Literal(parent)});
                var seed=Start(t,context)+"db.AddRange("+Seed(principalType,17,"First")+", "+Seed(principalType,29,"Other")+");\n"+
                    add+row(35,17)+", "+row(21,29)+", "+row(11,17)+");\n";
                foreach(bool present in new[]{true,false})
                    yield return (present?"MatchingOwner_ReturnsOnlyOwnedRows":"MissingOwner_ReturnsNoRows",seed+Act(t,present?"17":"73")+
                        ProviderQuery.AssertTrue(profile,"actual.Select(row => row."+Id(key.Name)+").SequenceEqual("+(present?"new[] { 11, 35 }":"Array.Empty<int>()")+")"));
            }
        }
        if(t.Method.Parameters.Length!=0)yield break;
        if(names is ["ToListAsync","ThenBy","OrderBy","AsNoTracking"] && Lambda(1) is {} second && Lambda(2) is {} first &&
            t.Model.GetSymbolInfo(first).Symbol is IPropertySymbol {Type.SpecialType:SpecialType.System_String} primary &&
            t.Model.GetSymbolInfo(second).Symbol is IPropertySymbol {Type.SpecialType:SpecialType.System_String} secondary && primary.Name!=secondary.Name)
        {
            string row(int id,string a,string b)=>Seed(entity,id,"Row"+id,new(){[primary.Name]=Literal(a),[secondary.Name]=Literal(b)});
            yield return ("TiedPrimaryValues_OrdersByBothKeys",Start(t,context)+add+row(11,"South","A")+", "+row(22,"North","Z")+", "+row(33,"North","B")+");\n"+Act(t,"")+
                ProviderQuery.AssertTrue(profile,"actual.Select(item => item."+Id(key.Name)+").SequenceEqual(new[] { 33, 22, 11 })"));
        }
        if(names is not ["ToListAsync","Select","OrderBy","AsNoTracking"] || Lambda(1) is not ObjectCreationExpressionSyntax creation ||
           Lambda(2) is not {} order || t.Model.GetSymbolInfo(order).Symbol is not IPropertySymbol {Type.SpecialType:SpecialType.System_String} sort ||
           t.Model.GetSymbolInfo(creation).Symbol is not IMethodSymbol dtoCtor || creation.ArgumentList==null)yield break;
        var dto=dtoCtor.ContainingType;
        var arrays=Properties(dto).Where(p=>p.Type is IArrayTypeSymbol {ElementType.SpecialType:SpecialType.System_Int32}).ToArray();
        if(arrays is not [var array])yield break;
        var navs=creation.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Select(m=>t.Model.GetSymbolInfo(m).Symbol).OfType<IPropertySymbol>()
            .Where(p=>SymbolEqualityComparer.Default.Equals(p.ContainingType,entity) && Element(p.Type) is INamedTypeSymbol).DistinctBy(p=>p.Name).ToList();
        if(navs.Count!=1 || Element(navs[0].Type) is not INamedTypeSymbol join || !Constructible(join))yield break;
        var principals=Properties(join).Where(p=>p.Type is INamedTypeSymbol n && Key(n)!=null && !SymbolEqualityComparer.Default.Equals(n,entity) &&
            array.Name==Key(n)!.Name+"s" && Constructible(n)).ToArray();
        if(principals is not [var principal] || principal.Type is not INamedTypeSymbol related || Key(related) is not {} relatedKey)yield break;
        var setOfRelated=context.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p=>p.Type is INamedTypeSymbol {TypeArguments:[var arg]} generic &&
            generic.OriginalDefinition.ToDisplayString()=="Microsoft.EntityFrameworkCore.DbSet<TEntity>" && SymbolEqualityComparer.Default.Equals(arg,related));
        if(setOfRelated==null || !Properties(join).Any(p=>p.Name==relatedKey.Name) || !Properties(join).Any(p=>p.Name==key.Name))yield break;
        var scalar=Properties(dto).Where(p=>p.Name!=array.Name).ToArray();
        if(scalar.Any(p=>!Properties(entity).Any(e=>e.Name==p.Name && SymbolEqualityComparer.Default.Equals(e.Type,p.Type)) ||
           p.Name!=key.Name && p.Type.SpecialType is not (SpecialType.System_String or SpecialType.System_Boolean)))yield break;
        string label(int n)=>new[]{"Zulu","Alpha","Middle"}[n];
        int[] ids=[31,52,73];
        string value(IPropertySymbol p,int n)=>p.Name==key.Name?Literal(ids[n]):p.Type.SpecialType==SpecialType.System_Boolean?Literal(n==1):Literal(label(n)+" "+p.Name);
        var setup=Start(t,context)+add+string.Join(", ",Enumerable.Range(0,3).Select(n=>Seed(entity,ids[n],label(n),scalar.ToDictionary(p=>p.Name,p=>value(p,n)))))+");\n";
        setup+="db."+Id(setOfRelated.Name)+".AddRange("+Seed(related,101,"First")+", "+Seed(related,202,"Second")+");\n";
        string link(int parent,int child)=>"new "+TypeName(join)+" { "+Id(key.Name)+" = "+parent+", "+Id(relatedKey.Name)+" = "+child+" }";
        setup+="db.AddRange("+link(52,202)+", "+link(52,101)+", "+link(73,202)+");\n";
        var assertions=new List<string>{Generator.PropertyEqual(profile,"3","actual.Count")};
        foreach(var (n,i) in new[]{1,2,0}.Select((n,i)=>(n,i)))
        {
            foreach(var p in scalar)assertions.Add(Generator.PropertyEqual(profile,value(p,n),"actual["+i+"]."+Id(p.Name)));
            string expected=n==1?"new[] { 101, 202 }":n==2?"new[] { 202 }":"Array.Empty<int>()";
            assertions.Add(ProviderQuery.AssertTrue(profile,"actual["+i+"]."+Id(array.Name)+".OrderBy(id => id).SequenceEqual("+expected+")"));
        }
        yield return ("SeededRelationships_ProjectsExpectedRows",setup+Act(t,"")+string.Join("\n",assertions));
    }
    internal static IEnumerable<(string Scenario,string Body)> StorageBoundaries(Target t,IMethodSymbol? ctor,Compilation? destination,Profile profile)
    {
        if(ctor?.Parameters is not [{Type:INamedTypeSymbol context}] || t.Syntax is not MethodDeclarationSyntax method ||
           context.GetMembers("OnConfiguring").Length!=0 ||
           !context.BaseTypeChain().Any(n=>n.ToDisplayString()=="Microsoft.EntityFrameworkCore.DbContext"))yield break;
        if(method.Body?.Statements is [ExpressionStatementSyntax {Expression:InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax insert,ArgumentList.Arguments:[var value]} adding},
                ExpressionStatementSyntax {Expression:AwaitExpressionSyntax {Expression:InvocationExpressionSyntax save}}] &&
            t.Model.GetSymbolInfo(adding).Symbol is IMethodSymbol {Name:"Add",ContainingType.OriginalDefinition.Name:"DbSet"} &&
            t.Model.GetSymbolInfo(insert.Expression).Symbol is IPropertySymbol {Type:INamedTypeSymbol {TypeArguments:[INamedTypeSymbol row]} setType} set &&
            setType.OriginalDefinition.ToDisplayString()=="Microsoft.EntityFrameworkCore.DbSet<TEntity>" && Constructible(row) && Key(row) is {} key &&
            t.Model.GetSymbolInfo(save).Symbol is IMethodSymbol {Name:"SaveChangesAsync",ContainingType.Name:"DbContext"} &&
            t.Model.GetSymbolInfo(value.Expression).Symbol is IParameterSymbol input && input.Ordinal==0 &&
            t.Method.Parameters.Skip(1).All(p=>p.Type.ToDisplayString()=="System.Threading.CancellationToken") &&
            context.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters is [{Type:INamedTypeSymbol {Name:"DbContextOptions"}}]))
        {
            string inputArgs=string.Join(", ",t.Method.Parameters.Select(p=>p.Ordinal==0?"entity":"global::System.Threading.CancellationToken.None"));
            yield return ("InsertedEntity_PersistsInFreshContext",Start(t,context)+"var entity = "+Seed(row,37,"Inserted")+";\nvar sut = new "+TypeName(t.Method.ContainingType)+"(db);\n\n// Act\nawait sut."+Id(t.Method.Name)+"("+inputArgs+");\n\n// Assert\nawait using var reader = new "+TypeName(context)+"(options);\nvar actual = await reader."+Id(set.Name)+".SingleAsync();\n"+
                Generator.PropertyEqual(profile,"37","actual."+Id(key.Name))+"\n"+string.Join("\n",Properties(row).Where(p=>p.Type.SpecialType==SpecialType.System_String).Select(p=>Generator.PropertyEqual(profile,Literal("Inserted "+p.Name),"actual."+Id(p.Name)))));
            yield break;
        }
        if(method.Body?.Statements.FirstOrDefault() is not LocalDeclarationStatementSyntax &&
           method.ExpressionBody?.Expression is not AwaitExpressionSyntax {Expression:InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax {Name.Identifier.ValueText:"ExecuteUpdateAsync"}}})yield break;
        var parameters=t.Method.Parameters;
        var args=string.Join(", ",parameters.Select(p=>Id(p.Name)));
        var arrange=Start(t,context);
        foreach(var p in parameters)
        {
            if(p.Type.SpecialType is not (SpecialType.System_String or SpecialType.System_Int32) &&
               p.Type is not INamedTypeSymbol {OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} &&
               p.Type is not INamedTypeSymbol {TypeKind:TypeKind.Delegate,DelegateInvokeMethod.Parameters.Length:1} && p.Type.ToDisplayString()!="System.DateTime")yield break;
            arrange+=TypeName(p.Type)+(p.NullableAnnotation==NullableAnnotation.Annotated && p.Type.IsReferenceType?"?":"")+" "+Id(p.Name)+" = "+
                (p.Type.TypeKind==TypeKind.Delegate?"_ => throw new InvalidOperationException(\"Unexpected callback for a missing row.\")":Make(p.Type).Code)+";\n";
        }
        if(method.Body?.Statements.FirstOrDefault() is LocalDeclarationStatementSyntax {Declaration.Variables:[var variable]} &&
           variable.Initializer?.Value is AwaitExpressionSyntax {Expression:InvocationExpressionSyntax lookup} &&
           t.Model.GetSymbolInfo(lookup).Symbol is IMethodSymbol {Name:"SingleOrDefaultAsync" or "FirstOrDefaultAsync"} terminal &&
           terminal.ContainingType.ToDisplayString()=="Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions" &&
           lookup.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(a=>t.Model.GetSymbolInfo(a).Symbol is IPropertySymbol {Type:INamedTypeSymbol {OriginalDefinition.Name:"DbSet",TypeArguments:[INamedTypeSymbol entity]}} && Key(entity)!=null) &&
           !lookup.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(c=>(t.Model.GetSymbolInfo(c).Symbol as IMethodSymbol)?.Name.Contains("Sql")==true) &&
           method.Body.Statements.Skip(1).FirstOrDefault() is IfStatementSyntax {Condition:IsPatternExpressionSyntax guard,Statement:ReturnStatementSyntax ret} &&
           guard.Expression.ToString()==variable.Identifier.ValueText && guard.Pattern is ConstantPatternSyntax {Expression:LiteralExpressionSyntax nullPattern} && nullPattern.IsKind(SyntaxKind.NullLiteralExpression) &&
           ret.Expression is LiteralExpressionSyntax result && (result.IsKind(SyntaxKind.NullLiteralExpression)||result.IsKind(SyntaxKind.FalseLiteralExpression)))
        {
            yield return ("MissingRow_"+(result.IsKind(SyntaxKind.NullLiteralExpression)?"ReturnsNull":"ReturnsFalse"),arrange+Act(t,args)+
                ProviderQuery.AssertTrue(profile,result.IsKind(SyntaxKind.NullLiteralExpression)?"actual is null":"!actual"));
            yield break;
        }
    }
    static IEnumerable<INamedTypeSymbol> BaseTypeChain(this INamedTypeSymbol type)
    {
        for(var current=type;current!=null;current=current.BaseType)yield return current;
    }
}
