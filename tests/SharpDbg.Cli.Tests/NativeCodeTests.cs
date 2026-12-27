using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.Infrastructure.Debugger;
using SharpDbg.Infrastructure.Debugger.MixedMode;
using SharpDbg.Infrastructure.Debugger.WindowsPdb;

namespace SharpDbg.Cli.Tests;

/// <summary>
/// What mixed mode shows of C++ code, read from the sample library (see <see cref="WindowsPdbTests"/>) and a made-up stack, on every
/// system. Only the events of a running program need Windows
/// </summary>
public sealed class NativeCodeTests : IDisposable
{
	private const ulong Base = 0x7ff600000000, Stack = 0x100000;
	private readonly string _folder = Directory.CreateTempSubdirectory("sharpdbg-native-code").FullName;
	private readonly NativeModule _module;
	private readonly byte[] _image, _stack = new byte[0x100];

	public NativeCodeTests()
	{
		ZipFile.ExtractToDirectory(Path.JoinFromGitRoot("tests", "CppCliSample", "Sample.zip"), _folder);
		var library = Path.Combine(_folder, "Lib.dll");
		_module = new NativeModule(library, Base);
		// The library as Windows loads it
		_image = new byte[_module.Size];
		using var pe = new PEReader(File.OpenRead(library));
		foreach (var section in pe.PEHeaders.SectionHeaders) pe.GetSectionData(section.VirtualAddress).GetContent().AsSpan().CopyTo(_image.AsSpan(section.VirtualAddress));
		File.ReadAllBytes(library).AsSpan(0, pe.PEHeaders.PEHeader!.SizeOfHeaders).CopyTo(_image);
	}

	public void Dispose() => Directory.Delete(_folder, recursive: true);

	private bool Read(ulong address, Span<byte> data)
	{
		var (source, start) = address >= Base ? (_image, Base) : (_stack, Stack);
		if (address < start || address - start + (ulong)data.Length > (ulong)source.Length) return false;
		source.AsSpan((int)(address - start), data.Length).CopyTo(data);
		return true;
	}

	private NativeFrame StopInNativeSquare(uint offset)
	{
		var context = new NativeContext { Rip = Base + offset, Rsp = Stack };
		BinaryPrimitives.WriteInt32LittleEndian(_stack, 49);
		BinaryPrimitives.WriteInt32LittleEndian(_stack.AsSpan(32), 7);
		return new NativeFrame(_module, _module.FindProcedure(context.Rip), context, IsTop: true);
	}

	[Fact]
	public void ALineOfCppIsFoundBehindTheProlog()
	{
		var source = _module.Resolve(@"D:\elsewhere\Lib\Lib.cpp", 8)!.Value;
		source.Line.Should().Be(8);
		source.Addresses.Should().Equal(Base + 0x23a4);
		// The opening brace covers the prolog, where the parameters have no places yet
		_module.Resolve(@"D:\elsewhere\Lib\Lib.cpp", 6)!.Value.Addresses.Should().Equal(Base + 0x2398);
		_module.Resolve(@"D:\elsewhere\Other.cpp", 8).Should().BeNull();
	}

	[Fact]
	public void AStepIntoAFunctionStopsAtALine()
	{
		_module.Procedures.Where(procedure => procedure.HasLines && procedure.LineAt((uint)(_module.GetEntry(procedure) - Base)) is not { Line.IsHidden: false })
			.Select(procedure => procedure.Name).Should().BeEmpty();

		// The compiler can put checks of its own behind the prolog, which have no line
		var checkedFunction = new NativeProcedure { Name = "checked", Start = 0x100, End = 0x200, BodyStart = 0x120, Scope = new NativeScope() };
		checkedFunction.Lines.AddRange([new(0x100, "a.cpp", 10, false), new(0x118, "a.cpp", 0, true), new(0x130, "a.cpp", 11, false), new(0x140, "a.cpp", 12, false)]);
		_module.GetEntry(checkedFunction).Should().Be(Base + 0x130);
	}

	[Fact]
	public void VariablesAndExpressionsOfAFunction()
	{
		var frame = StopInNativeSquare(0x23a4);
		frame.Line!.Value.Line.Should().Be(8);
		var reader = new NativeValueReader(Read);
		frame.Variables.Select(variable => $"{variable.Name} = {reader.Format(variable.Value!)} ({variable.Value!.Type.Name})").Should().BeEquivalentTo("value = 7 (int)", "result = 49 (int)");
		reader.Format(reader.Evaluate("result", Find)).Should().Be("49");
		var evaluate = () => reader.Evaluate("nothing", Find);
		evaluate.Should().Throw<FormatException>().WithMessage("*'nothing'*");

		NativeValue? Find(string name) => frame.Variables.FirstOrDefault(variable => variable.Name == name).Value;
	}

	// In the prolog, in the body and at the return: each place finds the caller in another way
	[Theory]
	[InlineData(0x2390, 0)]
	[InlineData(0x2398, 24)]
	[InlineData(0x23a4, 24)]
	[InlineData(0x23ab, 0)]
	public void TheCallerOfAFunctionIsFound(uint offset, int returnAddressAt)
	{
		const ulong caller = Base + 0x4321;
		BinaryPrimitives.WriteUInt64LittleEndian(_stack.AsSpan(returnAddressAt), caller);
		var context = new NativeContext { Rip = Base + offset, Rsp = Stack };
		new NativeUnwinder(Read).TryUnwind(context, Base).Should().BeTrue();
		context.Rip.Should().Be(caller);
		context.Rsp.Should().Be(Stack + (ulong)returnAddressAt + 8);
	}

	[Fact]
	public void PrecompiledIlIsNotNativeCode()
	{
		// The runtime's own libraries are compiled ahead, and so is a program with PublishReadyToRun
		using var module = ModuleMetadataReader.TryLoad(typeof(object).Assembly.Location)!;
		module.HasNativeCode.Should().BeFalse();
	}

	[Fact]
	public void NativeFunctionsThatAStatementCalls()
	{
		using var module = ModuleMetadataReader.TryLoad(Path.Combine(_folder, "Lib.dll"))!;
		var source = module.GetSourceFiles().Single(path => path.EndsWith("Lib.cpp", StringComparison.OrdinalIgnoreCase));
		// int square = native_square(value);
		var breakpoint = module.ResolveBreakpoint(module.FindDocument(source)!.Value, 46)!;
		var callees = module.GetNativeCallees(breakpoint.MethodToken, breakpoint.ILOffset, breakpoint.ILOffset + 16);
		callees.Should().ContainSingle(callee => callee.Name.EndsWith("native_square"));
	}
}
