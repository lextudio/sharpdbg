# SharpDbg (OpenDevelop fork)

An open source, cross platform .NET debugger implementing the VS Code Debug Adapter Protocol (DAP), completely written in C#!

This is the fork of [MattParkerDev/sharpdbg](https://github.com/MattParkerDev/sharpdbg) that the
[OpenDevelop](https://github.com/lextudio/OpenDevelop) IDE uses as its .NET debugger. SharpDbg is Matt Parker's project; the fork
follows its `main` branch and adds what the IDE needs. Some features that started here were offered upstream and are now there in
upstream's own implementation.

> [!IMPORTANT]
> **Report every issue of this fork in the [OpenDevelop repository](https://github.com/lextudio/OpenDevelop/issues)**, and say that
> it concerns SharpDbg. Many features here do not exist upstream, so please do not report them to the upstream project.

SharpDbg uses [ICorDebugSharp](https://github.com/MattParkerDev/ICorDebugSharp), a managed wrapper around the ICorDebug APIs.

## Usage

The fork is published as `LeXtudio.SharpDbg.Cli` (the debug adapter), `LeXtudio.SharpDbg.AndroidAgent` and `LeXtudio.SharpDbg.IosAgent` to LeXtudio's
[GitHub Packages feed](https://github.com/orgs/lextudio/packages), not to nuget.org. To use it elsewhere, restore it from that feed
(GitHub asks for a token, also for public packages) or [build from source](#building-from-source).

The .NET tool on nuget.org, [SharpDbg.Cli](https://www.nuget.org/packages/SharpDbg.Cli), and the
[SharpDbg](https://www.nuget.org/packages/SharpDbg) library are upstream's packages. They do not contain the features of this fork.

The adapter is started with:

```shell
sharpdbg --interpreter=vscode
```

## Comparison

### With upstream SharpDbg

Compared with upstream at commit `c4a7c53` (16 December 2026).

Both have breakpoints with conditions, hit counts and log messages, function breakpoints, exception breakpoints, stepping, Set Next
Statement, changing variables, expression evaluation, attach, async call stacks and the modules list. What differs:

| | Upstream | This fork |
|---|---|---|
| **Breakpoints** | | |
| Filter by thread or process, dependent breakpoints, exceptions limited to modules | ❌ | ✅ |
| Breakpoints in decompiled source of a module without symbols | ❌ | ✅ |
| Breakpoints on generated code with `#line` mappings (XAML) | ❌ | ✅ |
| Snapshots: record the stack and variables without stopping | ❌ | ✅ |
| **Stepping and inspection** | | |
| Step into a chosen call (`stepInTargets`) | ❌ | ✅ |
| Return values after a step, object IDs, frozen threads | ❌ | ✅ |
| Visual Studio's format specifiers, `$pid` and `$tid` in expressions | ❌ | ✅ |
| Expressions and variables of Visual Basic; `=` comparisons of F# | ❌ | ✅ |
| List of the program's tasks (parallel tasks window) | ❌ | ✅ |
| Memory, registers, disassembly, stepping by machine instruction | ❌ | ✅ |
| **Sources and symbols** | | |
| Embedded sources, Source Link, loaded sources | ❌ | ✅ |
| Symbols supplied by the client | ❌ | ✅ |
| **Sessions** | | |
| Restart, Run Without Debugging | ❌ | ✅ |
| Edit and Continue (hot reload), also while the program runs | ❌ | ✅ |
| Open a dump file (of the same operating system and architecture) | ❌ | ✅ |
| **Native code** | | |
| Native and C# code in one session (Windows x64) | ❌ | ✅ |
| C++/CLI libraries (Windows PDBs) | ❌ | ✅ |
| **Devices and hosts** | | |
| Debug agents for Android and iOS devices | ❌ | ✅ |
| Launch a program inside the debugger's own process | ❌ | ✅ |
| Run the adapter on .NET 10, for example in a container | ❌ | ✅ |

Several of these use requests of their own beside the Debug Adapter Protocol, so a client has to support them to show them.

### With netcoredbg

|  | SharpDbg | netcoredbg |
|--------|----------|------------|
| **Implementation** | C# | C++ with interop to C# where necessary |
| **Cross Platform** | ✅ | ✅ |
| **Expression Evaluation** | ✅ | ✅ |
| **DebuggerBrowsable Support** | ✅ | ✅ |
| **DebuggerDisplay Support** | ✅ | ❌ |
| **DebuggerTypeProxy Support** | ✅ | ❌ |

## Architecture

SharpDbg is organized into three main components:

```
┌─────────────────────────────────────────────────────────┐
│                    VS Code / DAP Client                 │
└────────────────────────────┬────────────────────────────┘
                             │ DAP (stdin/stdout)
┌────────────────────────────▼────────────────────────────┐
│                    SharpDbg.Cli                         │
│  • Entry point and command-line argument handling       │
│  • DAP protocol client initialization                   │
└────────────────────────────┬────────────────────────────┘
                             │
┌────────────────────────────▼────────────────────────────┐
│                SharpDbg.Application                     │
│  • DAP protocol implementation                          │
│  • VS Code protocol message handlers                    │
│  • Event communication (stopped, continued, etc.)       │
└────────────────────────────┬────────────────────────────┘
                             │
┌────────────────────────────▼────────────────────────────┐
│              SharpDbg.Infrastructure                    │
│  • Core debugger engine (ManagedDebugger)               │
│  • ICorDebug API wrapper (ICorDebugSharp)               │
│  • Breakpoint and variable management                   │
│  • Expression evaluator (compiler + interpreter)        │
└─────────────────────────────────────────────────────────┘
```

## Building From Source

1. Ensure .NET 11 SDK is installed
2. `git clone --recurse-submodules https://github.com/lextudio/sharpdbg` (the default branch is `opendevelop`)
3. `pwsh iac/sync-lextudio-packages.ps1` (fetches LeXtudio's packages from GitHub Packages; needs the GitHub CLI signed in with the `read:packages` scope)
4. `dotnet build`

This will produce the debug adapter executable at `artifacts/bin/SharpDbg.Cli/Debug/net10.0/SharpDbg.Cli.exe`, equivalent to `netcoredbg.exe`

## Benchmarks

`benchmarks/` measures the speed of launching, stepping, breakpoints and inspecting variables over DAP, for sharpdbg and any other .NET debugger you point it at. See [benchmarks/README.md](benchmarks/README.md).

## Screenshots

### DebuggerDisplay attribute

<img width="558" height="180" alt="image" src="https://github.com/user-attachments/assets/09dee930-1dbc-495f-88ff-3646273eb98d" />

```cs
	[DebuggerDisplay("Count = {Count}")]
	public class List<T> : IList<T>, IList, IReadOnlyList<T>
```

### DebuggerTypeProxy & DebuggerBrowsable(.RootHidden) attributes

<img width="365" height="173" alt="image" src="https://github.com/user-attachments/assets/037dc6f5-ed51-4b59-a4d3-ce651ceacf2a" />

```cs
	[DebuggerTypeProxy(typeof(ICollectionDebugView<>))]
	public class List<T> : IList<T>, IList, IReadOnlyList<T>
```

## References

- **[ICorDebugSharp](https://github.com/MattParkerDev/ICorDebugSharp)** - Managed wrappers around the ICorDebug API
- **[netcoredbg](https://github.com/Samsung/netcoredbg)** - .NET debugger, written in C++
- **[debug-adapter-protocol](https://github.com/microsoft/debug-adapter-protocol)** - Microsoft's VS Code Debug Adapter Protocol
