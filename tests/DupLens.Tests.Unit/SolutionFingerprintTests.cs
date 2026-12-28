using DupLens.Core;
using DupLens.Storage;

namespace DupLens.Tests.Unit;

/// <summary>What the whole-solution cache key must tell apart.</summary>
public sealed class SolutionFingerprintTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-fp-" + Guid.NewGuid().ToString("N"));

    public SolutionFingerprintTests()
    {
        Directory.CreateDirectory(_dir);
        Write("A.slnx", "<Solution />");
        Write("Code.cs", "class C;");
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_dir, name), text);

    private static string Of(string path, params string[] analyzed) => SolutionFingerprinter.Compute(new ScanOptions(path), "v", analyzed);

    [Test]
    public async Task SolutionsOfOneFolder_Differ()
    {
        Write("B.slnx", "<Solution />");
        await Assert.That(Of(Path.Combine(_dir, "A.slnx"))).IsNotEqualTo(Of(Path.Combine(_dir, "B.slnx")));
    }

    [Test]
    public async Task FolderAndItsOnlySolution_AreTheSameTarget() =>
        await Assert.That(Of(_dir)).IsEqualTo(Of(Path.Combine(_dir, "A.slnx")));

    /// <summary>Cached methods carry absolute paths, so an index copied with its folder describes the old place.</summary>
    [Test]
    public async Task CopiedFolder_IsAnotherTarget()
    {
        string copy = Path.Combine(_dir, "copy");
        Directory.CreateDirectory(copy);
        string before = Of(Path.Combine(_dir, "A.slnx"));
        File.Copy(Path.Combine(_dir, "A.slnx"), Path.Combine(copy, "A.slnx"));
        File.Copy(Path.Combine(_dir, "Code.cs"), Path.Combine(copy, "Code.cs"));
        await Assert.That(Of(Path.Combine(copy, "A.slnx"))).IsNotEqualTo(before);
    }

    [Test]
    public async Task AnalyzedFilesOutsideTheFolder_AreCovered()
    {
        string outside = Path.Combine(Path.GetTempPath(), "duplens-fp-" + Guid.NewGuid().ToString("N") + ".cs");
        try
        {
            await File.WriteAllTextAsync(outside, "class A;");
            string before = Of(_dir, outside, Path.Combine(_dir, "Code.cs"));
            await File.WriteAllTextAsync(outside, "class B;");
            await Assert.That(Of(_dir, outside, Path.Combine(_dir, "Code.cs"))).IsNotEqualTo(before);
        }
        finally { File.Delete(outside); }
    }

    /// <summary>A solution may lie apart from its projects: build/App.slnx, src/Lib, src/App.</summary>
    [Test]
    [Arguments("src/Lib/New.cs")]
    [Arguments("Directory.Build.props")]
    [Arguments("src/Lib/Lib.csproj")]
    public async Task ProjectsBesideTheSolutionFolder_AreCovered(string changed)
    {
        foreach (string folder in new[] { "build", "src/App", "src/Lib" }) Directory.CreateDirectory(Path.Combine(_dir, folder));
        Write("build/App.slnx", """<Solution><Project Path="../src/App/App.csproj" /></Solution>""");
        Write("src/App/App.csproj", """<Project><ItemGroup><ProjectReference Include="..\Lib\Lib.csproj" /></ItemGroup></Project>""");
        Write("src/Lib/Lib.csproj", "<Project />");
        string before = Of(Path.Combine(_dir, "build/App.slnx"));
        Write(changed, "<Project><PropertyGroup /></Project>");
        await Assert.That(Of(Path.Combine(_dir, "build/App.slnx"))).IsNotEqualTo(before);
    }

    /// <summary>A project may take sources from a folder of nobody. Before the first file there the last scan knows nothing about it.</summary>
    [Test]
    [Arguments("App.csproj", "<Compile Include='../Shared/*.cs' Link='Shared/%(Filename).cs' />", "Shared/New.cs")]
    [Arguments("App.csproj", "<Compile Include='..\\Shared\\**\\*.cs' />", "Shared/Deep/New.cs")]
    [Arguments("App.csproj", "<Compile Include='../Shared/**' />", "Shared/Deep/New.cs")]
    [Arguments("App.csproj", "<Compile Include='A.cs;../Sha*/N?w.cs' />", "Shared/New.cs")]
    [Arguments("App.csproj", "<Compile Include='$(SharedDir)*.cs' />", "Shared/New.cs")]
    [Arguments("App.csproj", "<Compile Include='@(Common)' /><Common Include='../Shared/*.cs' />", "Shared/New.cs")]
    [Arguments("App.csproj", "<Compile Include='@(Common)' /><Common Include='../Shared/**' />", "Shared/New.cs")]
    [Arguments("App.csproj", "<Compile Include='../Shared/New.cs' />", "Shared/New.cs")]
    [Arguments("App.csproj", "", "App/artifacts/New.cs")] // a folder like any other for the project that owns it
    [Arguments("Directory.Build.props", "<Compile Include='$(MSBuildThisFileDirectory)Shared/*.cs' />", "Shared/New.cs")]
    [Arguments("eng/Common.props", "<Compile Include='../Shared/*.cs' />", "Shared/New.cs")]      // relative to the project
    [Arguments("eng/Common.props", "<Compile Include='../Shared/*.cs' />", "eng/Common.props")]
    [Arguments("eng/Common.props", "<Compile Include='$(MSBuildThisFileDirectory)*.cs' />", "eng/New.cs")]
    public async Task SourcesLinkedFromElsewhere_AreCovered(string declaredIn, string items, string changed)
    {
        foreach (string folder in new[] { "App/artifacts", "eng", "Shared/Deep" }) Directory.CreateDirectory(Path.Combine(_dir, folder));
        string Project(string content) => $"<Project>{content}<PropertyGroup><SharedDir>$(MSBuildProjectDirectory)/../Shared/</SharedDir></PropertyGroup></Project>";
        Write("eng/Common.props", Project(""));
        Write("App/App.csproj", Project("<Import Project='$(Eng)Common.props' /><PropertyGroup><Eng>../eng/</Eng></PropertyGroup>"));
        Write(declaredIn == "App.csproj" ? "App/App.csproj" : declaredIn, Project($"<ItemGroup>{items}</ItemGroup>"));
        string app = Path.Combine(_dir, "App/App.csproj");
        string before = Of(app);
        await Assert.That(Of(app)).IsEqualTo(before);
        Write(changed, "<Project />");
        await Assert.That(Of(app)).IsNotEqualTo(before);
    }

    /// <summary>Imported files decide what the project compiles, wherever they are. A file of the same folder that is not imported does not.</summary>
    [Test]
    [Arguments("../eng/*.props", "eng/Links.props", true)]
    [Arguments("../eng/**/*.props", "eng/deep/Links.props", true)]
    [Arguments("../eng/*.props", "eng/deep/Links.props", false)]
    [Arguments("../eng/*.props", "eng/Links.xml", false)]
    [Arguments("$(DUPLENS_TEST_ENG)/Links.props", "eng/Links.props", true)]
    [Arguments("$(SolutionDir)../eng/Links.props", "eng/Links.props", true)]
    public async Task LinksOfImportedFiles_AreCovered(string import, string declaredIn, bool imported)
    {
        foreach (string folder in new[] { "App", "eng/deep", "Shared" }) Directory.CreateDirectory(Path.Combine(_dir, folder));
        string variable = "DUPLENS_TEST_" + Guid.NewGuid().ToString("N"); // tests run in parallel
        Environment.SetEnvironmentVariable(variable, Path.Combine(_dir, "eng"));
        import = import.Replace("DUPLENS_TEST_ENG", variable, StringComparison.Ordinal);
        Write("App/App.slnx", "<Solution><Project Path='App.csproj' /></Solution>");
        Write("App/App.csproj", $"<Project><Import Project='{import}' /></Project>");
        Write(declaredIn, "<Project><ItemGroup><Compile Include='../Shared/*.cs' /></ItemGroup></Project>");
        string app = Path.Combine(_dir, "App/App.slnx"), before = Of(app);
        Write("Shared/New.cs", "class New;");
        await Assert.That(Of(app) != before).IsEqualTo(imported);
    }

    /// <summary>No file changes here, but MSBuild compiles other files, other references or another branch of #if.</summary>
    [Test]
    [Arguments("<Import Project='Links.props' Condition=\"'$(VAR)' == 'yes'\" />", true)]
    [Arguments("<ItemGroup Condition=\"'$(VAR)' == 'yes'\"><Compile Include='../Shared/*.cs' /></ItemGroup>", true)]
    [Arguments("<ItemGroup><Compile Remove='A.cs' Condition=\"'$(VAR.ToLower())' == 'yes'\" /></ItemGroup>", true)]
    [Arguments("<ItemGroup><ProjectReference Include='B.csproj' Condition=\"$(VAR.StartsWith('y'))\" /></ItemGroup>", true)]
    [Arguments("<PropertyGroup><DefineConstants>$(DefineConstants);$(var)</DefineConstants></PropertyGroup>", true)] // names ignore case
    [Arguments("<PropertyGroup><Shared>$([System.Environment]::GetEnvironmentVariable('VAR'))</Shared></PropertyGroup>", true)]
    [Arguments("<PropertyGroup><Shared Condition='$([System.Environment]::GetEnvironmentVariable(&quot;VAR&quot;)) == 1' /></PropertyGroup>", true)]
    [Arguments("<PropertyGroup><Shared>VAR</Shared></PropertyGroup>", false)]
    [Arguments("<Import Project='Links.props' Condition=\"'$(VAR)' == 'yes'\" />", true, "MSBuild_DUPLENS_TEST_")]
    public async Task EnvironmentOfConditions_IsCovered(string content, bool used, string prefix = "DUPLENS_TEST_")
    {
        string variable = prefix + Guid.NewGuid().ToString("N"); // tests run in parallel
        Write("Links.props", "<Project />");
        Write("App.csproj", $"<Project>{content.Replace("VAR", variable, StringComparison.Ordinal).Replace("var", variable.ToLowerInvariant(), StringComparison.Ordinal)}</Project>");
        string app = Path.Combine(_dir, "App.csproj");
        var keys = new List<string>();
        foreach (string? value in new[] { null, "no", "yes", "no" })
        {
            Environment.SetEnvironmentVariable(variable, value);
            keys.Add(Of(app));
        }
        await Assert.That(keys.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(used ? 3 : 1);
        await Assert.That(keys[3]).IsEqualTo(keys[1]);
    }

    /// <summary>The SDK reads these itself, so no project has to mention them.</summary>
    [Test]
    [NotInParallel]
    public async Task ConfigurationFromEnvironment_IsCovered()
    {
        Write("App.csproj", "<Project />");
        string app = Path.Combine(_dir, "App.csproj"), before = Of(app);
        string? old = Environment.GetEnvironmentVariable("Configuration");
        try
        {
            Environment.SetEnvironmentVariable("Configuration", "Other");
            await Assert.That(Of(app)).IsNotEqualTo(before);
        }
        finally { Environment.SetEnvironmentVariable("Configuration", old); }
    }

    /// <summary>The file itself is neither compiled nor imported, only its presence counts.</summary>
    [Test]
    [Arguments("<Import Project='Links.props' Condition=\"Exists('../marker.txt')\" />")]
    [Arguments("<PropertyGroup Condition=\"!Exists('$(Up)\\marker.txt')\"><Up>..</Up></PropertyGroup>")]
    [Arguments("<Import Project='Links.props' Condition=\"Exists(../marker.txt)\" />")]
    [Arguments("<Import Project='Links.props' Condition=\"exists ( $(Up)/marker.txt ) and '$(A)' == ''\" /><PropertyGroup><Up>..</Up></PropertyGroup>")]
    [Arguments("<PropertyGroup><Has>$([System.IO.File]::Exists('$(MSBuildProjectDirectory)/../marker.txt'))</Has></PropertyGroup>")]
    [Arguments("<PropertyGroup><Text Condition=\"Exists('../marker.txt')\">$([System.IO.File]::ReadAllText(`../marker.txt`))</Text></PropertyGroup>")]
    public async Task ExistenceInConditions_IsCovered(string content)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "App"));
        Write("App/App.csproj", $"<Project>{content}</Project>");
        string app = Path.Combine(_dir, "App/App.csproj"), before = Of(app);
        Write("marker.txt", "");
        string present = Of(app);
        await Assert.That(present).IsNotEqualTo(before);
        if (!content.Contains("ReadAllText", StringComparison.Ordinal)) return;
        Write("marker.txt", "changed");
        await Assert.That(Of(app)).IsNotEqualTo(present);
    }

    /// <summary>What the text does not tell must be admitted, or the cache would answer for a project it does not know.</summary>
    [Test]
    [Arguments("<Import Project='$(Unknown)/Links.props' />", true)]
    [Arguments("<Import Project='$([System.IO.Path]::GetFullPath(../eng))/Links.props' />", true)]
    [Arguments("<Import Project='$([MSBuild]::GetPathOfFileAbove(Links.props))' />", true)]
    [Arguments("<PropertyGroup><CustomAfterMicrosoftCommonTargets>$(Unknown)/Links.targets</CustomAfterMicrosoftCommonTargets></PropertyGroup>", true)]
    [Arguments("<ItemGroup><Compile Include='$(Unknown)/*.cs' /></ItemGroup>", true)]
    [Arguments("<ItemGroup><Compile Include='$(Unknown)' /></ItemGroup>", true)]
    [Arguments("<ItemGroup><Compile Include='$(Empty)/**/*.cs' /></ItemGroup><PropertyGroup><Empty /></PropertyGroup>", true)]
    [Arguments("<ItemGroup><Compile Include='$(IntermediateOutputPath)Known.cs' /></ItemGroup>", false)]        // seen by the first scan
    [Arguments("<Import Project='$(MSBuildToolsPath)\\Microsoft.CSharp.targets' />", false)]                    // comes with the SDK
    [Arguments("<Import Project='$(MSBuildExtensionsPath32)\\Microsoft\\v$(VisualStudioVersion)\\A.targets' />", false)]
    [Arguments("<PropertyGroup><Excluded>$(BaseIntermediateOutputPath)**\\*.props;$(BaseIntermediateOutputPath)**\\*.targets</Excluded></PropertyGroup>", false)]
    [Arguments("<PropertyGroup Condition=\"Exists('$(Unknown)/marker.txt')\" />", true)]
    [Arguments("<PropertyGroup Condition=\"Exists('$(VSToolsPath)/A.targets')\" />", false)]
    [Arguments("<PropertyGroup Condition=\"Exists($(Empty.Trim()))\"><Empty /></PropertyGroup>", true)]
    [Arguments("<PropertyGroup Condition=\"Exists($([System.IO.Path]::Combine('a', 'b')))\" />", true)]
    [Arguments("<PropertyGroup Condition=\"Exists('') or Exists(marker) or Exists('marker')\" />", false)]
    [Arguments("<PropertyGroup><Suffix>A</Suffix><Flag>$([System.Environment]::GetEnvironmentVariable('DUPLENS_$(Suffix)'))</Flag></PropertyGroup>", true)]
    [Arguments("<PropertyGroup><Flag>$([System.Environment]::GetEnvironmentVariable($(Name)))</Flag><Name>A</Name></PropertyGroup>", true)]
    [Arguments("<PropertyGroup><Flag>$([System.Environment]::GetEnvironmentVariable('ProgramFiles(x86)'))</Flag></PropertyGroup>", false)]
    [Arguments("<PropertyGroup><Flag>$([System.Environment]::ExpandEnvironmentVariables('%DUPLENS_A%'))</Flag></PropertyGroup>", true)]
    [Arguments("<PropertyGroup><Text>$([System.IO.File]::ReadAllText('$(Unknown)'))</Text></PropertyGroup>", true)]
    [Arguments("<PropertyGroup><Text>$([System.IO.Directory]::GetFiles('.', '*.txt').Length)</Text></PropertyGroup>", true)]
    [Arguments("<Target Name='T'><PropertyGroup><Text>$([System.IO.File]::ReadAllText('$(Unknown)'))</Text></PropertyGroup></Target>", false)]
    [Arguments("<PropertyGroup Condition=\"Exists('$(Tools)A.dll')\"><Tools>$(NetCoreRoot)sdk/$(NETCoreSdkVersion)/</Tools></PropertyGroup>", false)]
    [Arguments("<Target Name='T' Condition=\"Exists('$(Unknown)/marker.txt')\" />", false)] // runs after the sources are known
    [Arguments("<Import Project='$(NuGetPackageRoot)a/1.0.0/build/A.targets' />", false)]                       // a version never changes
    [Arguments("<Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))\" />", false)] // all of them are read
    public async Task WhatTheTextDoesNotTell_IsAdmitted(string content, bool uncertain)
    {
        Write("App.csproj", $"<Project>{content}</Project>");
        SolutionFingerprinter.Compute(new ScanOptions(Path.Combine(_dir, "App.csproj")), "v", SavedScan.None, null, out string? reason);
        await Assert.That(reason is not null).IsEqualTo(uncertain);
    }

    /// <summary>XML has more than one way to write the same reference.</summary>
    [Test]
    [Arguments("App.slnx", "<Solution><Project Path='../src/Lib/Lib.csproj' /></Solution>")]
    [Arguments("App.slnx", "<Solution><Project Path = \"../src/Lib/L&#105;b.csproj\" /></Solution>")]
    [Arguments("App.csproj", "<Project xmlns='http://schemas.microsoft.com/developer/msbuild/2003'><ItemGroup><ProjectReference Include='Other.csproj;..\\src\\Lib\\Lib.csproj' /></ItemGroup></Project>")]
    [Arguments("App.sln", "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Lib\", \"..\\src\\Lib\\Lib.csproj\", \"{A}\"\nEndProject")]
    public async Task ReferencesInAnyNotation_AreCovered(string name, string text)
    {
        foreach (string folder in new[] { "build", "src/Lib" }) Directory.CreateDirectory(Path.Combine(_dir, folder));
        Write("build/" + name, text);
        Write("src/Lib/Lib.csproj", "<Project />");
        string before = Of(Path.Combine(_dir, "build", name));
        Write("src/Lib/New.cs", "class New;");
        await Assert.That(Of(Path.Combine(_dir, "build", name))).IsNotEqualTo(before);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
