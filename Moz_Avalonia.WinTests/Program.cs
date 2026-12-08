using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Moz_Avalonia.WinTests;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "unit";
        string? filter = args.Length > 1 ? args[1] : null;
        // Child modes emulate the GUI and must not bind Console.Out before they detach from their console.
        if (mode == "lifecycle-child")
            return await LifecycleTests.ChildMainAsync(args.Skip(1).ToArray());
        MozUtil.Logger.Log("harness start"); // force Logger init

        switch (mode)
        {
            case "unit":
                return await TestRunner.RunAsync(UnitTests.All().Concat(LifecycleTests.All()), filter);
            case "lifecycle-child":
                return await LifecycleTests.ChildMainAsync(args.Skip(1).ToArray());
            case "live":
                return await TestRunner.RunAsync(LiveTests.All(), filter);
            case "real":
                return await TestRunner.RunAsync(RealServerTests.All(), filter);
            case "live-child":
                return await LiveTests.ChildMainAsync(args.Skip(1).ToArray());
            default:
                Console.Error.WriteLine("usage: Moz_Avalonia.WinTests [unit|live] [name-filter]");
                return 2;
        }
    }
}

public sealed record TestCase(string Name, Func<Task> Body);

public sealed class SkipException(string reason) : Exception(reason);

public static class TestRunner
{
    public static async Task<int> RunAsync(IEnumerable<TestCase> tests, string? filter)
    {
        int pass = 0, fail = 0, skip = 0;
        var failures = new List<string>();
        foreach (var t in tests)
        {
            if (filter != null && !filter.Split('|').Any(f => t.Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
                continue;
            var sw = Stopwatch.StartNew();
            try
            {
                await t.Body();
                pass++;
                Console.WriteLine($"PASS  {t.Name}  ({sw.ElapsedMilliseconds} ms)");
            }
            catch (SkipException s)
            {
                skip++;
                Console.WriteLine($"SKIP  {t.Name}: {s.Message}");
            }
            catch (Exception ex)
            {
                fail++;
                string msg = ex is AssertException ? ex.Message : ex.ToString();
                failures.Add($"{t.Name}: {msg}");
                Console.WriteLine($"FAIL  {t.Name}  ({sw.ElapsedMilliseconds} ms)\n      {msg.Replace("\n", "\n      ")}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"==== {pass} passed, {fail} failed, {skip} skipped ====");
        foreach (var f in failures)
            Console.WriteLine($"  x {f.Split('\n')[0]}");
        return fail == 0 ? 0 : 1;
    }
}

public sealed class AssertException(string message) : Exception(message);

public static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new AssertException(message);
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertException($"{what}: expected <{expected}> but was <{actual}>");
    }
}

public static class Paths
{
    public static string Scratch
    {
        get
        {
            string dir = Path.Combine(Path.GetTempPath(), "moz-wintests");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
