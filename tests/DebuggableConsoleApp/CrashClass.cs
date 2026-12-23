using System.Diagnostics;

namespace DebuggableConsoleApp;

/// Ends the process with an exception, for a dump
public static class CrashClass
{
	private static readonly string StaticText = "static text";

	public static void Run()
	{
		var order = new Order { Id = 42, Customer = "Ada" };
		var worker = new Thread(Wait) { Name = "Worker", IsBackground = true };
		worker.Start();
		Console.WriteLine(StaticText);
		Process([1, 2, 3], order);
	}

	private static void Process(int[] numbers, Order order)
	{
		var sum = 0;
		foreach (var number in numbers) sum += number;
		throw new InvalidOperationException($"Failed after {sum}", new ArgumentException("inner"));
	}

	private static void Wait() => Thread.Sleep(Timeout.Infinite);

	/// Waits, for a dump of a program that did not fail
	public static void WaitForDump()
	{
		var worker = new Thread(Wait) { Name = "Worker", IsBackground = true };
		worker.Start();
		Console.WriteLine("waiting");
		worker.Join();
	}

	[DebuggerDisplay("Order {Id}")]
	private sealed class Order
	{
		public required int Id { get; init; }
		public required string Customer { get; init; }
		public string Computed => string.Concat(Customer, StaticText);
	}
}
