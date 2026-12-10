using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using SharpDbg.Infrastructure.Debugger;
using SharpDbg.Infrastructure.Debugger.Models;

namespace SharpDbg.Cli.Tests;

/// A debuggee whose symbols are only in the copies its launcher made, as for an Android app, which has its assemblies inside the APK
public sealed class ModuleDirectoryTests(ITestOutputHelper testOutputHelper) : IDisposable
{
	private const string Source = """
		public static class Program
		{
		    public static int Main()
		    {
		        int answer = 123;
		        System.Console.WriteLine(answer);
		        return 0;
		    }
		}
		""";
	private static string DotnetHost => Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
	private readonly string _root = Directory.CreateTempSubdirectory("sharpdbg-modules-").FullName;

	public void Dispose()
	{
		try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
	}

	[Fact]
	public async Task Breakpoint_BindsWithTheSymbolsOfTheModuleDirectory()
	{
		var app = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
		var modules = Directory.CreateDirectory(Path.Combine(_root, "modules")).FullName;
		var sourcePath = Path.Combine(_root, "Program.cs");
		var dll = Emit(modules, sourcePath);
		var program = Path.Combine(app, "target.dll");
		File.Copy(dll, program); // without its PDB
		File.WriteAllText(Path.Combine(app, "target.runtimeconfig.json"),
			"""{"runtimeOptions":{"tfm":"netMAJOR.0","framework":{"name":"Microsoft.NETCore.App","version":"MAJOR.0.0"}}}"""
				.Replace("MAJOR", Environment.Version.Major.ToString()));
		var stopped = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
		var debugger = new ManagedDebugger(testOutputHelper.WriteLine, modules);
		debugger.OnStopped2 += (_, _, line, _, _, _) => stopped.TrySetResult(line);
		debugger.OnTerminated += () => stopped.TrySetException(new InvalidOperationException("The debuggee ended without stopping"));
		try
		{
			debugger.Launch(new LaunchInfo
			{
				LaunchRequestConsoleType = LaunchRequestConsoleType.InternalConsole, Cwd = app,
				Program = DotnetHost, StopAtEntry = false, Arguments = [program], Env = new Dictionary<string, string>(),
			}, justMyCode: true);
			debugger.SetBreakpoints(sourcePath, [new SharpDbgBreakpointRequest(6)]);
			await debugger.ConfigurationDone();

			(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().Be(6);
		}
		finally
		{
			try { debugger.Disconnect(true); } catch { }
		}
	}

	[Theory]
	[InlineData("target")] // how an Android app's runtime names it
	[InlineData("target.dll")]
	[InlineData("/data/app/target.dll")]
	public void ModuleFile_IsFoundByTheNameTheRuntimeReports(string reportedName)
	{
		var dll = Emit(_root, Path.Combine(_root, "Program.cs"));
		var mvid = AssemblyMvid(dll);

		var found = ModuleMetadataReader.TryLoadMatchingModuleFile(_root, reportedName, () => mvid);

		found.Should().NotBeNull();
		found!.Value.Path.Should().Be(dll);
		found.Value.Reader.HasSymbols.Should().BeTrue();
		found.Value.Reader.Dispose();
	}

	[Fact]
	public void ModuleFile_OfAnotherBuildOrMissing_IsNotUsed()
	{
		Emit(_root, Path.Combine(_root, "Program.cs"));

		ModuleMetadataReader.TryLoadMatchingModuleFile(_root, "target", () => Guid.NewGuid()).Should().BeNull();
		ModuleMetadataReader.TryLoadMatchingModuleFile(_root, "target", () => null).Should().BeNull();
		ModuleMetadataReader.TryLoadMatchingModuleFile(_root, "other", () => throw new InvalidOperationException("There is no file to compare")).Should().BeNull();
		ModuleMetadataReader.TryLoadMatchingModuleFile(_root, "", () => null).Should().BeNull();
	}

	private static Guid AssemblyMvid(string path)
	{
		using var metadata = ModuleMetadata.CreateFromFile(path);
		return metadata.GetModuleVersionId();
	}

	private static string Emit(string directory, string sourcePath)
	{
		File.WriteAllText(sourcePath, Source);
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
		var compilation = CSharpCompilation.Create("target",
			[CSharpSyntaxTree.ParseText(SourceText.From(Source, Encoding.UTF8), path: sourcePath)], references,
			new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Debug));
		var dll = Path.Combine(directory, "target.dll");
		using var pe = File.Create(dll);
		using var pdb = File.Create(Path.Combine(directory, "target.pdb"));
		// Only the PDB's name: the full path would let the debugger find it from the copy that has none beside it
		compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: "target.pdb")).Success.Should().BeTrue();
		return dll;
	}
}
