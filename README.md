# MSBuildWorkspace: RemotingException after about 5 minutes with .NET Framework projects

This repository reproduces an error in `Microsoft.CodeAnalysis.Workspaces.MSBuild`.

`MSBuildWorkspace` loads non-SDK .NET Framework projects in a separate process, `BuildHost-net472`. When a load needs that process for more than about 5 minutes, the load fails with a `System.Runtime.Remoting.RemotingException`. No single step has to be long.

| Package version | Slow load |
|---|---|
| 5.6.0 | loads |
| 5.9.0 | fails |
| 5.12.0 | fails |
| 5.13.0 | fails |

## Requirements

- Windows
- .NET 10 SDK
- Visual Studio or Build Tools, with MSBuild and the .NET Framework 4.8 targeting pack

## Run it

Run the commands in the root folder of this repository. The exit code is 0 when the load succeeds, and 1 when it fails.

| Command | Expected result with 5.9.0 | Time |
|---|---|---|
| `dotnet run --project Repro -- control` | `LOADED 4 projects` | 4 s |
| `dotnet run --project Repro -- slow-target 105` | `FAILED`, `RemotingException` | 5 min 22 s |
| `dotnet run --project Repro -- wait 75` | `FAILED`, `RemotingException` | 7 min 34 s |

- `control` loads the four small projects in `samples`. `P3` references `P2`, `P2` references `P1`, and `P1` references `P0`.
- `slow-target 105` makes an MSBuild target in each project take 105 seconds. It stands for a large solution or a slow machine. The client process does not wait.
- `wait 75` makes the client wait 75 seconds in each progress report. The projects are fast.

To use a different package version, set `RoslynVersion`:

```
dotnet run --project Repro -p:RoslynVersion=5.6.0 -- slow-target 105
dotnet run --project Repro -p:RoslynVersion=5.13.0 -- slow-target 105
```

With 5.6.0, this load succeeds in 7 min 7 s. With 5.13.0, it fails after 5 min 26 s.

### Output of `slow-target 105` with 5.9.0

```
[    0 s] slow-target 105, Microsoft.CodeAnalysis.Workspaces.MSBuild 5.9.0-1.26357.3+35d9211b841e7613c1d2f8f5af6d628ace696c4c
[    3 s] Evaluate P3.csproj took 2 s
[  110 s] Build P3.csproj took 107 s
[  110 s] Evaluate P2.csproj took 0 s
[  216 s] Build P2.csproj took 106 s
[  216 s] Evaluate P1.csproj took 0 s
[  322 s] Build P1.csproj took 106 s
[  322 s] Resolve P1.csproj took 0 s
[  322 s] Resolve P2.csproj took 106 s
[  322 s] Resolve P3.csproj took 212 s
[  322 s] FAILED Microsoft.CodeAnalysis.MSBuild.RemoteInvocationException: An exception of type System.Runtime.Remoting.RemotingException was thrown: Object '/2d86d722_e808_4830_aaf7_4dc9b1283538/bpohc70xx4kyrlznrl0uxvqa_6.rem' has been disconnected or does not exist at the server.
   at Microsoft.CodeAnalysis.MSBuild.AbstractBuildHost.HasUsableMSBuild(String projectOrSolutionFilePath)
```

The stack trace of the client process is left out. The message was localized on the test computer and is translated here.

`P0` is never evaluated: the next call to the build host after `Build P1.csproj` fails.

With `wait 75`, 5.13.0 fails in a different call: `RpcServer.RemoveTarget`, from `ProjectFile.Dispose`.

## Cause

**Read in the source.** Since commit `eab690c2ea` ("Create an AppDomain for MSBuild to run in"), `NetFrameworkBuildHost.Create` puts the build host in a second `AppDomain`. The objects that cross the boundary are `MarshalByRefObject` types: `AbstractBuildHost`, `ProjectFile`, `RpcMethodInvoker`, `RpcServer`, and `BuildHostLogger`. I found no override of `InitializeLifetimeService` for them, so they get the default .NET Remoting lease.

**Observed with 5.9.0,** with `cdb` and SOS attached to the build host process, and with ClrMD process snapshots:

- Each lease starts with 300 seconds. A renewal sets it to at least 120 seconds.
- A call to the build host renews the leases of `RpcMethodInvoker`, `RpcServer`, and `BuildHostLogger`. It does not renew the lease of the build host object or of a `ProjectFile`.
- When the lease of the build host object ends, `LeaseManager.LeaseTimeAnalyzer` calls `Lease.LeaseExpired`, `Lease.Cancel`, and `RemotingServices.Disconnect` for that object.
- The next call to the object throws the `RemotingException`, with the URI of the disconnected object.

The number of seconds left in two leases, with one call to the build host at about 243 s:

| Age of the build host | `RpcMethodInvoker` | `NetFrameworkBuildHost` |
|---|---|---|
| 241.1 s (before the call) | 59.0 | 59.0 |
| 244.4 s (after the call) | 118.6 | 55.8 |
| 302.9 s | 60.1 | -2.7 |
| 332.1 s (just before the failure) | 30.9 | -31.9 |

**Inferred.** `RpcServer` calls `RpcMethodInvoker.InvokeMethod(rpcTarget, ...)` across the boundary, and this call renews the lease of the invoker. `rpcTarget` is only an argument. In its own domain it becomes the real object again, and the invoker calls it without a proxy. Remoting does not see that call, so the lease of the build host object ends 5 minutes after its creation, regardless of use.

## A change that makes the error go away

This is an experiment, not a proposed fix. In the tested cases, the error no longer occurs when the leases do not expire. I do not know if this is the right change for Roslyn, or what side effects it has.

Not tested: memory use, large solutions, parallel loads, a build of Roslyn from source with this change, and the Roslyn test suite.

I overrode `InitializeLifetimeService` in the five types above, so that it returns `null`:

```csharp
#if NETFRAMEWORK
    public override object? InitializeLifetimeService() => null;
#endif
```

**Observed.** I added this override to patched copies of the build host (changed binaries, not builds from source). With 5.13.0, both slow cases then loaded all projects. With 5.9.0, the same two kinds of slow load also succeeded, with similar test projects. With a shortened lease in 5.9.0, the load failed in at least one test when I left out the override in any one of the five types.

**Observed with 5.13.0.** Without a lease, a `ProjectFile` stays registered with remoting after its `Dispose` call. It was still registered in the last snapshot before the build host process ended. A second patched copy also called `RemotingServices.Disconnect(this)` at the end of `ProjectFile.Dispose`. Both slow cases loaded, and in the process snapshots a disposed `ProjectFile` was no longer registered with remoting.

**Read in the source (5.13.0), not run.** `ProjectInstance` is also a `MarshalByRefObject` type in the .NET Framework build host, but I found no code path that creates it there. Only the loader for file-based C# programs creates it, and `BuildHostProjectFileInfoProvider` and the language server always request the .NET Core build host for these programs. That build host has no second `AppDomain`, so the object has no lease. My patched copies did not change this type.

| Command with 5.13.0 | Original | With the override | With the override and `Disconnect` |
|---|---|---|---|
| `slow-target 105` | fails after 5 min 26 s | loads in 7 min 7 s | loads in 7 min 7 s |
| `wait 75` | fails after 6 min 23 s | loads in 15 min 4 s | loads in 15 min 4 s |

## Test environment

Windows 11, .NET SDK 10.0.405, Visual Studio 18.13, .NET Framework 4.8.1. The slow cases ran one time each on 2026-12-29.
