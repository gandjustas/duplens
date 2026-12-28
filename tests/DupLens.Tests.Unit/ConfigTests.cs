using DupLens.Cli;
using DupLens.Core;

namespace DupLens.Tests.Unit;

public class ConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "duplens-config-" + Guid.NewGuid().ToString("N"));

    public ConfigTests() => Directory.CreateDirectory(_dir);

    private static DupLensConfig Load(string path) =>
        LayeredSettings.Build(new Dictionary<string, string?>(StringComparer.Ordinal), path, new Dictionary<string, (string, IReadOnlyList<string>)>(StringComparer.Ordinal)).Config;

    private string WriteConfig(string json)
    {
        string path = Path.Combine(_dir, Configuration.DefaultFileName);
        File.WriteAllText(path, json);
        return path;
    }

    [Test]
    public async Task Presets_ChangeGatesOnly_WeightsUnchanged()
    {
        var d = DetectionProfile.Default;
        var s = DetectionProfile.Strict;
        var l = DetectionProfile.Lenient;

        await Assert.That(s.T3TokenGate > d.T3TokenGate && d.T3TokenGate > l.T3TokenGate).IsTrue();
        await Assert.That(s.T3StructGate > d.T3StructGate && d.T3StructGate > l.T3StructGate).IsTrue();
        await Assert.That(s.SubsetContainmentGate > d.SubsetContainmentGate && d.SubsetContainmentGate > l.SubsetContainmentGate).IsTrue();
        await Assert.That(s.SubsetTokenGate > d.SubsetTokenGate && d.SubsetTokenGate > l.SubsetTokenGate).IsTrue();
        await Assert.That(s.T4CosGate > d.T4CosGate && d.T4CosGate > l.T4CosGate).IsTrue();
        await Assert.That(s.T4MinStruct > d.T4MinStruct && d.T4MinStruct > l.T4MinStruct).IsTrue();
        await Assert.That(s.CosCandidateGate > d.CosCandidateGate && d.CosCandidateGate > l.CosCandidateGate).IsTrue();

        await Assert.That(s.StructWeight).IsEqualTo(d.StructWeight);
        await Assert.That(l.StructWeight).IsEqualTo(d.StructWeight);
        await Assert.That(s.TokenWeight).IsEqualTo(d.TokenWeight);
        await Assert.That(l.ApiWeight).IsEqualTo(d.ApiWeight);
        await Assert.That(s.FanInCap).IsEqualTo(d.FanInCap);
    }

    [Test]
    public async Task ByName_CaseInsensitive_UnknownIsNull()
    {
        await Assert.That(ReferenceEquals(DetectionProfile.Default, DetectionProfile.ByName(null))).IsTrue();
        await Assert.That(ReferenceEquals(DetectionProfile.Default, DetectionProfile.ByName("default"))).IsTrue();
        await Assert.That(ReferenceEquals(DetectionProfile.Strict, DetectionProfile.ByName("STRICT"))).IsTrue();
        await Assert.That(ReferenceEquals(DetectionProfile.Lenient, DetectionProfile.ByName("Lenient"))).IsTrue();
        await Assert.That(DetectionProfile.ByName("turbo")).IsNull();
    }

    [Test]
    public async Task T3Gate_BorderlinePair_LenientAccepts_DefaultRejects()
    {
        var e = new CloneEvidence(Struct: 0.55, Token: 0.65, Containment: 0.4, ApiJaccard: 0.5, Score: 0.6);
        await Assert.That(PairVerifier.PassesT3Gate(e, DetectionProfile.Lenient)).IsTrue();
        await Assert.That(PairVerifier.PassesT3Gate(e, DetectionProfile.Default)).IsFalse();
        await Assert.That(PairVerifier.PassesT3Gate(e, DetectionProfile.Strict)).IsFalse();
    }

    [Test]
    public async Task ContainmentGate_BorderlinePair_LenientAccepts_DefaultRejects()
    {
        var e = new CloneEvidence(Struct: 0.4, Token: 0.45, Containment: 0.75, ApiJaccard: 0.5, Score: 0.5);
        await Assert.That(PairVerifier.PassesT3Gate(e, DetectionProfile.Lenient)).IsTrue();
        await Assert.That(PairVerifier.PassesT3Gate(e, DetectionProfile.Default)).IsFalse();
    }

    private static readonly string[] Base = TestUnits.Stream(100, 1);

    [Test]
    public async Task Grouper_UsesProfileGates()
    {
        var b = Base.Take(50).Concat(new[] { "zz", "yy" }).Concat(Base.Skip(50)).ToArray();
        var a = TestUnits.FromTokens("a", Base);
        var unitB = TestUnits.FromTokens("b", b);
        var ev = PairVerifier.ComputeEvidence(a, unitB);

        // Gates just above the measured evidence reject the pair on both acceptance paths;
        // gates just below accept it as GappedT3. Proves the profile reaches the grouper.
        var above = DetectionProfile.Default with
        {
            T3TokenGate = ev.Token + 0.01,
            T3StructGate = ev.Struct + 0.01,
            SubsetContainmentGate = 1.01,
            SubsetTokenGate = 1.01,
        };
        await Assert.That(DuplicateGrouper.Group([a, unitB], TestsMode.Separate, above)).IsEmpty();

        var below = DetectionProfile.Default with
        {
            T3TokenGate = ev.Token - 0.01,
            T3StructGate = ev.Struct - 0.01,
        };
        await Assert.That(DuplicateGrouper.Group([a, unitB], TestsMode.Separate, below).Single().Kind).IsEqualTo(CloneKind.GappedT3);

        // The standard gapped pair passes default and (lower gates) lenient.
        await Assert.That(DuplicateGrouper.Group([a, unitB], TestsMode.Separate, DetectionProfile.Default)).HasSingleItem();
        await Assert.That(DuplicateGrouper.Group([a, unitB], TestsMode.Separate, DetectionProfile.Lenient)).HasSingleItem();
    }

    [Test]
    public async Task Load_CamelCaseFields_AndDetectionOverrides()
    {
        string path = WriteConfig("""
        {
          "profile": "strict",
          "tests": "exclude",
          "minTokens": 50,
          "exclude": ["**/Migrations/**"],
          "format": ["json", "sarif"],
          "failOn": "new",
          "detection": { "t3TokenGate": 0.75, "fanInCap": 8 }
        }
        """);
        var config = Load(path);

        await Assert.That(config.Profile).IsEqualTo("strict");
        await Assert.That(config.Tests).IsEqualTo("exclude");
        await Assert.That(config.MinTokens).IsEqualTo(50);
        await Assert.That(config.Exclude).IsNotNull();
        await Assert.That(config.Exclude!.SequenceEqual(["**/Migrations/**"])).IsTrue();
        await Assert.That(config.Format).IsNotNull();
        await Assert.That(config.Format!.SequenceEqual(["json", "sarif"])).IsTrue();
        await Assert.That(config.FailOn).IsEqualTo("new");
        await Assert.That(config.MinStatements).IsNull();

        var profile = Configuration.ResolveProfile(config);
        await Assert.That(profile.T3TokenGate).IsEqualTo(0.75);   // override wins over preset
        await Assert.That(profile.FanInCap).IsEqualTo(8);
        await Assert.That(profile.T3StructGate).IsEqualTo(DetectionProfile.Strict.T3StructGate); // preset kept
    }

    [Test]
    public async Task ResolveProfile_TakesThePresetByName()
    {
        string path = WriteConfig("""{ "profile": "strict" }""");
        var config = Load(path);
        await Assert.That(ReferenceEquals(DetectionProfile.Lenient, Configuration.ResolveProfile(config with { Profile = "lenient" }))).IsTrue();
        await Assert.That(ReferenceEquals(DetectionProfile.Strict, Configuration.ResolveProfile(config))).IsTrue();
        await Assert.That(ReferenceEquals(DetectionProfile.Default, Configuration.ResolveProfile(new DupLensConfig()))).IsTrue();
    }

    [Test]
    public async Task Load_InvalidJson_ThrowsConfigurationException()
    {
        string path = WriteConfig("{ not json ");
        var ex = await Assert.That(() => Load(path)).ThrowsExactly<ConfigurationException>();
        await Assert.That(ex!.Message).Contains(path);
    }

    [Test]
    [Arguments("""{ "profile": "turbo" }""")]
    [Arguments("""{ "tests": "sometimes" }""")]
    [Arguments("""{ "loader": "magic" }""")]
    [Arguments("""{ "failOn": "maybe" }""")]
    [Arguments("""{ "embedScope": "everything" }""")]
    [Arguments("""{ "format": ["xml"] }""")]
    [Arguments("""{ "minTokens": 0 }""")]
    [Arguments("""{ "dims": -1 }""")]
    [Arguments("""{ "semanticMinutes": -1 }""")]
    [Arguments("""{ "detection": { "t3TokenGate": 1.5 } }""")]
    [Arguments("""{ "detection": { "fanInCap": -2 } }""")]
    public async Task Load_InvalidValues_ThrowConfigurationException(string json)
    {
        string path = WriteConfig(json);
        await Assert.That(() => Load(path)).ThrowsExactly<ConfigurationException>();
    }

    [Test]
    public async Task Load_EmptyDocument_Throws()
    {
        string path = WriteConfig("null");
        await Assert.That(() => Load(path)).ThrowsExactly<ConfigurationException>();
    }

    [Test]
    public async Task Load_MissingFile_Throws()
    {
        await Assert.That(() => Load(Path.Combine(_dir, "absent.json"))).ThrowsExactly<ConfigurationException>();
    }

    [Test]
    public async Task FindDefault_NextToSolution_OrNull()
    {
        await Assert.That(Configuration.FindDefault(_dir)).IsNull();
        WriteConfig("{}");
        await Assert.That(Configuration.FindDefault(_dir)).IsEqualTo(Path.Combine(_dir, Configuration.DefaultFileName));
    }

    [Test]
    public async Task Load_EmptyObject_IsAllDefaults()
    {
        var config = Load(WriteConfig("{}"));
        await Assert.That(config.Profile).IsNull();
        await Assert.That(config.Detection).IsNull();
        await Assert.That(ReferenceEquals(DetectionProfile.Default, Configuration.ResolveProfile(config))).IsTrue();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
