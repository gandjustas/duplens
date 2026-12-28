using DupLens.Core;

namespace DupLens.Tests.Unit;

public sealed class GlobTests
{
    /// <summary>"**/" stands for whole folders: a name that only ends like the pattern is ordinary source code.</summary>
    [Test]
    [Arguments("src/bin/File.cs", true)]
    [Arguments("bin/File.cs", true)]
    [Arguments(@"src\obj\Debug\File.cs", true)]
    [Arguments("../Lib/packages/X.cs", true)]
    [Arguments("src/Form.Designer.cs", true)]
    [Arguments("Form.g.cs", true)]
    [Arguments("src/robin/Bar.cs", false)]
    [Arguments("myobj/Foo.cs", false)]
    [Arguments("src/mypackages/X.cs", false)]
    public async Task DefaultExcludes_MatchWholeFolders(string path, bool excluded) =>
        await Assert.That(Glob.IsMatchAny(path, Glob.DefaultExcludes)).IsEqualTo(excluded);

    [Test]
    [Arguments("src/Invoicing.cs", "**/Invoicing.cs", true)]
    [Arguments("Invoicing.cs", "**/Invoicing.cs", true)]
    [Arguments("src/OldInvoicing.cs", "**/Invoicing.cs", false)]
    [Arguments("src/a/b/X.cs", "src/**/X.cs", true)]
    [Arguments("src/X.cs", "src/**/X.cs", true)]
    [Arguments("src/a/b/X.cs", "src/**", true)]
    [Arguments("src/a/X.cs", "src/*.cs", false)]
    [Arguments("App.Core", "*.Core", true)]
    [Arguments("src/a1.cs", "src/a?.cs", true)]
    [Arguments("src/Generated.Api/X.cs", "**/Generated**/*.cs", true)]
    public async Task Patterns(string path, string pattern, bool expected) =>
        await Assert.That(Glob.IsMatch(path, pattern)).IsEqualTo(expected);
}
