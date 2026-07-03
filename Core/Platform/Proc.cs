using System.Diagnostics;
using System.Text;

namespace DVDMaker.Core.Platform;

public sealed class ProcResult
{
    public int ExitCode { get; init; }
    public string StdOut { get; init; } = "";
    public string StdErr { get; init; } = "";
}

/// <summary>Thin async wrapper around Process with line callbacks and cancellation.</summary>
public static class Proc
{
    public static async Task<ProcResult> RunAsync(
        string exe,
        IEnumerable<string> args,
        Action<string>? onStdoutLine = null,
        Action<string>? onStderrLine = null,
        string? workingDir = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (workingDir != null) psi.WorkingDirectory = workingDir;

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var sbOut = new StringBuilder();
        var sbErr = new StringBuilder();

        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            sbOut.AppendLine(e.Data);
            onStdoutLine?.Invoke(e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            sbErr.AppendLine(e.Data);
            onStderrLine?.Invoke(e.Data);
        };

        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        await using (ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* race */ }
        }))
        {
            await p.WaitForExitAsync(ct);
        }
        // Guarantees the async output handlers flushed the last lines.
        p.WaitForExit();

        return new ProcResult { ExitCode = p.ExitCode, StdOut = sbOut.ToString(), StdErr = sbErr.ToString() };
    }

    /// <summary>Format an argument list the way it would appear on a command line (for the log).</summary>
    public static string Display(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a =>
            a.Length == 0 || a.Contains(' ') || a.Contains('"')
                ? "\"" + a.Replace("\"", "\\\"") + "\""
                : a));
}

/// <summary>winget detection + unattended FFmpeg install (Windows only).</summary>
public static class Winget
{
    public static async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var r = await Proc.RunAsync("winget", new[] { "--version" }, ct: ct);
            return r.ExitCode == 0;
        }
        catch { return false; }
    }

    public static Task<ProcResult> InstallFFmpegAsync(Action<string> log, CancellationToken ct) =>
        Proc.RunAsync("winget",
            new[]
            {
                "install", "--id", "Gyan.FFmpeg", "-e",
                "--accept-package-agreements", "--accept-source-agreements",
            },
            onStdoutLine: log, onStderrLine: log, ct: ct);
}
