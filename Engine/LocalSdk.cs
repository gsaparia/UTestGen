using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Build.Locator;

namespace UTestGen.Engine;

internal static class LocalSdk
{
    internal static ProcessStartInfo Command(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        info.Environment["MSBUILDUSESERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task<string> Run(string directory, CancellationToken ct, params string[] args)
    {
        using var process = Process.Start(Command(directory,args)) ?? throw new IOException("Cannot start dotnet.");
        using var cancel = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        string log = (await output + "\n" + await errors).Trim();
        if (process.ExitCode != 0) throw new IOException(log);
        return log;
    }

    internal static async Task<(string Version,string Directory)> Resolve(string directory, CancellationToken ct)
    {
        var version = (await Run(directory, ct, "--version")).Split('\n').Last().Trim();
        var installed = await Run(directory, ct, "--list-sdks");
        var match = Regex.Match(installed, @"(?m)^" + Regex.Escape(version) + @"\s+\[([^\]]+)\]");
        if (!match.Success) throw new IOException("Cannot locate selected SDK " + version + ". Installed SDKs: " + installed);
        return (version, Path.Combine(match.Groups[1].Value,version));
    }

    static string? registered;
    internal static bool Register(string directory)
    {
        if (!MSBuildLocator.IsRegistered)
        {
            MSBuildLocator.RegisterMSBuildPath(directory);
            registered = directory;
        }
        return string.Equals(registered, directory, StringComparison.OrdinalIgnoreCase);
    }
}
