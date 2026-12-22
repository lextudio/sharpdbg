using AwesomeAssertions;
using System.Reflection.Metadata;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger.Decompilation;

namespace SharpDbg.Cli.Tests;

/// <summary>
/// Breakpoints in the decompiled source of a module without a PDB, with the client's symbols (<c>decompileExternalCode: false</c>) and
/// <c>suppressJitOptimization</c>.
/// </summary>
public class DecompiledBreakpointTests(ITestOutputHelper testOutputHelper) : IDisposable
{
	private readonly string _pdbPath = Path.Combine(Path.GetTempPath(), $"client-symbols-{Guid.NewGuid():N}.pdb");

	public void Dispose() => File.Delete(_pdbPath);

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task BreakpointInALoop_StopsInEveryIteration(bool setBeforeTheSymbols)
	{
		var (host, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(process);
		using var ___ = host;
		// In the selector that the loop of System.Linq calls
		var stoppedEvent = await StopInsideBclCallAsync(host, process, line: 12);
		var linq = host.ReceivedEvents.OfType<ModuleEvent>().Select(e => e.Module).First(m => m.Name == "System.Linq.dll").Path!;
		WriteDecompiledPdb(linq, _pdbPath);
		host.WithStackTraceRequest(stoppedEvent.ThreadId!.Value, out var stackTrace, null);
		var frame = stackTrace.StackFrames.First(f => f.Name.StartsWith("System.Linq.dll!"));
		var (document, line) = FindLine(_pdbPath, linq, "Fill", text => text.Contains("func(start)"));
		if (setBeforeTheSymbols) SetBreakpoint(host, document, line).Verified.Should().BeFalse();

		host.SendRequestSync(new LoadSymbolsArguments { Mvid = ReadMvid(linq).ToString(), PdbPath = _pdbPath });
		var resolved = host.SendRequestSync(new ResolveStackFrameArguments { StackFrameId = frame.Id }).StackFrame;
		(resolved.Source!.Path, (int)resolved.Line).Should().Be((document, line));
		if (setBeforeTheSymbols) await host.WaitForEvent<BreakpointEvent>(e => e.Breakpoint.Verified && e.Breakpoint.Line == line);
		else SetBreakpoint(host, document, line).Should().Match<Breakpoint>(b => b.Verified, "the statement has a place in unoptimized code");

		for (var iteration = 0; iteration < 2; iteration++)
		{
			host.WithContinueRequest();
			var inLoop = (await host.WaitForStoppedEvent()).ReadStopInfo();
			(inLoop.filePath, inLoop.line).Should().Be((document, line));
			host.WithContinueRequest();
			(await host.WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(12);
		}
	}

	[Fact]
	public async Task SymbolsProvidedBeforeTheModuleLoads_BindItsBreakpoints()
	{
		var (host, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(process);
		using var ___ = host;
		var linq = typeof(Enumerable).Assembly.Location;
		WriteDecompiledPdb(linq, _pdbPath);
		// Not generic, so the framework has it compiled ahead of time
		var (document, line) = FindLine(_pdbPath, linq, "Range", text => text.StartsWith("return new "));
		await host.WithInitializeRequest()
			.WithAttachRequest(process.Id, justMyCode: false, decompileExternalCode: false, suppressJitOptimization: true)
			.WaitForInitializedEvent();
		host.SendRequestSync(new LoadSymbolsArguments { Mvid = ReadMvid(linq).ToString(), PdbPath = _pdbPath });
		SetBreakpoint(host, document, line).Verified.Should().BeFalse();
		host.WithConfigurationDoneRequest().WithOptionalResumeRuntime(process.Id, true);

		var stop = (await host.WaitForStoppedEvent()).ReadStopInfo();

		(stop.filePath, stop.line).Should().Be((document, line));
	}

	[Fact]
	public async Task OptimizedCodeWithoutAPlaceForTheBreakpoint_SaysSo()
	{
		var (host, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(process);
		using var ___ = host;
		var linq = typeof(Enumerable).Assembly.Location;
		await StopInsideBclCallAsync(host, process, line: 12);
		WriteDecompiledPdb(linq, _pdbPath);
		host.SendRequestSync(new LoadSymbolsArguments { Mvid = ReadMvid(linq).ToString(), PdbPath = _pdbPath });
		// Range is compiled ahead of time, with optimization, which suppressJitOptimization does not change: not all of its statements have code
		var (document, line) = FindLine(_pdbPath, linq, "Range", _ => true);

		var breakpoints = host.SendRequestSync(new SetBreakpointsArguments
		{
			Source = new Source { Path = document }, Breakpoints = [.. Enumerable.Range(line, 10).Select(l => new SourceBreakpoint { Line = l })]
		}).Breakpoints;

		breakpoints.Where(b => b.Verified is false).Should().NotBeEmpty().And.OnlyContain(b => b.Message.Contains("code is optimized"));
	}

	/// <summary>The document and line of the first statement of a method with this name whose source matches.</summary>
	private static (string Document, int Line) FindLine(string pdbPath, string assemblyPath, string methodName, Func<string, bool> matches)
	{
		using var peReader = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(assemblyPath));
		using var pdbProvider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdbPath));
		var (metadata, pdb) = (peReader.GetMetadataReader(), pdbProvider.GetMetadataReader());
		foreach (var handle in metadata.MethodDefinitions.Where(m => metadata.GetString(metadata.GetMethodDefinition(m).Name) == methodName))
		{
			var debugInformation = pdb.GetMethodDebugInformation(handle);
			if (debugInformation.Document.IsNil) continue;
			var lines = EmbeddedSource(pdb, debugInformation.Document).Split('\n');
			foreach (var point in debugInformation.GetSequencePoints())
			{
				if (point.IsHidden is false && matches(lines[point.StartLine - 1].Trim()))
					return (pdb.GetString(pdb.GetDocument(debugInformation.Document).Name), point.StartLine);
			}
		}
		throw new InvalidOperationException($"No statement of {methodName} matches");
	}

	private static string EmbeddedSource(MetadataReader pdb, DocumentHandle document)
	{
		var embeddedSource = new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
		var information = pdb.GetCustomDebugInformation(document).Select(pdb.GetCustomDebugInformation).Single(i => pdb.GetGuid(i.Kind) == embeddedSource);
		// The length of the text, then the deflated text
		using var deflate = new System.IO.Compression.DeflateStream(new MemoryStream(pdb.GetBlobBytes(information.Value)[4..]), System.IO.Compression.CompressionMode.Decompress);
		return new StreamReader(deflate).ReadToEnd();
	}

	private static Breakpoint SetBreakpoint(DebugProtocolHost host, string path, int line) =>
		host.SendRequestSync(new SetBreakpointsArguments { Source = new Source { Path = path }, Breakpoints = [new SourceBreakpoint { Line = line }] }).Breakpoints.Single();

	private static Guid ReadMvid(string assemblyPath)
	{
		using var stream = File.OpenRead(assemblyPath);
		using var peReader = new System.Reflection.PortableExecutable.PEReader(stream);
		var reader = peReader.GetMetadataReader();
		return reader.GetGuid(reader.GetModuleDefinition().Mvid);
	}

	private static async Task<StoppedEvent> StopInsideBclCallAsync(DebugProtocolHost host, System.Diagnostics.Process process, int line)
	{
		await host
			.WithInitializeRequest()
			.WithAttachRequest(process.Id, justMyCode: false, decompileExternalCode: false, suppressJitOptimization: true)
			.WaitForInitializedEvent();
		var breakpointedFilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ClassWithBclCall.cs");
		host
			.WithBreakpointsRequest([line], breakpointedFilePath)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(process.Id, true);
		return await host.WaitForStoppedEvent();
	}

	private static void WriteDecompiledPdb(string assemblyPath, string pdbPath)
	{
		using var file = new PEFile(assemblyPath, System.Reflection.PortableExecutable.PEStreamOptions.PrefetchEntireImage);
		var settings = new DecompilerSettings();
		var resolver = new UniversalAssemblyResolver(assemblyPath, throwOnError: false, file.DetectTargetFrameworkId());
		var typeSystem = new DecompilerTypeSystem(file, resolver, settings);
		using var stream = File.Create(pdbPath);
		new PortablePdbWriter2 { NoLogo = true }.WritePdb(file, typeSystem, settings, stream);
	}
}
