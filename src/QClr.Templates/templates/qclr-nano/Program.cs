using System;

namespace QClrApp;

public static class Program
{
    public static void Main() =>
        Console.WriteLine($"hello from nanoCLR (mscorlib {System.Reflection.Assembly.GetAssembly(typeof(object))?.GetName().Version.ToString()}) on QNX");
}
