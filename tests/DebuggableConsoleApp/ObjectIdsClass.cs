namespace DebuggableConsoleApp;

// The test debugger names an object, and finds it again where no variable refers to it
public static class ObjectIdsClass
{
	private sealed class Node
	{
		public required string Name { get; init; }
		public Node? Next { get; init; }
	}

	private static readonly List<object> Kept = [];

	public static void Test()
	{
		Create();
		Elsewhere(3);
		Kept.Clear();
		Collect();
		Elsewhere(4);
	}

	private static void Create()
	{
		var tail = new Node { Name = "tail" };
		var head = new Node { Name = "head", Next = tail };
		var numbers = new[] { 1, 2, 3 };
		var date = new DateTime(2026, 12, 21);
		Kept.AddRange([head, numbers, date]);
	}

	private static void Collect()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
	}

	private static int Elsewhere(int value)
	{
		return value;
	}
}
