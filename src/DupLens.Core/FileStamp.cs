using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Runtime.InteropServices;

namespace DupLens.Core;

/// <summary>Tells whether a file is still the same. Times do not: a copied or unpacked file keeps the old one, and a
/// build of the same sources writes the same bytes at a new one.</summary>
public sealed class FileStamp
{
    /// <summary>The folder of the running SDK.</summary>
    public static string RunningSdk { get; } = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    private readonly ConcurrentDictionary<string, bool> _installed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hash of the content, size of an installed file, or an empty string when there is no such file.</summary>
    public string Of(string path) => IsInstalled(path) ? new FileInfo(path) is { Exists: true } file ? $"{file.Length}" : "" : OfContent(path);

    /// <summary>Whether the file belongs to a NuGet package or to the SDK. Those never change in place: another version
    /// has another path. There are gigabytes of them, too much to read.</summary>
    public bool IsInstalled(string path) => Path.GetDirectoryName(path) is { } folder && IsInstalledFolder(folder);

    private bool IsInstalledFolder(string folder) => _installed.GetOrAdd(folder, f =>
        f.Equals(Path.TrimEndingDirectorySeparator(RunningSdk), StringComparison.OrdinalIgnoreCase) ||
        (Directory.Exists(f) && Directory.EnumerateFiles(f, "*.nupkg.sha512", new EnumerationOptions()).Any()) ||
        (Path.GetDirectoryName(f) is { } parent && IsInstalledFolder(parent)));

    public static string OfContent(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = new XxHash128();
            hash.Append(stream);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "";
        }
    }
}
