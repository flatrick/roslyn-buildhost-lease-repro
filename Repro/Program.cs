// Loads samples/P3/P3.csproj, which references P2, P1, and P0. All are non-SDK .NET Framework 4.8 projects.
//
// Usage: Repro control
//        Repro slow-target <seconds>   an MSBuild target in each project takes this time; this process never waits
//        Repro wait <seconds>          this process waits in each progress report; the projects are fast
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.MSBuild;

var mode = args.Length > 0 ? args[0] : "control";
var seconds = args.Length > 1 ? int.Parse(args[1]) : 0;
if (mode is not ("control" or "slow-target" or "wait") || (mode != "control" && seconds <= 0))
{
    Console.Error.WriteLine("Usage: Repro control | slow-target <seconds> | wait <seconds>");
    return 2;
}

var clock = Stopwatch.StartNew();
void Log(string text) => Console.WriteLine($"[{clock.Elapsed.TotalSeconds,5:F0} s] {text}");

var version = FileVersionInfo.GetVersionInfo(typeof(MSBuildWorkspace).Assembly.Location).ProductVersion;
Log($"{mode} {seconds}, Microsoft.CodeAnalysis.Workspaces.MSBuild {version}");

var properties = new Dictionary<string, string>();
if (mode == "slow-target")
    properties["SlowTargetSeconds"] = seconds.ToString();

using var workspace = MSBuildWorkspace.Create(properties);
var progress = new Progress(Log, TimeSpan.FromSeconds(mode == "wait" ? seconds : 0));
try
{
    var project = await workspace.OpenProjectAsync(Path.Combine(SamplesFolder(), "P3", "P3.csproj"), progress);
    Log($"LOADED {project.Solution.ProjectIds.Count} projects");
    return 0;
}
catch (Exception e)
{
    Log($"FAILED {e}");
    return 1;
}

static string SamplesFolder([CallerFilePath] string path = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "samples"));

sealed class Progress(Action<string> log, TimeSpan wait) : IProgress<ProjectLoadProgress>
{
    public void Report(ProjectLoadProgress value)
    {
        log($"{value.Operation} {Path.GetFileName(value.FilePath)} took {value.ElapsedTime.TotalSeconds:F0} s");
        Thread.Sleep(wait);
    }
}
