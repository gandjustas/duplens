using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

public class UnitFiltersTests
{
    [Test]
    [Arguments("Foo.Tests", true)]
    [Arguments("Foo.Test", true)]
    [Arguments("Foo.UnitTests", true)]
    [Arguments("Foo.IntegrationTests", true)]
    [Arguments("foo-backend.E2ETests", true)]
    [Arguments("Foo.E2ETest", true)]
    [Arguments("Tests.Foo", true)]
    [Arguments("Foo.Tests.Bar", true)]
    [Arguments("Foo", false)]
    [Arguments("Foo.Contest", false)]
    [Arguments("Foo.Latest", false)]
    [Arguments("Foo.Testing", true)]
    [Arguments("foo-fair.Testing", true)]
    [Arguments("Testing.Foo", true)]
    [Arguments("Foo.Testing.Helpers", true)]
    [Arguments("Foo.TestingTools", false)]
    [Arguments("Foo.Tests(net11.0)", true)]
    [Arguments("Foo.UnitTests(net10.0)", true)]
    [Arguments("Foo.Contest(net11.0)", false)]
    public async Task IsTestProjectName_MatchesWholeSegments(string name, bool expected) =>
        await Assert.That(UnitFilters.IsTestProjectName(name)).IsEqualTo(expected);

    private static IMethodSymbol Method(string source, string name) => TestCompilation.Symbol(source, name);

    [Test]
    public async Task IsGeneratedCode_DetectsCompilerGenerated_AndContainingType()
    {
        const string src = """
            class C
            {
                [System.Runtime.CompilerServices.CompilerGenerated]
                public void Gen() { }
                public void Plain() { }
            }
            [System.Runtime.CompilerServices.CompilerGenerated]
            class G { public void M() { } }
            """;
        await Assert.That(UnitFilters.IsGeneratedCode(Method(src, "Gen"))).IsTrue();
        await Assert.That(UnitFilters.IsGeneratedCode(Method(src, "Plain"))).IsFalse();
        await Assert.That(UnitFilters.IsGeneratedCode(Method(src, "M"))).IsTrue();
    }

    private const string EfSource = """
        namespace Microsoft.EntityFrameworkCore.Migrations
        {
            public sealed class MigrationAttribute : System.Attribute { public MigrationAttribute(string id) { } }
            public class Migration { }
            public class MigrationBuilder { }
        }
        namespace Microsoft.EntityFrameworkCore.Infrastructure
        {
            public sealed class DbContextAttribute : System.Attribute { public DbContextAttribute(System.Type contextType) { } }
            public class ModelSnapshot { }
        }
        namespace App
        {
            [Microsoft.EntityFrameworkCore.Migrations.Migration("20250101_Init")]
            public class MyMigration : Microsoft.EntityFrameworkCore.Migrations.Migration
            {
                public void Up(MigrationBuilder mb) { int x = 1; System.Console.WriteLine(x); }
            }
            public class MySnapshot : Microsoft.EntityFrameworkCore.Infrastructure.ModelSnapshot
            {
                public void BuildModel() { int x = 1; System.Console.WriteLine(x); }
            }
            public class Normal
            {
                public void Work() { int x = 1; System.Console.WriteLine(x); }
            }
            public class Migration { }
            public class FakeSub : Migration { public void Work2() { int x = 1; System.Console.WriteLine(x); } }
        }
        """;

    [Test]
    public async Task IsEfScaffold_DetectsMigrationByAttribute() =>
        await Assert.That(UnitFilters.IsEfScaffold(Method(EfSource, "Up").ContainingType)).IsTrue();

    [Test]
    public async Task IsEfScaffold_DetectsSnapshotByBaseType() =>
        await Assert.That(UnitFilters.IsEfScaffold(Method(EfSource, "BuildModel").ContainingType)).IsTrue();

    [Test]
    public async Task IsEfScaffold_IgnoresNormalAndNonEfMigrationName()
    {
        await Assert.That(UnitFilters.IsEfScaffold(Method(EfSource, "Work").ContainingType)).IsFalse();
        await Assert.That(UnitFilters.IsEfScaffold(Method(EfSource, "Work2").ContainingType)).IsFalse();
    }
}
