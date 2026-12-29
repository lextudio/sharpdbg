namespace DebuggableConsoleApp;

// The test debugger steps into one chosen call of a statement that makes several
public static class StepInTargetsClass
{
	private interface IShape
	{
		int Area(int size);
	}

	private sealed class Square : IShape
	{
		public int Area(int size)
		{
			return size * size;
		}
	}

	private sealed class Box
	{
		public Box(int size)
		{
			Size = size;
		}

		public int Size { get; }
	}

	public static void Test()
	{
		IShape shape = new Square();
		Func<int, int> twice = value =>
		{
			return value * 2;
		};
		var nested = Add(Increment(1), Increment(Increment(2)));
		var mixed = Add(shape.Area(Increment(nested)), twice(3)) + Math.Max(1, 2);
		var box = new Box(Increment(mixed));
		var either = box.Size < 0 ? Increment(1) : Increment(2);
		int LocalFunction(int value)
		{
			return value + either;
		}
		Add(LocalFunction(1), 2);
		Recurse(1);
		_ = new MyClassNoMembers().Test(1);
	}

	// The inner activation returns without making the call the test steps into, so the step must not go on in the outer one
	public static int Recurse(int depth)
	{
		return depth == 0 ? 0 : Increment(Recurse(depth - 1));
	}

	public static async Task TestAsync()
	{
		var sum = Add(await IncrementAsync(1), Increment(await IncrementAsync(2)));
		_ = sum;
	}

	private static int Add(int left, int right)
	{
		return left + right;
	}

	private static int Increment(int value)
	{
		return value + 1;
	}

	private static async Task<int> IncrementAsync(int value)
	{
		await Task.Delay(1);
		return value + 1;
	}
}
