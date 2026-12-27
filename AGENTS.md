# sharpdbg fork (lextudio) agent notes

This is the LeXtudio fork of `MattParkerDev/sharpdbg` (remote `upstream`). OpenDevelop consumes it as the
`LeXtudio.SharpDbg.*` packages built by `.github/workflows/publish-opendevelop-packages.yml`.

## Keeping up with upstream

- The fork's work lives on `opendevelop`, the default branch; there is no fork `main`. Branches named `pr/*` carry
  pull requests offered upstream and are rebased on their own.
- Rebase `opendevelop` onto `upstream/main`; do not merge. While rebasing, drop every fork commit that upstream
  has superseded, including PRs the maintainer closed after reimplementing them (2026-12-06: modules,
  breakpointLocations, goto, logpoints, single-thread continue/step, setVariable).
- The maintainer usually reimplements a contributed feature in his own style and closes the PR rather than merging it.
  Keep a PR open as long as upstream lacks the feature.

## Fork-only commits that are not offered upstream

Decided 2026-12-06. Commits are named by subject because a rebase changes their hashes. Revisit an entry only when
upstream's code or interests change.

| Commit (subject) | Why it stays in the fork |
|---|---|
| Support Run Without Debugging (noDebug) | Not necessary upstream: without it a noDebug launch is still debugged, only slower. |
| Report a SHA256 checksum for source files | Optional DAP field; clients work without it. |
| Add the $pid and $tid evaluation pseudo-variables | Convenience only; upstream logpoints already offer `$PID` and `$TID`. |
| Follow up dncdbg 1.4: exception conditions, unhandled filter, logpoint tokens | Upstream's exception conditions are deterministic and follow Visual Studio (`!` negates the whole condition); per-type `!` and wildcards are a semantic extension, not a fix. |
| Honour expressionEvaluationOptions allowToString and showRawValues | vsdbg launch options, not DAP. |
| Report memoryReference and instructionPointerReference | Upstream has no readMemory/disassemble request that would use them. |
| `disassemble`: the machine code of a method on the stack with its source lines, through Capstone; `methodToken` and `ilOffset` of a frame | OpenDevelop's Disassembly window. In SharpDbg.Application, so the Android agent does not carry Capstone. |
| Steps of one machine instruction (`granularity: "instruction"`) and `setInstructionBreakpoints` | Standard DAP, for the same window; only useful to a client that can show the `disassemble` above. |
| Open a dump: `launch` with `dumpPath`, `moduleSearchPaths` and `debuggerLibraryDirectory` | OpenDevelop debugs dump files. Through ClrMD (our fork `lextudio/clrmd`, package `LeXtudio.Diagnostics.Runtime`, until upstream fixes its issue 1533; run `iac/sync-lextudio-packages.ps1` before the first build and after moving its version) and the runtime's own mscordbi (`OpenVirtualProcess`), so only a dump of the same system and architecture; in SharpDbg.Application, away from the Android agent. |
| Read and write memory and show registers | Standard DAP, on top of the fork-only memoryReference; the registers scope is only added for a client that asks (`registers: true` in `scopes`). |
| Expressions of Visual Basic modules in Visual Basic, and its generated names | OpenDevelop debugs Visual Basic. Roslyn's evaluator has no package, so its source is in `src/Microsoft.CodeAnalysis.VisualBasic.ExpressionCompiler` (see its README before updating Roslyn); only SharpDbg.Application has it, not the Android agent. |
| Snapshots: a breakpoint with `snapshot: true` sends the stack and variables in a `snapshotTaken` event and continues | OpenDevelop's Snapshots window; an extension upstream has not been asked about. |
| A source breakpoint's `filter` (threads, processes), `key`, `waitFor` (another's key), `snapshotLimit` and `snapshotExpressions`, and `modules` on an exception filter option | OpenDevelop's breakpoint editor and exception settings; an extension upstream has not been asked about. |
| Edit and Continue (opt-in support, applyDeltas, delta symbols, apply while running, remap frames, clear remap plans) | Large, and its `sharpdbg/applyDeltas` request is a custom protocol for OpenDevelop's hot reload. |
| Bind a breakpoint to every generated method on a #line-mapped line | Serves XAML hot reload in OpenDevelop; builds on the EnC symbol overlay. |
| Let the DAP client supply symbols and disable adapter decompilation | Custom `symbolsNeeded` event and `loadSymbols` request. |
| Return values after a step, object IDs and frozen threads | Custom `createObjectId`, `deleteObjectId` and `setThreadsFrozen` requests; the return values are standard DAP (a `returnValue` scope), and can be offered on their own once smaller PRs get a response. |
| Add in-process attach and the Android DAP agent | OpenDevelop's Android/iOS debugging; large, and keeps the fork's callback attach for `debuggerLibraryDirectory`. |
| Launch the program inside the debugger's own process (`InProcessLauncher`, `IInProcessProgram`) | OpenDevelop on the iPad, where no other process can start: the program runs in a second CoreCLR. |
| Read a module that the debuggee mapped from no file, and `ThreadBesideEvaluation` | OpenDevelop on Android debugs a program in another process of its own application: the framework is only in the package, and the main thread must answer the system while the program is stopped. |
| Support the DAP restart request | Standard DAP, but about 200 lines across the adapter; offer only after smaller PRs get a response. |
| Log stuck DAP requests from a dedicated watchdog thread; Log a phase watchdog for slow stackTrace requests | Diagnostic logging for OpenDevelop investigations. |
| Restore the fork-only loadedSource events and attach process start method | Client-visible behaviour OpenDevelop relies on. |
| Ignore the non-deterministic memoryReference in variable assertions | Test fix for the fork-only memoryReference. |
| Keep the fork's OpenDevelop packaging and drop the upstream NuGet workflow; the `iac` workload commits | Fork packaging. |
| Adapt the fork to upstream's event, breakpoint and eval APIs | Rebase glue for fork-only code. |

## Offered upstream

Open as of 2026-12-06: #66 loadedSources, #70 embedded sources, #71 sourceLink (a custom request, so it may be closed
and kept here), #74 runtime-async IL 0 thunk (a .NET 11 GA step-in bug upstream's own test shows).
