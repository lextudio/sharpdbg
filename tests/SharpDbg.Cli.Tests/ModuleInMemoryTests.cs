using System.Reflection.PortableExecutable;
using AwesomeAssertions;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

/// <summary>
/// Android's runtime loads the framework from the application's package, so SharpDbg can only read it from the debuggee's memory. There a
/// precompiled assembly is mapped by section, and one without machine code is as in its file
/// </summary>
public class ModuleInMemoryTests
{
	private static readonly string CoreLib = typeof(object).Assembly.Location;

	[Fact]
	public void AsInTheFile() => ShouldReadTheCoreLibrary(File.ReadAllBytes(CoreLib));

	[Fact]
	public void MappedBySection() => ShouldReadTheCoreLibrary(Map(File.ReadAllBytes(CoreLib)));

	[Fact]
	public void NoAssembly() => ModuleMetadataReader.TryLoadFromBytes(new byte[4096]).Should().BeNull();

	private static void ShouldReadTheCoreLibrary(byte[] bytes)
	{
		using var expected = ModuleMetadataReader.TryLoad(CoreLib)!;
		using var reader = ModuleMetadataReader.TryLoadFromBytes(bytes);

		reader.Should().NotBeNull();
		reader!.Mvid.Should().Be(expected.Mvid);
		reader.PeMetadataReader.MethodDefinitions.Count.Should().Be(expected.PeMetadataReader.MethodDefinitions.Count);
	}

	private static byte[] Map(byte[] file)
	{
		using var reader = new PEReader(new MemoryStream(file));
		var headers = reader.PEHeaders;
		var image = new byte[headers.PEHeader!.SizeOfImage];
		file.AsSpan(0, headers.PEHeader.SizeOfHeaders).CopyTo(image);
		foreach (var section in headers.SectionHeaders)
			file.AsSpan(section.PointerToRawData, Math.Min(section.SizeOfRawData, section.VirtualSize)).CopyTo(image.AsSpan(section.VirtualAddress));
		return image;
	}
}
