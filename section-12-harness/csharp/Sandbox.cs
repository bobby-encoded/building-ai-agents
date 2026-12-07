
using System.Diagnostics;

namespace AgentHarness;

public static class Sandbox
{
    static readonly string Python = Environment.GetEnvironmentVariable("SANDBOX_PYTHON")
                                    ?? (OperatingSystem.IsWindows() ? "python" : "python3");
    public const int TimeLimit = 2;
    const int OutputLimit = 500;

    public static string RunBare(string code) => Run(code, sandboxed: false)!;

    public static string RunSandboxed(string code)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try { return Run(code, sandboxed: true, folder) ?? $"stopped: ran longer than {TimeLimit} s"; }
        finally { Directory.Delete(folder, recursive: true); }
    }

    static string? Run(string code, bool sandboxed, string? folder = null)
    {
        var start = new ProcessStartInfo(Python) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (sandboxed)
        {
            start.ArgumentList.Add("-I");
            var systemRoot = Environment.GetEnvironmentVariable("SYSTEMROOT");
            start.Environment.Clear();
            if (systemRoot != null) start.Environment["SYSTEMROOT"] = systemRoot;
            start.WorkingDirectory = folder!;
        }
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(code);
        Process process;
        try { process = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { return "the sandbox isn't available here (no Python to run the code)"; }
        using var _ = process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(sandboxed ? TimeLimit * 1000 : -1))
        {
            process.Kill(entireProcessTree: true);
            return null;
        }
        var output = (stdout.Result + stderr.Result).Trim();
        return output.Length > OutputLimit ? output[..OutputLimit] : output;
    }
}
