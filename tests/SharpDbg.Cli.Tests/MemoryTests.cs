using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class MemoryTests(ITestOutputHelper testOutputHelper)
{
	private const int CreatedLine = 29;
	private const int VectorLine = 13;
	// The method table and the length come before an array's elements
	private static readonly int ArrayData = IntPtr.Size * 2;

	[Fact]
	public async Task MemoryAndRegisters_AreReadAndWritten()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest([CreatedLine], Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ObjectIdsClass.cs")).WithConfigurationDoneRequest().WithOptionalResumeRuntime(debuggee.Id, true);
		using var assertionScope = new AssertionScope();

		var threadId = (await host.WaitForStoppedEvent()).ThreadId!.Value;
		var frames = host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames;
		var frameId = frames[0].Id;

		// An object's reference is where the object is, both as a variable and as the result of an expression
		host.WithScopesRequest(frameId, out var scopes).WithVariablesRequest(scopes.Scopes.Single().VariablesReference, out var variables);
		var numbers = host.Evaluate(frameId, "numbers").MemoryReference!;
		variables.Single(variable => variable.Name == "numbers").MemoryReference.Should().Be(numbers);
		Ints(Read(host, numbers, ArrayData, 12)).Should().Equal(1, 2, 3);
		Read(host, numbers, IntPtr.Size, 4).Should().Equal(3, 0, 0, 0);

		var fortyTwo = Convert.ToBase64String([42, 0, 0, 0]);
		host.SendRequestSync(new WriteMemoryArguments { MemoryReference = numbers, Offset = ArrayData + 4, Data = fortyTwo }).BytesWritten.Should().Be(4);
		host.Evaluate(frameId, "numbers[1]").Result.Should().Be("42");

		var unreadable = host.SendRequestSync(new ReadMemoryArguments { MemoryReference = "0x10", Count = 16 });
		(unreadable.Address, unreadable.Data, unreadable.UnreadableBytes).Should().Be(("0x10", "", 16));
		(host.SendRequest(new WriteMemoryArguments { MemoryReference = "0x10", Data = fortyTwo }) is DapError).Should().BeTrue("nothing is there");
		(host.SendRequest(new ReadMemoryArguments { MemoryReference = "numbers", Count = 16 }) is DapError).Should().BeTrue("it is no address");
		(host.SendRequest(new ReadMemoryArguments { MemoryReference = numbers, Count = int.MaxValue }) is DapError).Should().BeTrue("it is too much");

		// Only for a client that asks; each frame has its own stack pointer
		var (top, caller) = (Registers(host, frameId), Registers(host, frames[1].Id));
		top.Should().ContainKeys(IntPtr.Size is 8 && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is System.Runtime.InteropServices.Architecture.Arm64 ? ["PC", "SP", "FP", "X0", "X28", "LR"] : ["RIP", "RSP", "RBP", "RAX", "R15"]);
		var stackPointer = top.Keys.Single(name => name is "SP" or "RSP");
		caller[stackPointer].Should().BeGreaterThan(top[stackPointer]);
		Read(host, "0x" + top[stackPointer].ToString("X"), 0, 32).Should().HaveCount(32);
	}

	[Fact]
	public async Task VectorRegisters_AreThoseOfTheTopFrame()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest([VectorLine], Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "VectorRegistersClass.cs")).WithConfigurationDoneRequest().WithOptionalResumeRuntime(debuggee.Id, true);
		using var assertionScope = new AssertionScope();

		var threadId = (await host.WaitForStoppedEvent()).ThreadId!.Value;
		var frames = host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames;
		var (top, caller) = (Registers(host, frames[0].Id), Registers(host, frames[1].Id));

		var isArm = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is System.Runtime.InteropServices.Architecture.Arm64;
		var (first, last, control) = isArm ? ("V0", "V31", "FPCR") : ("XMM0", "XMM15", "MXCSR");
		top.Should().ContainKeys(first, last, control);
		BitConverter.UInt64BitsToDouble((ulong)top[first]).Should().Be(1.5);
		if (isArm is false) top[control].Should().Be(0x1F80, "it is the default");
		caller.Should().NotContainKeys(first, last, control);
	}

	private static Dictionary<string, UInt128> Registers(DebugProtocolHost host, int frameId)
	{
		var scope = host.SendRequestSync(new ScopesArguments { FrameId = frameId, AdditionalProperties = new JsonObject { ["registers"] = true } }).Scopes.Last();
		scope.PresentationHint.Should().Be(Scope.PresentationHintValue.Registers);
		host.WithVariablesRequest(scope.VariablesReference, out var registers);
		return registers.ToDictionary(register => register.Name, register => UInt128.Parse(register.Value.AsSpan(2), NumberStyles.AllowHexSpecifier));
	}

	private static byte[] Read(DebugProtocolHost host, string reference, int offset, int count) =>
		Convert.FromBase64String(host.SendRequestSync(new ReadMemoryArguments { MemoryReference = reference, Offset = offset, Count = count }).Data!);

	private static IEnumerable<int> Ints(byte[] data) => data.Chunk(4).Select(bytes => BinaryPrimitives.ReadInt32LittleEndian(bytes));
}
