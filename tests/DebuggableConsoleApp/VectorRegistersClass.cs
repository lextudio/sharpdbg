namespace DebuggableConsoleApp;

// The first floating point argument is still in its register when the test debugger stops in the method
public static class VectorRegistersClass
{
	public static void Test()
	{
		Twice(1.5);
	}

	private static double Twice(double value)
	{
		return value * 2;
	}
}
