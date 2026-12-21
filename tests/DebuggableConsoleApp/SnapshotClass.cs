namespace DebuggableConsoleApp;

public static class SnapshotClass
{
	private static int _enumerations;

	public static void Test()
	{
		var numbers = GetNumbers();
		var before = _enumerations;
		_enumerations = 0;
	}

	private static IEnumerable<int> GetNumbers()
	{
		_enumerations++;
		yield return 1;
	}
}
