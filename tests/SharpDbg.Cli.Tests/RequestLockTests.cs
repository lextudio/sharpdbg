using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public sealed class RequestLockTests
{
	/// The lock is released on the thread pool: taken twice by a request, the two releases could change places, and a request
	/// that came between them waited forever, as did all requests after it
	[Fact]
	public async Task RequestsInQuickSuccession_AllGetTheLock()
	{
		var debugger = new ManagedDebugger();
		// As the adapter does for a request
		async Task Request()
		{
			using (await debugger.DapRequestAndRuntimeEventLock.LockAsync())
				await debugger.DrainRuntimeEventQueue();
		}

		for (var i = 0; i < 200_000; i++)
			await Task.Run(Request, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
	}
}
