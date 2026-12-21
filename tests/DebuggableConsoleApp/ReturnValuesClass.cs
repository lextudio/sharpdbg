namespace DebuggableConsoleApp;

// The test debugger steps over calls and out of methods, and reads what the calls returned
public static class ReturnValuesClass
{
	public readonly record struct Point(int X, int Y);
	private readonly record struct Named(string Name, Point Point);
	private enum Color { Red, Green }

	public static void Test()
	{
		var sum = Add(Add(1, 2), 3);
		var text = Describe(sum);
		var point = CreatePoint(4, 5);
		var named = new Named("origin", CreatePoint(6, 7));
		var color = GetColor();
		var nothing = GetNothing();
		var pair = CreatePair("left", 8);
		var list = new List<int> { sum, point.X };
		Discard(named, nothing);
		var total = list.Sum(item => Add(item, 1));
		Describe(Countdown(2));
		_ = $"{text} {color} {pair} {total}";
		var some = GetNullable(5);
		var none = GetNullable(0);
		var span = GetSpan("span");
		_ = span.Length;
	}

	public static async Task TestAsync()
	{
		var value = Add(await ValueAsync(1), 1);
		_ = value;
	}

	private static int Add(int left, int right)
	{
		return left + right;
	}

	private static string Describe(int value) => "value " + value;

	private static Point CreatePoint(int x, int y) => new(x, y);

	private static Color GetColor() => Color.Green;

	private static object? GetNothing() => null;

	private static ReadOnlySpan<char> GetSpan(string text) => text.AsSpan();

	private static int? GetNullable(int value) => value == 0 ? null : value;

	private static KeyValuePair<TKey, TValue> CreatePair<TKey, TValue>(TKey key, TValue value) => new(key, value);

	private static void Discard(params object?[] values) => GC.KeepAlive(values);

	private static int Countdown(int depth)
	{
		return depth == 0 ? 10 : Add(Countdown(depth - 1), 1);
	}

	private static async Task<int> ValueAsync(int value)
	{
		await Task.Delay(1);
		return value;
	}
}
