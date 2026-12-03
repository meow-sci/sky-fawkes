namespace FallingStar.CoreChecks;

/// <summary>
/// Minimal check runner: prints "PASS: name" or "FAIL: name" per check, keeps going after failures and
/// reports a summary. Unexpected exceptions inside a group or sub-group count as one failure each.
/// </summary>
public sealed class CheckRunner
{
    private readonly List<string> failures = [];

    public int Passed { get; private set; }

    public int Failed => failures.Count;

    /// <summary>Runs a check group (a static <c>Run(CheckRunner)</c> method).</summary>
    public void Run(Action<CheckRunner> group)
    {
        string name = group.Method.DeclaringType?.Name ?? group.Method.Name;
        try
        {
            group(this);
        }
        catch (Exception ex)
        {
            Fail($"{name}: unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Prints a section header.</summary>
    public void Group(string name) => Console.WriteLine($"-- {name}");

    /// <summary>Prints a section header and runs its body; an exception fails the section, not the run.</summary>
    public void Group(string name, Action body)
    {
        Group(name);
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Fail($"{name}: unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }

    public bool Check(bool condition, string name)
    {
        if (condition)
        {
            Passed++;
            Console.WriteLine($"PASS: {name}");
        }
        else
        {
            Fail(name);
        }

        return condition;
    }

    public bool Near(double actual, double expected, double tolerance, string name) =>
        Check(Math.Abs(actual - expected) <= tolerance, $"{name} (got {actual:G6}, want {expected:G6} +- {tolerance:G3})");

    public void Info(string message) => Console.WriteLine($"INFO: {message}");

    /// <summary>Prints the summary and returns the process exit code (0 when every check passed).</summary>
    public int Summarize()
    {
        Console.WriteLine();
        foreach (string failure in failures)
        {
            Console.WriteLine($"FAILED: {failure}");
        }

        Console.WriteLine($"{Passed} checks passed, {Failed} failed.");
        return Failed == 0 ? 0 : 1;
    }

    private void Fail(string name)
    {
        failures.Add(name);
        Console.WriteLine($"FAIL: {name}");
    }
}
