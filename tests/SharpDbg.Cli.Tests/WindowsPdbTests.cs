using System.IO.Compression;
using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

/// <summary>
/// The Windows PDB of a C++/CLI library, read on every system. <c>tests/CppCliSample/build-sample.ps1</c> made the
/// library, on Windows; Sample.zip holds it with its PDB.
/// </summary>
public sealed class WindowsPdbTests : IDisposable
{
	private readonly string _folder = Directory.CreateTempSubdirectory("sharpdbg-windows-pdb").FullName;
	private string Library => Path.Combine(_folder, "Lib.dll");
	private string Pdb => Path.Combine(_folder, "Lib.pdb");

	public WindowsPdbTests() => ZipFile.ExtractToDirectory(Path.JoinFromGitRoot("tests", "CppCliSample", "Sample.zip"), _folder);
	public void Dispose() => Directory.Delete(_folder, recursive: true);

	[Fact]
	public void BreakpointsLinesAndLocalsOfCppCli()
	{
		using var module = ModuleMetadataReader.TryLoad(Library)!;
		module.HasSymbols.Should().BeTrue();
		module.HasNativeCode.Should().BeTrue();
		var source = module.GetSourceFiles().Single(path => path.EndsWith("Lib.cpp", StringComparison.OrdinalIgnoreCase));

		// int doubled = value * 2; in Counter::Sum
		var breakpoint = module.ResolveBreakpoint(module.FindDocument(source)!.Value, 33)!;
		breakpoint.StartLine.Should().Be(33);
		breakpoint.ILOffset.Should().Be(30);
		module.GetSequencePoints(breakpoint.MethodToken).Select(point => point.StartLine).Should().Equal(29, 30, 31, 33, 34, 35, 37, 38, 40, 41);

		module.GetLocalVariableName(breakpoint.MethodToken, 3, 32).Should().Be("doubled");
		module.GetLocalVariableName(breakpoint.MethodToken, 3, 50).Should().BeNull("the variable's block has ended");
		module.GetLocalVariableName(breakpoint.MethodToken, 1, 50).Should().Be("inner");
	}

	[Fact]
	public void PdbOfAnotherBuildIsNotUsed()
	{
		var bytes = File.ReadAllBytes(Library);
		// The id behind the "RSDS" that names the PDB
		var id = bytes.AsSpan().IndexOf("RSDS"u8) + 4;
		bytes[id]++;
		File.WriteAllBytes(Library, bytes);
		using var module = ModuleMetadataReader.TryLoad(Library)!;
		module.HasSymbols.Should().BeFalse();
	}

	[Theory]
	[InlineData(@"\\server\share\Lib.pdb", true)]
	[InlineData("//server/share/Lib.pdb", true)]
	[InlineData(@"/\server\share\Lib.pdb", true)]
	[InlineData(@"C:\build\Lib.pdb", false)]
	[InlineData("/build/Lib.pdb", false)]
	public void PathsOnOtherMachines(string path, bool expected) => ModuleMetadataReader.IsNetworkPath(path).Should().Be(expected);

	[Fact]
	public void DamagedPdbIsNoSymbolsAndNoFailure()
	{
		var bytes = File.ReadAllBytes(Pdb);
		File.WriteAllBytes(Pdb, bytes[..(bytes.Length / 2)]);
		using var module = ModuleMetadataReader.TryLoad(Library)!;
		module.HasSymbols.Should().BeFalse();
	}
}
