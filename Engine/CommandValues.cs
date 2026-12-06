using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

// Compute fixture-specific command field expectations during generation. Unknown expressions
// leave the existing single-property verification available.
internal sealed class CommandValues(Target target,BlockSyntax body, Dictionary<string,object?> inputs)
{
    sealed record EnumValue(IFieldSymbol Field);
    public string Code(ExpressionSyntax expression)
    {
        var value=Evaluate(expression,0);
        return value switch {
            EnumValue e=>TypeName(e.Field.ContainingType)+"."+Id(e.Field.Name),
            Guid id=>"new global::System.Guid("+Literal(id.ToString("D"))+")",
            _=>Literal(value)};
    }
    object? Evaluate(ExpressionSyntax expression,int depth)
    {
        if(depth>16)throw new Review("Command expression is too deeply nested.");
        var constant=target.Model.GetConstantValue(expression);
        if(target.Model.GetSymbolInfo(expression).Symbol is IFieldSymbol {ContainingType.TypeKind:TypeKind.Enum} field)return new EnumValue(field);
        if(constant.HasValue)return constant.Value;
        if(inputs.TryGetValue(expression.ToString(),out var direct))return direct;
        object? Read(ExpressionSyntax sub)=>Evaluate(sub,depth+1);
        switch(expression)
        {
            case IdentifierNameSyntax name:
                var local=body.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(d=>d.Declaration.Variables)
                    .FirstOrDefault(v=>v.Identifier.ValueText==name.Identifier.ValueText && v.SpanStart<name.SpanStart);
                if(local?.Initializer!=null)return Read(local.Initializer.Value);
                break;
            case BinaryExpressionSyntax binary:
                var left=Read(binary.Left);
                switch(binary.OperatorToken.Text)
                {
                    case "??": return left??Read(binary.Right);
                    case "==": return Equals(left,Read(binary.Right));
                    case "+" when left is string s && Read(binary.Right) is string right:return s+right;
                }
                break;
            case ConditionalExpressionSyntax conditional when Read(conditional.Condition) is bool yes:
                return Read(yes?conditional.WhenTrue:conditional.WhenFalse);
            case ConditionalAccessExpressionSyntax access when access.WhenNotNull is InvocationExpressionSyntax {Expression:MemberBindingExpressionSyntax {Name.Identifier.ValueText:"Trim"}}:
                return ((string?)Read(access.Expression))?.Trim();
            case InvocationExpressionSyntax call when target.Model.GetSymbolInfo(call).Symbol is IMethodSymbol method:
                if(method.ContainingType.SpecialType==SpecialType.System_String && method.Name=="IsNullOrWhiteSpace")
                    return string.IsNullOrWhiteSpace((string?)Read(call.ArgumentList.Arguments.Single().Expression));
                if(call.Expression is MemberAccessExpressionSyntax member)
                {
                    var instance=Read(member.Expression);
                    if(instance is string text && method.Parameters.IsEmpty)return method.Name switch {
                        "Trim"=>text.Trim(),"ToLowerInvariant"=>text.ToLowerInvariant(),"ToUpperInvariant"=>text.ToUpperInvariant(),_=>throw new Review("Unknown string transformation.")};
                    if(instance is Guid id && method.Name=="ToString" && call.ArgumentList.Arguments is [var format] && Read(format.Expression) is string spec)
                        return id.ToString(spec);
                }
                break;
        }
        throw new Review("Supply an expected command value for "+expression+".");
    }
}
