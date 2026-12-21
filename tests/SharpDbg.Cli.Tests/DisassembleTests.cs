using System.Globalization;
using System.Runtime.InteropServices;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Gee.External.Capstone;
using Gee.External.Capstone.X86;
using SharpDbg.Application;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class DisassembleTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string FilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClass.cs");

	[Fact]
	public async Task TheMethodAroundAFrame_IsDisassembled_WithItsSourceLines()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest([15], FilePath).WithConfigurationDoneRequest().WithOptionalResumeRuntime(debuggee.Id, true);
		var threadId = (await host.WaitForStoppedEvent()).ThreadId!.Value;
		using var assertionScope = new AssertionScope();

		var frames = host.SendRequestSync(new StackTraceArguments { ThreadId = threadId }).StackFrames;
		var reference = frames[0].InstructionPointerReference!;
		reference.Should().StartWith("0x");
		((int)frames[0].AdditionalProperties!["methodToken"]! >> 24, (int)frames[0].AdditionalProperties!["ilOffset"]!).Should().Be((6, 38));

		const int before = 400;
		var instructions = host.SendRequestSync(new DisassembleArguments { MemoryReference = reference, InstructionOffset = -before, InstructionCount = 1000 }).Instructions;
		foreach (var i in instructions.Where(i => IsValid(i))) testOutputHelper.WriteLine($"{i.Address} {i.InstructionBytes,-20} {i.Instruction,-50} {i.Line} {i.Location?.Name} {i.Symbol}");
		instructions.Should().HaveCount(1000);
		instructions[before].Address.Should().Be(reference);
		// The breakpoint is on the line, whose code the debugger has not changed to anything visible
		(instructions[before].Line, IsValid(instructions[before])).Should().Be((15, true));

		var valid = instructions.Where(IsValid).ToList();
		IsValid(instructions[0]).Should().BeFalse("the method has fewer than 400 instructions before the frame's");
		IsValid(instructions[^1]).Should().BeFalse();
		(valid[0].Symbol!.Contains("MyMethod"), valid.Count(i => i.Symbol is not null)).Should().Be((true, 1));
		valid.Where(i => i.Line is not null).Select(i => i.Line!.Value).Distinct().Should().Contain([10, 11, 15, 21, 23]);
		valid.Where(i => i.Location is not null).Should().ContainSingle().Which.Location!.Path.Should().Be(FilePath);
		var isArm64 = RuntimeInformation.ProcessArchitecture is Architecture.Arm64;
		valid.Should().Contain(i => i.Instruction.StartsWith("ret")).And.Contain(i => i.Instruction.StartsWith(isArm64 ? "blr" : "call"));
		// One after the other
		for (var i = 1; i < valid.Count; i++) Address(valid[i]).Should().Be(Address(valid[i - 1]) + (ulong)valid[i - 1].InstructionBytes!.Length / 2);
		instructions.Select(Address).Should().BeInAscendingOrder();

		// Part of it is the same
		host.SendRequestSync(new DisassembleArguments { MemoryReference = reference, InstructionOffset = -2, InstructionCount = 5 }).Instructions.Select(i => i.Instruction)
			.Should().Equal(instructions.Skip(before - 2).Take(5).Select(i => i.Instruction));
		// The caller's method is another one
		host.SendRequestSync(new DisassembleArguments { MemoryReference = frames[1].InstructionPointerReference!, InstructionOffset = -1000, InstructionCount = 1000 }).Instructions
			.Should().ContainSingle(i => i.Symbol != null).Which.Symbol.Should().Contain("Main");
		host.SendRequestSync(new DisassembleArguments { MemoryReference = "0x10", InstructionCount = 3 }).Instructions.Should().HaveCount(3).And.OnlyContain(i => IsValid(i) == false);
	}

	[Fact]
	public void LongX64Code_IsDecoded_AcrossTheWindows()
	{
		// mov rax, imm64: ten bytes, which do not divide a window's 4096
		byte[] instruction = [0x48, 0xB8, 1, 2, 3, 4, 5, 6, 7, 8];
		// Then a byte that is no instruction in 64-bit code, and one more
		byte[] code = [.. Enumerable.Repeat(instruction, 1000).SelectMany(i => i), 0x06, .. instruction];
		using var disassembler = CapstoneDisassembler.CreateX86Disassembler(X86DisassembleMode.LittleEndian | X86DisassembleMode.Bit64);
		var result = new List<Disassembler.Instruction>();

		Disassembler.Decode(disassembler, 0x1000, code, 0, result);

		result.Should().HaveCount(1002);
		result.Where((_, i) => i is not 1000).Should().OnlyContain(i => i.Text == "movabs rax, 0x807060504030201");
		result[1000].Text.Should().BeNull();
	}

	private static bool IsValid(DisassembledInstruction instruction) => instruction.PresentationHint != DisassembledInstruction.PresentationHintValue.Invalid;
	private static ulong Address(DisassembledInstruction instruction) => ulong.Parse(instruction.Address.AsSpan(2), NumberStyles.AllowHexSpecifier);
}
