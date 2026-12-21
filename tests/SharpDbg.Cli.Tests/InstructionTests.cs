using System.Globalization;
using AwesomeAssertions;
using SharpDbg.Application;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

/// <summary>Steps of one machine instruction, and breakpoints on one</summary>
public class InstructionTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string FilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClass.cs");

	[Fact]
	public async Task Steps_GoFromInstructionToInstruction_AndIntoAndOutOfACall()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		// Line 20 calls AnotherClass.MyStaticMethod
		var threadId = await StopAtLine(host, debuggee.Id, 20);
		var method = Disassemble(host, Top(host, threadId));

		var visited = new List<ulong>();
		StackFrame frame;
		while ((frame = Top(host, threadId)).Line is 20)
		{
			visited.Add(Address(frame));
			visited.Count.Should().BeLessThan(50);
			host.SendRequestSync(new NextArguments { ThreadId = threadId, Granularity = SteppingGranularity.Instruction });
			(await host.WaitForStoppedEvent()).Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		}
		frame.Name.Should().Contain("MyMethod", "a step over a call stays in the method");
		visited.Append(Address(frame)).Should().OnlyHaveUniqueItems().And.BeSubsetOf(method);
		visited.Should().HaveCountGreaterThan(1);

		// The next iteration of the program's loop: into the call this time
		host.WithContinueRequest(threadId);
		await host.WaitForStoppedEvent();
		var callerFrames = 0;
		for (var steps = 0; (frame = Top(host, threadId)).Name.Contains("MyMethod"); steps++)
		{
			steps.Should().BeLessThan(50);
			callerFrames = host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames.Count;
			host.SendRequestSync(new StepInArguments { ThreadId = threadId, Granularity = SteppingGranularity.Instruction });
			(await host.WaitForStoppedEvent()).Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		}
		frame.Name.Should().Contain("MyStaticMethod");
		host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames.Should().HaveCount(callerFrames + 1);
		var callee = Disassemble(host, frame);
		callee[0].Should().Be(Address(frame), "the step ends on the first instruction, before the prolog");

		host.WithStepOutRequest(threadId);
		await host.WaitForStoppedEvent();
		(Top(host, threadId) is { Line: 20 } back && back.Name.Contains("MyMethod")).Should().BeTrue();

		// Line 15 calls Console.WriteLine, which is not the user's code
		host.WithBreakpointsRequest([15], FilePath).WithContinueRequest(threadId);
		await host.WaitForStoppedEvent();
		for (var steps = 0; (frame = Top(host, threadId)).Line is 15; steps++)
		{
			steps.Should().BeLessThan(100);
			host.SendRequestSync(new StepInArguments { ThreadId = threadId, Granularity = SteppingGranularity.Instruction });
			await host.WaitForStoppedEvent();
			method.Should().Contain(Address(Top(host, threadId)), "a step into a framework method goes on behind the call");
		}
		frame.Line.Should().Be(16);
	}

	[Fact]
	public async Task ABreakpointOnAnInstruction_StopsThere_AndOnce()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		var threadId = await StopAtLine(host, debuggee.Id, 15);
		var method = Disassemble(host, Top(host, threadId));
		var current = Address(Top(host, threadId));
		var next = method[method.IndexOf(current) + 1];
		host.WithBreakpointsRequest([], FilePath);

		// By an address and an offset from it, inside an instruction, and in no method
		var breakpoints = SetBreakpoints(host, new InstructionBreakpoint { InstructionReference = Hex(current), Offset = (long)(next - current) },
			new InstructionBreakpoint { InstructionReference = Hex(next - 1) }, new InstructionBreakpoint { InstructionReference = "0x10" });
		breakpoints.Select(b => b.Verified).Should().Equal(true, false, false);
		breakpoints[0].InstructionReference.Should().Be(Hex(next));
		breakpoints[1].Message.Should().Contain("No instruction starts");

		await ContinueTo(next, breakpoints[0].Id);
		// On the next iteration as well, and with the same identity when the client sends it again
		SetBreakpoints(host, new InstructionBreakpoint { InstructionReference = Hex(next) })[0].Id.Should().Be(breakpoints[0].Id);
		await ContinueTo(next, breakpoints[0].Id);

		// On the first instruction of a line that has a breakpoint too: one stop, then the next iteration's
		host.WithBreakpointsRequest([15], FilePath);
		var first = SetBreakpoints(host, new InstructionBreakpoint { InstructionReference = Hex(current) })[0];
		first.Verified.Should().BeTrue();
		for (var iteration = 0; iteration < 2; iteration++)
		{
			await ContinueTo(current, null);
			host.SendRequestSync(new NextArguments { ThreadId = threadId });
			await host.WaitForStoppedEvent();
			Top(host, threadId).Line.Should().Be(16, "the second breakpoint at the address does not stop again");
		}

		// Without a step in between, each iteration stops once, and none is missed
		host.WithBreakpointsRequest(FilePath, [new SharpDbgBreakpointRequest(15), new SharpDbgBreakpointRequest(16, LogMessage: "iteration")], out var both);
		await ContinueTo(current, null);
		both.Breakpoints.Should().OnlyContain(b => b.Verified);
		var iterations = Iterations();
		for (var iteration = 1; iteration <= 2; iteration++)
		{
			await ContinueTo(current, null);
			Iterations().Should().Be(iterations + iteration);
		}

		// A condition can be changed while the program is elsewhere, and an empty one is none
		first = SetBreakpoints(host, new InstructionBreakpoint { InstructionReference = Hex(current), Condition = "" })[0];
		host.WithBreakpointsRequest([], FilePath);
		await ContinueTo(current, first.Id);
		var running = SetBreakpoints(host, new InstructionBreakpoint { InstructionReference = Hex(current), Condition = "false" })[0];
		running.Verified.Should().BeTrue();
		host.WithContinueRequest(threadId);
		running = SetBreakpoints(host, new InstructionBreakpoint { InstructionReference = Hex(current), Condition = "true" })[0];
		running.Verified.Should().BeTrue();
		var conditional = await host.WaitForStoppedEvent();
		conditional.HitBreakpointIds.Should().Equal(running.Id!.Value);
		host.WithBreakpointsRequest([15], FilePath);

		int Iterations() => host.ReceivedEvents.OfType<OutputEvent>().Count(e => e.Output.Contains("iteration"));

		// Removed: only the line's is left
		SetBreakpoints(host).Should().BeEmpty();
		await ContinueTo(current, null);

		async Task ContinueTo(ulong address, int? breakpointId)
		{
			host.WithContinueRequest(threadId);
			var stopped = await host.WaitForStoppedEvent();
			stopped.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
			if (breakpointId is not null) stopped.HitBreakpointIds.Should().Equal(breakpointId.Value);
			Address(Top(host, threadId)).Should().Be(address);
		}
	}

	private static async Task<int> StopAtLine(DebugProtocolHost host, int processId, int line)
	{
		await host.WithInitializeRequest().WithAttachRequest(processId).WaitForInitializedEvent();
		host.WithBreakpointsRequest([line], FilePath).WithConfigurationDoneRequest().WithOptionalResumeRuntime(processId, true);
		return (await host.WaitForStoppedEvent()).ThreadId!.Value;
	}

	private static IReadOnlyList<Breakpoint> SetBreakpoints(DebugProtocolHost host, params InstructionBreakpoint[] breakpoints) =>
		host.SendRequestSync(new SetInstructionBreakpointsArguments { Breakpoints = breakpoints }).Breakpoints;

	private static StackFrame Top(DebugProtocolHost host, int threadId) => host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames[0];

	private static List<ulong> Disassemble(DebugProtocolHost host, StackFrame frame) =>
		host.SendRequestSync(new DisassembleArguments { MemoryReference = frame.InstructionPointerReference!, InstructionOffset = -500, InstructionCount = 1500 }).Instructions
			.Where(i => i.PresentationHint != DisassembledInstruction.PresentationHintValue.Invalid).Select(i => Parse(i.Address)).ToList();

	private static ulong Address(StackFrame frame) => Parse(frame.InstructionPointerReference!);
	private static ulong Parse(string address) => ulong.Parse(address.AsSpan(2), NumberStyles.AllowHexSpecifier);
	private static string Hex(ulong address) => $"0x{address:X}";
}
