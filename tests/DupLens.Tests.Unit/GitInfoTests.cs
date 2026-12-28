using System.Diagnostics;
using DupLens.Core;

namespace DupLens.Tests.Unit;

public sealed class GitInfoTests
{
    private static ProcessStartInfo Shell(string windows, string unix) =>
        OperatingSystem.IsWindows() ? new("cmd.exe", "/d /c " + windows) : new("/bin/sh", ["-c", unix]);

    /// <summary>More than a pipe holds: a program blocks on it until somebody reads.</summary>
    [Test]
    public async Task ManyErrors_DoNotBlock()
    {
        string errors = Path.Combine(Path.GetTempPath(), "duplens-git-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(errors, string.Concat(Enumerable.Repeat("warning: a long line about line endings\n", 8000)));
        try
        {
            var start = Shell($"type \"{errors}\" 1>&2 & echo done", $"cat '{errors}' >&2; echo done");
            await Assert.That((await GitInfo.RunAsync(start, TimeSpan.FromSeconds(60), CancellationToken.None))?.Trim()).IsEqualTo("done");
        }
        finally { File.Delete(errors); }
    }

    [Test]
    public async Task HungProgram_IsStoppedInTime()
    {
        var watch = Stopwatch.StartNew();
        await Assert.That(await GitInfo.RunAsync(Shell("ping -n 40 127.0.0.1", "sleep 40"), TimeSpan.FromMilliseconds(300), CancellationToken.None)).IsNull();
        await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task FailedProgram_GivesNothing() =>
        await Assert.That(await GitInfo.RunAsync(Shell("echo text & exit /b 3", "echo text; exit 3"), TimeSpan.FromSeconds(60), CancellationToken.None)).IsNull();
}
