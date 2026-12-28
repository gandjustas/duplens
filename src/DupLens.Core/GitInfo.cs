using System.Diagnostics;

namespace DupLens.Core;

/// <summary>Best-effort git revision + dirty flag of the scanned tree (for report provenance, A7).</summary>
public static class GitInfo
{
    public static async Task<(string? Revision, bool Dirty)> TryGetAsync(string dir, CancellationToken ct)
    {
        try
        {
            string? rev = await RunGitAsync(dir, "rev-parse --short HEAD", ct);
            if (rev is null) return (null, false);
            string? status = await RunGitAsync(dir, "status --porcelain", ct);
            return (rev.Trim(), status is null || status.Length > 0); // unknown is not clean
        }
        catch when (!ct.IsCancellationRequested)
        {
            return (null, false);
        }
    }

    private static Task<string?> RunGitAsync(string dir, string args, CancellationToken ct) =>
        RunAsync(new ProcessStartInfo("git", args) { WorkingDirectory = dir }, TimeSpan.FromSeconds(30), ct);

    /// <summary>Output of a program that ended successfully in time, otherwise null. Both streams are read while it
    /// runs: a full error pipe would block it forever.</summary>
    internal static async Task<string?> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        using var process = Process.Start(start);
        if (process is null) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(limit.Token));
            return process.ExitCode == 0 ? await output : null;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
