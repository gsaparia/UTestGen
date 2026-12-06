using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UTestGen.Engine;

internal static class SharedArrange
{
    // Move only identical local declarations through construction of the SUT.
    // Mock expectations, test inputs and disposable lifetimes stay in the individual test.
    public static SyntaxNode Extract(SyntaxNode root)
    {
        var cls=root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if(cls==null)return root;
        var original=cls;
        cls=ExtractDatabase(cls);
        var methods=cls.Members.OfType<MethodDeclarationSyntax>();
        var groups=new Dictionary<string,List<(MethodDeclarationSyntax Method,LocalDeclarationStatementSyntax[] Prefix)>>();
        foreach(var method in methods)
        {
            if(method.Body==null || method.AttributeLists.Count==0)continue;
            var locals=new List<LocalDeclarationStatementSyntax>();
            foreach(var statement in method.Body.Statements)
            {
                if(statement is not LocalDeclarationStatementSyntax {Declaration.Variables:[var v]} local ||
                   local.UsingKeyword.RawKind!=0 || v.Initializer?.Value is not ObjectCreationExpressionSyntax)break;
                // A constructor argument that controls the scenario must stay visible beside the assertion.
                if(v.Initializer.Value.DescendantNodes().OfType<LiteralExpressionSyntax>().Any(l=>!l.IsKind(SyntaxKind.NullLiteralExpression)))break;
                locals.Add(local);
                if(v.Identifier.ValueText is not ("sut" or "systemUnderTest"))continue;
                if(locals.Count<2 && !v.Initializer.Value.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Any())break;
                var key=string.Join("\n",locals.Select(s=>s.WithoutTrivia().NormalizeWhitespace().ToFullString()));
                if(!groups.TryGetValue(key,out var list))groups[key]=list=[];
                list.Add((method,locals.ToArray()));
                break;
            }
        }
        var changes=new Dictionary<MethodDeclarationSyntax,MethodDeclarationSyntax>();
        var helpers=new List<MemberDeclarationSyntax>();
        var used=cls.Members.OfType<MethodDeclarationSyntax>().Select(m=>m.Identifier.ValueText).ToHashSet();
        foreach(var instances in groups.Values.Where(v=>v.Count>=2))
        {
            var prefix=instances[0].Prefix;
            var names=prefix.Select(l=>l.Declaration.Variables[0].Identifier.Text).ToArray();
            var types=prefix.Select(l=>l.Declaration.Type.IsVar ? ((ObjectCreationExpressionSyntax)l.Declaration.Variables[0].Initializer!.Value).Type.ToString() : l.Declaration.Type.ToString());
            static string TypeLabel(TypeSyntax type) => type switch
            {
                QualifiedNameSyntax q => TypeLabel(q.Right),
                AliasQualifiedNameSyntax a => TypeLabel(a.Name),
                GenericNameSyntax g when g.Identifier.ValueText=="Mock" => TypeLabel(g.TypeArgumentList.Arguments[0]),
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                _ => "Dependency"
            };
            var subject = (ObjectCreationExpressionSyntax)prefix[^1].Declaration.Variables[0].Initializer!.Value;
            var dependencies = prefix.SkipLast(1).Select(local =>
            {
                var creation = (ObjectCreationExpressionSyntax)local.Declaration.Variables[0].Initializer!.Value;
                string label = TypeLabel(creation.Type);
                if (creation.Type is GenericNameSyntax { Identifier.ValueText: "Mock" } && label.StartsWith("I") && label.Length > 1 && char.IsUpper(label[1]))
                    label = label[1..];
                return (creation.ToString().Contains("MockBehavior.Strict", StringComparison.Ordinal) ? "Strict" : "") + label;
            });
            string preferred = "Create" + TypeLabel(subject.Type) + "With" + string.Join("And", dependencies);
            if (used.Contains(preferred))
                preferred += "For" + instances[0].Method.Identifier.ValueText;
            if(prefix.Length==1)
            {
                var name=ReadableCode.Available("Create"+TypeLabel(subject.Type)+"WithDependencies",used);
                helpers.Add(SyntaxFactory.ParseMemberDeclaration("private "+subject.Type+" "+name+"() => "+subject+";")!);
                foreach(var (method,statements) in instances)
                    changes[method]=method.ReplaceNode(statements[0].Declaration.Variables[0].Initializer!.Value,SyntaxFactory.ParseExpression(name+"()"));
                continue;
            }
            var helper = ReadableCode.Available(preferred, used);
            var signature=string.Join(", ",types.Zip(names,(type,name)=>type+" "+name));
            var tuple="("+string.Join(", ",names)+")";
            helpers.Add(SyntaxFactory.ParseMemberDeclaration("private ("+signature+") "+helper+"() {\n"+string.Join("\n",prefix.Select(l=>l.WithoutTrivia().ToFullString()))+"\nreturn "+tuple+";\n}")!);
            foreach(var (method,statements) in instances)
            {
                var call=SyntaxFactory.ParseStatement("var "+tuple+" = "+helper+"();").WithTriviaFrom(statements[0]);
                var body=method.Body!.WithStatements(SyntaxFactory.List(new[]{call}.Concat(method.Body.Statements.Skip(prefix.Length))));
                changes[method]=method.WithBody(body);
            }
        }
        if(helpers.Count==0)return cls==original?root:root.ReplaceNode(original,cls);
        return root.ReplaceNode(original,cls.ReplaceNodes(changes.Keys,(old,_)=>changes[old]).AddMembers(helpers.ToArray()));
    }

