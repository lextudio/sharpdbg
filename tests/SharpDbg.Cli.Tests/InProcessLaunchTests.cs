using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using AwesomeAssertions;
using ICorDebugSharp;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;
using Thread = System.Threading.Thread;

namespace SharpDbg.Cli.Tests;

// The program runs in a second CoreCLR inside the test's own process, as OpenDevelop runs it on the iPad
public class InProcessLaunchTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string Source = Path.JoinFromGitRoot("tests", "TopLevelStatementsConsoleApp", "Program.cs");
	private static readonly string Program = Path.JoinFromGitRoot("artifacts", "bin", "TopLevelStatementsConsoleApp", "debug", "TopLevelStatementsConsoleApp.dll");

	// One test, as the second runtime starts only once in a process
	[Fact]
	public async Task Launch_InThisProcess_StopsRunsToTheEndAndIsTerminated()
	{
		if (OperatingSystem.IsMacOS() is false) Assert.Skip("The test prepares the second runtime as macOS needs it");
		using var runtime = new SecondRuntime();

		var program = new InProcessProgram(runtime);
		var (host, adapter, stoppedThreadId) = await StopAtBreakpoint(program);
		using (adapter)
		using (host)
		{
			host.WithContinueRequest();
			(await host.WaitForEvent<ExitedEvent>()).ExitCode.Should().Be(0);
			await host.WaitForEvent<TerminatedEvent>();
			program.IsKilled.Should().BeFalse();
		}

		program = new InProcessProgram(runtime);
		(host, adapter, stoppedThreadId) = await StopAtBreakpoint(program);
		using (adapter)
		using (host)
		{
			// It waits for the finalizer's thread, which is suspended like all others unless the program wants it to run. It is the first one of the runtime
			program.ThreadBesideEvaluation = host.SendRequestSync(new ThreadsArguments()).Threads.Min(thread => thread.Id);
			host.Evaluate(host.GetTopStackFrame(stoppedThreadId).Id, "System.GC.WaitForPendingFinalizers()").Result.Should().NotStartWith("error");
			host.SendRequestSync(new DisconnectArguments { TerminateDebuggee = true });
			program.IsKilled.Should().BeTrue("the end of its process would be the end of the debugger");
			await program.Exit.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
		}
	}

	[Fact]
	public async Task Launch_InThisProcess_KillsAProgramItCannotAttachTo()
	{
		var program = new InProcessProgram(null);
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper, (_, _) => program);
		using var _ = adapter;
		using var __ = host;
		await host.WithInitializeRequest().WithLaunchRequest(Program, stopAtEntry: false, justMyCode: true).WaitForInitializedEvent();

		var configurationDone = () => host.WithConfigurationDoneRequest();

		configurationDone.Should().Throw<Exception>().WithMessage("*No runtime*");
		program.IsKilled.Should().BeTrue();
	}

	private async Task<(DebugProtocolHost, IDisposable, int)> StopAtBreakpoint(InProcessProgram program)
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper, (launchInfo, _) =>
		{
			launchInfo.Arguments.Should().Equal(Program);
			return program;
		});
		await host.WithInitializeRequest().WithLaunchRequest(Program, stopAtEntry: false, justMyCode: true).WaitForInitializedEvent();
		host.WithBreakpointsRequest(4, Source).WithConfigurationDoneRequest();
		var stopped = await host.WaitForStoppedEvent();
		stopped.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
		host.Evaluate(host.GetTopStackFrame(stopped.ThreadId!.Value).Id, "test + 1").Result.Should().Be("6");
		return (host, adapter, stopped.ThreadId!.Value);
	}

	private sealed class InProcessProgram(SecondRuntime? runtime) : IInProcessProgram
	{
		private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public bool IsKilled { get; private set; }
		public int? ThreadBesideEvaluation { get; set; }
		public Task<int> Exit => _exit.Task;
		public ICorDebug CreateCorDebug() => runtime?.CreateCorDebug() ?? throw new InvalidOperationException("No runtime");
		public void Start() => new Thread(() => _exit.SetResult(runtime!.Run(Program))) { IsBackground = true }.Start();
		public void Kill() => IsKilled = true;
	}

	// Its native libraries are copies, as a library is loaded only once, and the runtime wants its core library beside it
	private sealed unsafe class SecondRuntime : IDisposable
	{
		private static readonly string Framework = RuntimeEnvironment.GetRuntimeDirectory();
		private readonly string _folder = Directory.CreateTempSubdirectory("sharpdbg-runtime-").FullName;
		private readonly nint _library;
		private nint _host;
		private uint _domain;

		public SecondRuntime()
		{
			foreach (var file in Directory.GetFiles(Framework, "lib*.dylib").Append(typeof(object).Assembly.Location)) File.Copy(file, Path.Join(_folder, Path.GetFileName(file)));
			_library = NativeLibrary.Load(Path.Join(_folder, "libcoreclr.dylib"));
			var hResult = 0;
			// Not on a thread of the test's runtime pool: the second runtime takes the thread for its main one
			var thread = new Thread(() => hResult = Initialize()) { IsBackground = true };
			thread.Start();
			thread.Join();
			Marshal.ThrowExceptionForHR(hResult);
		}

		private int Initialize()
		{
			var names = stackalloc nint[] { Utf8("TRUSTED_PLATFORM_ASSEMBLIES"), Utf8("NATIVE_DLL_SEARCH_DIRECTORIES") };
			var values = stackalloc nint[] { Utf8(string.Join(':', Directory.GetFiles(Framework, "*.dll").Prepend(Path.Join(_folder, "System.Private.CoreLib.dll")))), Utf8(_folder) };
			nint host;
			uint domain;
			var hResult = ((delegate* unmanaged<nint, nint, int, nint*, nint*, nint*, uint*, int>)NativeLibrary.GetExport(_library, "coreclr_initialize"))
				(Utf8(Program), Utf8("second"), 2, names, values, &host, &domain);
			(_host, _domain) = (host, domain);
			return hResult;
		}

		public int Run(string program)
		{
			uint exitCode;
			Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, uint, int, nint*, nint, uint*, int>)NativeLibrary.GetExport(_library, "coreclr_execute_assembly"))
				(_host, _domain, 0, null, Utf8(program), &exitCode));
			return (int)exitCode;
		}

		public ICorDebug CreateCorDebug()
		{
			var debugger = NativeLibrary.Load(Path.Join(_folder, "libmscordbi.dylib"));
			// It has the PAL of its own runtime, which this starts
			((delegate* unmanaged<nint, uint, nint, int>)NativeLibrary.GetExport(debugger, "DllMain"))(0, 1, 0).Should().NotBe(0);
			dladdr(NativeLibrary.GetExport(_library, "coreclr_initialize"), out var place).Should().NotBe(0);
			nint corDebug;
			fixed (char* dataAccess = Path.Join(_folder, "libmscordaccore.dylib"))
			{
				Marshal.ThrowExceptionForHR(((delegate* unmanaged<int, uint, nint, char*, nint, nint*, int>)NativeLibrary.GetExport(debugger, "CoreCLRCreateCordbObject3"))
					(3, (uint)Environment.ProcessId, 0, dataAccess, place.LibraryAddress, &corDebug));
			}
			return ComInterfaceMarshaller<ICorDebug>.ConvertToManaged((void*)corDebug)!;
		}

		private static nint Utf8(string text) => Marshal.StringToCoTaskMemUTF8(text);

		[DllImport("libSystem.dylib")]
		private static extern int dladdr(nint address, out Place place);

		[StructLayout(LayoutKind.Sequential)]
		private struct Place
		{
			public nint LibraryName, LibraryAddress, SymbolName, SymbolAddress;
		}

		public void Dispose() => Directory.Delete(_folder, recursive: true);
	}
}
