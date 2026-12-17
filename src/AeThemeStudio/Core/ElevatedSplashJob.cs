using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace AeThemeStudio.Core;

/// <summary>
/// When AE lives somewhere that needs admin rights (e.g. Program Files), the app re-launches itself elevated
/// with --splash-install &lt;job.json&gt; to do only the DLL write. The job file carries the DLL path and PNG files.
/// </summary>
public static class ElevatedSplashJob
{
    public const string Argument = "--splash-install";

    sealed class Job
    {
        public string Dll { get; set; } = "";
        public Dictionary<string, string> Pngs { get; set; } = new();
        public string Result { get; set; } = "";
    }

    /// <summary>Parent side. Returns null on success, or an error message.</summary>
    public static async Task<string?> RunAsync(string dll, IReadOnlyDictionary<string, byte[]> pngs)
    {
        var dir = Path.Combine(AppPaths.DataDir, "jobs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var job = new Job { Dll = dll, Result = Path.Combine(dir, "result.txt") };
            foreach (var (name, data) in pngs)
            {
                var path = Path.Combine(dir, name + ".png");
                await File.WriteAllBytesAsync(path, data);
                job.Pngs[name] = path;
            }
            var jobFile = Path.Combine(dir, "job.json");
            await File.WriteAllTextAsync(jobFile, JsonSerializer.Serialize(job));

            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{Argument} \"{jobFile}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
            })!;
            await process.WaitForExitAsync();
            var result = File.Exists(job.Result) ? await File.ReadAllTextAsync(job.Result) : "The admin helper exited without a result.";
            return result == "ok" ? null : result;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "Admin permission was declined, so the splash wasn't changed.";
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>Child (elevated) side. Returns the process exit code.</summary>
    public static int Execute(string jobFile)
    {
        Job? job = null;
        try
        {
            job = JsonSerializer.Deserialize<Job>(File.ReadAllText(jobFile)) ?? throw new InvalidDataException("Empty job.");
            if (!string.Equals(Path.GetFileName(job.Dll), SplashService.DllName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The job doesn't target AfterFXLib.dll.");
            SplashService.Install(job.Dll, job.Pngs.ToDictionary(p => p.Key, p => File.ReadAllBytes(p.Value)));
            File.WriteAllText(job.Result, "ok");
            return 0;
        }
        catch (Exception ex)
        {
            if (job != null && !string.IsNullOrEmpty(job.Result))
            {
                try { File.WriteAllText(job.Result, ex.Message); }
                catch (IOException) { }
            }
            return 1;
        }
    }
}
