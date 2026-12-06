using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;

namespace UTestGen.Engine;

// Test the provider's real SQL translation against a recording connection.
internal static class BulkCommandTests
{
    internal static IEnumerable<(string Scenario,string Body)> Read(Target t,IMethodSymbol? ctor,Profile profile)
    {
        if(profile.Mock!="Moq" || ctor?.Parameters is not [{Type:INamedTypeSymbol db}] || !ProviderQuery.IsContext(db) ||
           db.GetMembers("OnConfiguring").Length!=0 ||
           t.Model.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions")==null ||
           t.Syntax is not MethodDeclarationSyntax {Body.Statements:[LocalDeclarationStatementSyntax {Declaration.Variables:[var result]},ReturnStatementSyntax ret]} ||
           ret.Expression is not BinaryExpressionSyntax comparison || !comparison.IsKind(SyntaxKind.GreaterThanExpression) ||
           comparison.Left is not IdentifierNameSyntax count || count.Identifier.ValueText!=result.Identifier.ValueText ||
           t.Model.GetConstantValue(comparison.Right).Value is not 0 ||
           result.Initializer?.Value is not AwaitExpressionSyntax {Expression:InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax op} command} ||
           t.Model.GetSymbolInfo(command).Symbol is not IMethodSymbol operation || operation.ContainingNamespace.ToDisplayString()!="Microsoft.EntityFrameworkCore" ||
           operation.Name is not ("ExecuteUpdateAsync" or "ExecuteDeleteAsync") ||
           op.Expression is not InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax filter,ArgumentList.Arguments:[var predicate]} where ||
           (t.Model.GetSymbolInfo(where).Symbol as IMethodSymbol)?.ContainingType.ToDisplayString()!="System.Linq.Queryable" || filter.Name.Identifier.ValueText!="Where" ||
           t.Model.GetSymbolInfo(filter.Expression).Symbol is not IPropertySymbol {Type:INamedTypeSymbol {TypeArguments:[INamedTypeSymbol entity]} set} ||
           set.OriginalDefinition.ToDisplayString()!="Microsoft.EntityFrameworkCore.DbSet<TEntity>" ||
           predicate.Expression is not SimpleLambdaExpressionSyntax {Body:BinaryExpressionSyntax equal} || !equal.IsKind(SyntaxKind.EqualsExpression) ||
           t.Model.GetSymbolInfo(equal.Left).Symbol is not IPropertySymbol key || t.Model.GetSymbolInfo(equal.Right).Symbol is not IParameterSymbol keyInput ||
           command.ArgumentList.Arguments.LastOrDefault()?.Expression is not {} tokenExpr ||
           t.Model.GetSymbolInfo(tokenExpr).Symbol is not IParameterSymbol token || token.Type.ToDisplayString()!="System.Threading.CancellationToken")yield break;
        if(!db.InstanceConstructors.Any(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters is [{Type:INamedTypeSymbol {Name:"DbContextOptions"}}]))yield break;
        bool update=operation.Name=="ExecuteUpdateAsync";
        var columns=new List<(IPropertySymbol Column,IParameterSymbol Input)>();
        if(update)
        {
            if(command.ArgumentList.Arguments[0].Expression is not SimpleLambdaExpressionSyntax {Body:ExpressionSyntax body})yield break;
            while(body is InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax member,ArgumentList.Arguments:[var selector,var value]} setter)
            {
                if((t.Model.GetSymbolInfo(setter).Symbol as IMethodSymbol)?.Name!="SetProperty" ||
                   selector.Expression is not SimpleLambdaExpressionSyntax {Body:MemberAccessExpressionSyntax property} ||
                   t.Model.GetSymbolInfo(property).Symbol is not IPropertySymbol column || t.Model.GetSymbolInfo(value.Expression).Symbol is not IParameterSymbol input)yield break;
                columns.Add((column,input));
                body=member.Expression;
            }
            if(body is not IdentifierNameSyntax || columns.Count==0)yield break;
        }
        if(t.Method.Parameters.Any(p=>!SymbolEqualityComparer.Default.Equals(p,token) && p.Type.SpecialType is not
            (SpecialType.System_Int32 or SpecialType.System_String or SpecialType.System_Decimal)))yield break;
        string Input(IParameterSymbol p)=>p.Type.SpecialType switch {
            SpecialType.System_Int32=>Literal(37+p.Ordinal),SpecialType.System_String=>Literal("value "+p.Name),
            SpecialType.System_Decimal=>(19.95m+p.Ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture)+"m",_=>"cancellation.Token"};
        string call="sut."+Id(t.Method.Name)+"("+string.Join(", ",t.Method.Parameters.Select(Input))+")";
        foreach(bool matched in new[]{true,false})
        {
            var checks=new List<string>{ProviderQuery.AssertTrue(profile,"sql.Contains(\"[\" + table.Name.Replace(\"]\", \"]]\") + \"]\", StringComparison.Ordinal)"),Generator.PropertyEqual(profile,matched?"true":"false","actual"),
                ProviderQuery.AssertTrue(profile,"sql.Contains("+Literal(update?"UPDATE":"DELETE")+", StringComparison.OrdinalIgnoreCase)")};
            foreach(var (column,input) in columns.Append((key,keyInput)))
            {
                bool whereColumn=SymbolEqualityComparer.Default.Equals(column,key) && SymbolEqualityComparer.Default.Equals(input,keyInput);
                string prefix=whereColumn?@"WHERE\s+\[\w+\]\.":"";
                string columnName="entity.FindProperty("+Literal(column.Name)+")!.GetColumnName(table)!";
                string match="global::System.Text.RegularExpressions.Regex.Match(sql, "+Literal(prefix+@"\[")+" + global::System.Text.RegularExpressions.Regex.Escape("+columnName+") + "+Literal(@"\]\s*=\s*(@\w+)")+", global::System.Text.RegularExpressions.RegexOptions.IgnoreCase)";
                string variable="binding"+checks.Count;
                checks.Add("var "+variable+" = "+match+";");
                checks.Add(ProviderQuery.AssertTrue(profile,variable+".Success"));
                checks.Add(Generator.PropertyEqual(profile,"(object)"+Input(input),"values["+variable+".Groups[1].Value]"));
            }
            string body="// Arrange\nusing var cancellation = new global::System.Threading.CancellationTokenSource();\n"+
                "using var parameters = new global::Microsoft.Data.SqlClient.SqlCommand();\nvar values = new global::System.Collections.Generic.Dictionary<string, object?>();\nstring sql = string.Empty;\n"+
                "var connection = new global::Moq.Mock<global::System.Data.Common.DbConnection>();\nconnection.SetupGet(c => c.State).Returns(global::System.Data.ConnectionState.Open);\n"+
                "var command = new global::Moq.Mock<global::System.Data.Common.DbCommand>();\ncommand.SetupAllProperties();\n"+
                "command.Protected().SetupGet<global::System.Data.Common.DbParameterCollection>(\"DbParameterCollection\").Returns(parameters.Parameters);\n"+
                "command.Protected().Setup<global::System.Data.Common.DbParameter>(\"CreateDbParameter\").Returns(() => new global::Microsoft.Data.SqlClient.SqlParameter());\n"+
                "command.Setup(c => c.ExecuteNonQueryAsync(cancellation.Token)).Returns(() => { sql = command.Object.CommandText; foreach (global::System.Data.Common.DbParameter parameter in parameters.Parameters) values[parameter.ParameterName] = parameter.Value; return Task.FromResult("+(matched?"1":"0")+"); });\n"+
                "connection.Protected().Setup<global::System.Data.Common.DbCommand>(\"CreateDbCommand\").Returns(command.Object);\n"+
                "await using var db = new "+TypeName(db)+"(new global::Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<"+TypeName(db)+">().UseSqlServer(connection.Object).Options);\n"+
                "var entity = db.Model.FindEntityType(typeof("+TypeName(entity)+"))!;\nvar table = global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());\n"+
                "var sut = new "+TypeName(t.Method.ContainingType)+"(db);\n\n// Act\nvar actual = await "+call+";\n\n// Assert\n"+string.Join("\n",checks);
            yield return(matched?"MatchingRow_ReturnsTrue":"MissingRow_ReturnsFalse",body);
        }
    }
}