    static ClassDeclarationSyntax ExtractDatabase(ClassDeclarationSyntax cls)
    {
        var candidates=cls.Members.OfType<MethodDeclarationSyntax>().Where(m=>m.Body?.Statements.Count>=3 &&
            m.Body.Statements[0] is LocalDeclarationStatementSyntax {Declaration.Variables:[{Identifier.ValueText:"options"}]} option &&
            option.ToString().Contains(".UseInMemoryDatabase(Guid.NewGuid().ToString())",StringComparison.Ordinal) &&
            m.Body.Statements[1] is LocalDeclarationStatementSyntax {Declaration.Variables:[{Identifier.ValueText:"db",Initializer.Value:ObjectCreationExpressionSyntax}],AwaitKeyword.RawKind: not 0} &&
            m.Body.Statements[2].ToString()=="await db.Database.EnsureCreatedAsync();" &&
            !m.Body.Statements.Skip(3).SelectMany(s=>s.DescendantNodesAndSelf()).OfType<IdentifierNameSyntax>().Any(id=>id.Identifier.ValueText=="options"))
            .GroupBy(m=>string.Join("\n",m.Body!.Statements.Take(3).Select(s=>s.ToString())));
        var changes=new Dictionary<MethodDeclarationSyntax,MethodDeclarationSyntax>();
        var helpers=new List<MemberDeclarationSyntax>();
        var used=cls.Members.OfType<MethodDeclarationSyntax>().Select(m=>m.Identifier.ValueText).ToHashSet();
        foreach(var group in candidates.Where(g=>g.Count()>1))
        {
            var statements=group.First().Body!.Statements;
            var decl=(LocalDeclarationStatementSyntax)statements[1];
            var create=(ObjectCreationExpressionSyntax)decl.Declaration.Variables[0].Initializer!.Value;
            var name=ReadableCode.Available("Open"+create.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Last().Identifier.ValueText+"InMemoryContextAsync",used);
            var code="private static async Task<"+create.Type+"> "+name+"() {\n"+statements[0].ToString()+"\nvar db = "+create+
                ";\ntry { "+statements[2]+" return db; } catch { await db.DisposeAsync(); throw; } }";
            helpers.Add(SyntaxFactory.ParseMemberDeclaration(code)!);
            foreach(var method in group)
            {
                var call=SyntaxFactory.ParseStatement("await using var db = await "+name+"();").WithTriviaFrom(method.Body!.Statements[0]);
                changes[method]=method.WithBody(method.Body.WithStatements(SyntaxFactory.List(new[]{call}.Concat(method.Body.Statements.Skip(3)))));
            }
        }
        return helpers.Count==0?cls:cls.ReplaceNodes(changes.Keys,(m,_)=>changes[m]).AddMembers(helpers.ToArray());
    }
}
