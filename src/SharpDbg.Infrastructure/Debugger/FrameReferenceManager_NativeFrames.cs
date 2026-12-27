using SharpDbg.Infrastructure.Debugger.MixedMode;

namespace SharpDbg.Infrastructure.Debugger;

public partial class FrameReferenceManager
{
	private readonly Dictionary<int, (ThreadId ThreadId, NativeFrame Frame)> _nativeFrames = [];
	private readonly Dictionary<(ThreadId ThreadId, int Index), int> _nativeFrameIds = [];

	/// <param name="index">The frame's place in the whole stack</param>
	internal int GetOrCreateNativeFrameId(ThreadId threadId, int index, NativeFrame frame)
	{
		lock (_lock)
		{
			if (_nativeFrameIds.TryGetValue((threadId, index), out var existing)) return existing;
			var frameId = _nextFrameId++;
			_nativeFrames[frameId] = (threadId, frame);
			_nativeFrameIds[(threadId, index)] = frameId;
			return frameId;
		}
	}

	internal (ThreadId ThreadId, NativeFrame Frame)? GetNativeFrameById(int frameId)
	{
		lock (_lock) return _nativeFrames.TryGetValue(frameId, out var frame) ? frame : null;
	}
}
