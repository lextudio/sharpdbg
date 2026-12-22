using System.Runtime.InteropServices;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// The metadata of a module with every applied Edit and Continue delta merged in. <see cref="IMetaDataTables2"/> only returns the bytes the
/// module was loaded with, in which the rows a delta added do not exist.
/// </summary>
internal static unsafe class UpdatedModuleMetadata
{
	// ICorDebugSharp has no IMetaDataEmit. The methods' positions in cor.h, after the three of IUnknown
	private static readonly Guid IMetaDataEmitId = new("BA3FEE4C-ECB9-4E41-83B7-183FA41CD859");
	private const int GetSaveSizeSlot = 6, SaveToMemorySlot = 27;
	private const int CssAccurate = 0;

	/// <returns>A copy at a fixed address, which is valid as long as the array is referenced.</returns>
	public static byte[] Save(ICorDebugModule module)
	{
		var import = module.GetMetaDataInterface<IMetaDataImport>();
		if (!ComWrappers.TryGetComInstance(import, out var unknown)) throw new InvalidOperationException("The module's metadata is not a COM object");
		try
		{
			Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in IMetaDataEmitId, out var emit));
			try
			{
				var methods = *(void***)emit;
				uint size;
				Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, int, uint*, int>)methods[GetSaveSizeSlot])(emit, CssAccurate, &size));
				var metadata = GC.AllocateUninitializedArray<byte>(checked((int)size), pinned: true);
				fixed (byte* pointer = metadata)
					Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, void*, uint, int>)methods[SaveToMemorySlot])(emit, pointer, size));
				return metadata;
			}
			finally
			{
				Marshal.Release(emit);
			}
		}
		finally
		{
			Marshal.Release(unknown);
		}
	}
}
