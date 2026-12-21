using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure;

/// Hands dbgshim mscordbi and the DAC from a fixed directory instead of the target runtime's own directory. OpenVirtualProcess, for a dump, asks
/// on every system, and takes it as the first interface
[GeneratedComClass]
public sealed partial class DirectoryLibraryProvider(string directory) : ICLRDebuggingLibraryProvider, ICLRDebuggingLibraryProvider3
{
	public int TryProvideWindowsLibrary(string pwszFileName, string pwszRuntimeModule, LIBRARY_PROVIDER_INDEX_TYPE indexType, uint dwTimestamp, uint dwSizeOfImage, out IntPtr phModule)
	{
		// The third interface's out parameter is a path here too. The DAC is asked for by a name with its version, which a runtime can lack
		var result = Provide(pwszFileName, out phModule);
		return result is not 0 && pwszFileName.StartsWith("mscordaccore", StringComparison.OrdinalIgnoreCase) ? Provide("mscordaccore.dll", out phModule) : result;
	}

	public int TryProvideLibrary(string pwszFileName, uint dwTimestamp, uint dwSizeOfImage, out IntPtr phModule)
	{
		phModule = IntPtr.Zero;
		return unchecked((int)0x80004001); // E_NOTIMPL: the third interface is used where there is one
	}

	public int TryProvideUnixLibrary(string pwszFileName, string pwszRuntimeModule, LIBRARY_PROVIDER_INDEX_TYPE indexType, ref byte pbBuildId, int iBuildIdSize, out IntPtr ppResolvedModulePath) => Provide(pwszFileName, out ppResolvedModulePath);

	private int Provide(string fileName, out IntPtr ppResolvedModulePath)
	{
		var path = Path.Combine(directory, Path.GetFileName(fileName));
		if (!File.Exists(path))
		{
			ppResolvedModulePath = IntPtr.Zero;
			return unchecked((int)0x80004005); // E_FAIL
		}
		// dbgshim frees the returned path
		ppResolvedModulePath = Marshal.StringToCoTaskMemUni(path);
		return 0;
	}
}
