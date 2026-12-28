using DupLens.Core;

namespace DupLens.Tests.Unit;

public sealed class FileStampTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("duplens-stamp-").FullName;

    /// <summary>A replaced library keeps its size and time easily. Files of packages are too many to read.</summary>
    [Test]
    [Arguments("lib/Used.dll", true)]
    [Arguments("packages/b/1.0.0/lib/net10.0/B.dll", false)]
    public async Task ReplacedContent_IsSeenOutsidePackages(string name, bool seen)
    {
        string file = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Directory.CreateDirectory(Path.Combine(_dir, "packages/b/1.0.0"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "packages/b/1.0.0/b.1.0.0.nupkg.sha512"), "hash");
        await File.WriteAllTextAsync(file, "one");
        var time = File.GetLastWriteTimeUtc(file);
        string before = new FileStamp().Of(file);
        await File.WriteAllTextAsync(file, "two");
        File.SetLastWriteTimeUtc(file, time);

        await Assert.That(new FileStamp().Of(file) != before).IsEqualTo(seen);
        File.Delete(file);
        await Assert.That(new FileStamp().Of(file)).IsEmpty();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
