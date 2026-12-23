using System.Diagnostics;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Microsoft.Diagnostics.NETCore.Client;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class DumpTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string DebuggeeDirectory = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug");

	[Fact]
	public async Task ACrashDump_ShowsTheException_TheStack_AndTheVariables()
	{
		using var directory = new TemporaryDirectory();
		var (dump, processId) = await CrashAsync(DebuggeeDirectory, directory.Path);
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var stopped = await OpenAsync(host, new JsonObject { ["dumpPath"] = dump });
		using var assertionScope = new AssertionScope();

		host.ReceivedEvents.OfType<ProcessEvent>().Single().SystemProcessId.Should().Be(processId);
		stopped.Reason.Should().Be(StoppedEvent.ReasonValue.Exception);
		var threadId = stopped.ThreadId!.Value;
		var exception = host.SendRequestSync(new ExceptionInfoArguments { ThreadId = threadId });
		exception.ExceptionId.Should().Be("CLR/System.InvalidOperationException");
		exception.Details!.Message.Should().Be("Failed after 6");
		exception.Details.InnerException!.Single().Message.Should().Be("inner");

		var frames = host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames;
		foreach (var frame in frames) testOutputHelper.WriteLine($"{frame.Name} {frame.Source?.Path}:{frame.Line}");
		var process = frames.First(frame => frame.Name.Contains("CrashClass.Process"));
		(Path.GetFileName(process.Source?.Path), process.Line).Should().Be(("CrashClass.cs", 23));
		frames.Select(frame => frame.Name).Should().Contain(name => name.Contains("CrashClass.Run")).And.Contain(name => name.Contains("Program.Main"));

		host.WithScopesRequest(process.Id, out var scopes).WithVariablesRequest(scopes.Scopes.First().VariablesReference, out var variables);
		foreach (var variable in variables) testOutputHelper.WriteLine($"{variable.Name} = {variable.Value}");
		variables.Single(v => v.Name == "sum").Value.Should().Be("6");
		var order = variables.Single(v => v.Name == "order");
		order.Value.Should().Be("Order 42");
		host.WithVariablesRequest(order.VariablesReference, out var members).WithVariablesRequest(variables.Single(v => v.Name == "numbers").VariablesReference, out var numbers);
		foreach (var member in members) testOutputHelper.WriteLine($"  {member.Name} = {member.Value}");
		members.Single(v => v.Name == "Customer").Value.Should().Be("\"Ada\"");
		members.Single(v => v.Name == "Computed").Value.Should().Be("The code of a dump cannot be run.");
		numbers.Select(v => v.Value).Should().Equal("1", "2", "3");

		host.SendRequestSync(new EvaluateArguments { Expression = "sum + numbers.Length + order.Id", FrameId = process.Id }).Result.Should().Be("51");
		host.SendRequestSync(new EvaluateArguments { Expression = "$exception.Message", FrameId = process.Id }).Result.Should().Contain("cannot be run");
		host.SendRequestSync(new EvaluateArguments { Expression = "order.Customer.Length", FrameId = process.Id }).Result.Should().Contain("cannot be run");
		host.SendRequestSync(new EvaluateArguments { Expression = "StaticText", FrameId = process.Id }).Result.Should().Be("\"static text\"");
		host.SendRequestSync(new EvaluateArguments { Expression = "order.Computed", FrameId = process.Id }).Result.Should().Contain("cannot be run");

		var threads = host.SendRequestSync(new ThreadsArguments()).Threads;
		var worker = threads.Single(thread => thread.Name == "Worker");
		var waiting = host.SendRequestSync(new StackTraceArguments { ThreadId = worker.Id }).StackFrames;
		waiting.Should().Contain(frame => frame.Name.Contains("CrashClass.Wait"));
		// Decompiled, which also needs the user code that called it
		var sleep = host.SendRequestSync(new ResolveStackFrameArguments { StackFrameId = waiting.First(frame => frame.Name.Contains("Thread.Sleep")).Id }).StackFrame;
		sleep.Line.Should().BePositive();
		sleep.DecompiledSourceInfo!.CallingUserCodeAssemblyPath.Should().EndWith("DebuggableConsoleApp.dll");
		host.SendRequestSync(new StackTraceArguments { ThreadId = worker.Id }).StackFrames.Should().HaveSameCount(waiting);
		host.SendRequestSync(new DisassembleArguments { MemoryReference = process.InstructionPointerReference!, InstructionCount = 1 }).Instructions.Should().NotContain(i => i.PresentationHint == DisassembledInstruction.PresentationHintValue.Invalid);

		var resume = () => host.SendRequestSync(new ContinueArguments { ThreadId = threadId });
		resume.Should().Throw<Exception>().WithMessage("*dump cannot be resumed*");
		host.WithBreakpointsRequest([15], Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClass.cs"));
	}

	[Fact]
	public async Task AModuleThatWasReplaced_IsOnlyUsed_FromWhereItsOwnFileIs()
	{
		using var directory = new TemporaryDirectory();
		var application = Directory.CreateDirectory(Path.Combine(directory.Path, "app")).FullName;
		foreach (var file in Directory.GetFiles(DebuggeeDirectory, "DebuggableConsoleApp*")) File.Copy(file, Path.Combine(application, Path.GetFileName(file)));
		var (dump, _) = await CrashAsync(application, directory.Path);
		File.Copy(typeof(DumpTests).Assembly.Location, Path.Combine(application, "DebuggableConsoleApp.dll"), overwrite: true);
		using var assertionScope = new AssertionScope();

		foreach (var searchPaths in new[] { new JsonArray(), new JsonArray(DebuggeeDirectory) })
		{
			var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
			using var _ = adapter;
			using var __ = host;
			var isFound = searchPaths.Count > 0;
			var stopped = await OpenAsync(host, new JsonObject { ["dumpPath"] = dump, ["moduleSearchPaths"] = searchPaths });
			var frames = host.SendRequestSync(new StackTraceArguments { ThreadId = stopped.ThreadId!.Value }).StackFrames;
			var process = frames.First(frame => frame.Name.Contains("CrashClass.Process"));
			process.Line.Should().Be(isFound ? 23 : 0);
			frames.Should().Contain(frame => frame.Name.Contains("Program.Main"));

			host.WithScopesRequest(process.Id, out var scopes).WithVariablesRequest(scopes.Scopes.First().VariablesReference, out var variables);
			variables.Select(v => v.Name).Should().Contain("$exception");
			variables.Should().HaveCount(isFound ? 4 : 1);
			var evaluation = host.SendRequestSync(new EvaluateArguments { Expression = "1 + 1", FrameId = process.Id }).Result;
			if (isFound) evaluation.Should().Be("2");
			else evaluation.Should().Contain("DebuggableConsoleApp.dll was not found");
			var instruction = host.SendRequestSync(new DisassembleArguments { MemoryReference = process.InstructionPointerReference!, InstructionCount = 1 }).Instructions.Single();
			(instruction.Instruction.Length > 0, instruction.Line).Should().Be((true, isFound ? 23 : null));
		}
	}

	[Fact]
	public async Task ADumpWithoutAnException_StopsAtTheMainThread()
	{
		using var directory = new TemporaryDirectory();
		var dump = await SaveAsync(directory.Path);
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _1 = adapter;
		using var _2 = host;
		var stopped = await OpenAsync(host, new JsonObject { ["dumpPath"] = dump });

		stopped.Reason.Should().Be(StoppedEvent.ReasonValue.Pause);
		var frames = host.SendRequestSync(new StackTraceArguments { ThreadId = stopped.ThreadId!.Value }).StackFrames;
		foreach (var frame in frames) testOutputHelper.WriteLine($"{frame.Name} {frame.Source?.Path}:{frame.Line}");
		frames.Select(frame => frame.Name).Should().Contain(name => name.Contains("CrashClass.WaitForDump")).And.Contain(name => name.Contains("Program.Main"));
		host.SendRequestSync(new ThreadsArguments()).Threads.Single(thread => thread.Id == stopped.ThreadId).Name.Should().Be("Main Thread");
	}

	[Fact]
	public async Task AFileThatIsNoDump_EndsTheSession_WithAMessage()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		host.WithInitializeRequest().SendRequestSync(new LaunchArguments { AdditionalProperties = new JsonObject { ["dumpPath"] = typeof(DumpTests).Assembly.Location } });
		await host.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();
		await host.WaitForEvent<TerminatedEvent>(_ => true);
		host.ReceivedEvents.OfType<OutputEvent>().Should().Contain(e => e.Output.Contains("could not be opened"));
	}

	private static async Task<StoppedEvent> OpenAsync(DebugProtocolHost host, JsonObject configuration)
	{
		host.WithInitializeRequest().SendRequestSync(new LaunchArguments { AdditionalProperties = configuration });
		await host.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();
		return await host.WaitForEvent<StoppedEvent>(_ => true);
	}

	private static async Task<(string Path, int ProcessId)> CrashAsync(string application, string directory)
	{
		var path = Path.Combine(directory, "crash.dmp");
		var start = new ProcessStartInfo("dotnet", [Path.Combine(application, "DebuggableConsoleApp.dll"), "crash"]) { RedirectStandardError = true, RedirectStandardOutput = true };
		start.Environment["DOTNET_DbgEnableMiniDump"] = "1";
		start.Environment["DOTNET_DbgMiniDumpType"] = "2"; // With the heap
		start.Environment["DOTNET_DbgMiniDumpName"] = path;
		using var process = Process.Start(start)!;
		var output = await Task.WhenAll(process.StandardError.ReadToEndAsync(), process.StandardOutput.ReadToEndAsync());
		await process.WaitForExitAsync();
		File.Exists(path).Should().BeTrue(string.Concat(output));
		return (path, process.Id);
	}

	/// A dump of a program that runs, as the IDE saves one
	private static async Task<string> SaveAsync(string directory)
	{
		var path = Path.Combine(directory, "running.dmp");
		using var process = Process.Start(new ProcessStartInfo("dotnet", [Path.Combine(DebuggeeDirectory, "DebuggableConsoleApp.dll"), "wait"]) { RedirectStandardOutput = true })!;
		try
		{
			while (await process.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken) is { } line && line is not "waiting") { }
			await new DiagnosticsClient(process.Id).WriteDumpAsync(DumpType.WithHeap, path, logDumpGeneration: false, TestContext.Current.CancellationToken);
		}
		finally
		{
			process.Kill();
		}
		return path;
	}

	private sealed class TemporaryDirectory : IDisposable
	{
		public string Path { get; } = Directory.CreateTempSubdirectory("sharpdbg-dump").FullName;

		public void Dispose()
		{
			// Windows keeps the file while the adapter in this process has it mapped
			try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
		}
	}
}
