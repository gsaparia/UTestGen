using Microsoft.CodeAnalysis;
using static UTestGen.Engine.Fixtures;
namespace UTestGen.Engine;

internal static class ServiceFixture
{
    public static Value MakeDependency(ITypeSymbol type,Profile profile,int depth=0)
    {
        if(depth>4)throw new Review("Requires a bounded constructor fixture for "+TypeName(type)+".");
        if(type is INamedTypeSymbol options && options.OriginalDefinition.ToDisplayString()=="Microsoft.Extensions.Options.IOptions<TOptions>" &&
           options.TypeArguments is [INamedTypeSymbol settings])
            return new("global::Microsoft.Extensions.Options.Options.Create("+Make(settings).Code+")",new Instance(type));
        if(FrameworkValues.Make(type) is {} framework)return framework;
        if(Mockable(type) && type.TypeKind==TypeKind.Interface)
        {
            var name=TypeName(type);
            var expression=profile.Mock switch {"Moq"=>"new Mock<"+name+">(MockBehavior.Strict).Object",
                "NSubstitute"=>"Substitute.For<"+name+">()","FakeItEasy"=>"A.Fake<"+name+">()",_=>throw new Review("Provide a manual fake for "+name+".")};
            return new(expression,new Instance(type));
        }
        try{return Make(type);}
        catch(Review) when(type is INamedTypeSymbol {IsAbstract:false,TypeKind:TypeKind.Class} named && !Open(named))
        {
            var ctor=named.InstanceConstructors.Where(c=>c.DeclaredAccessibility==Accessibility.Public && c.Parameters.All(p=>p.RefKind==RefKind.None)).OrderBy(c=>c.Parameters.Length).FirstOrDefault();
            if(ctor==null)throw;
            var args=ctor.Parameters.Select(p=>p.HasExplicitDefaultValue ? Literal(p.ExplicitDefaultValue):MakeDependency(p.Type,profile,depth+1).Code);
            return new("new "+TypeName(type)+"("+string.Join(", ",args)+")",new Instance(type));
        }
    }
}
