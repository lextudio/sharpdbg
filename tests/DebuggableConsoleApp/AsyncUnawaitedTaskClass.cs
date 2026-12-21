namespace DebuggableConsoleApp;

// An async method whose task is kept in a variable and only awaited later
public static class AsyncUnawaitedTaskClass
{
	public static async Task TestAsync()
	{
		var task = WorkAsync();
		Console.WriteLine("between");
		var result = await task;
		Console.WriteLine(result);
	}

	private static async Task<int> WorkAsync()
	{
		var seed = 1;
		await Task.Delay(500); // must not have ended when the debugger lets the program run on, or the method does not yield
		var next = seed + 1;
		return next;
	}
}
