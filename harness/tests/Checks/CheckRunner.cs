namespace KsaAgent.Checks;

/// <summary>Prints one PASS or FAIL line per check and counts them; the process exits non-zero when any failed.</summary>
public sealed class CheckRunner
{
    private readonly List<string> _failures = [];

    public int Passed { get; private set; }

    public int Failed => _failures.Count;

    public void Group(string name) => Console.WriteLine($"-- {name}");

    public bool Check(bool condition, string name, string? detail = null)
    {
        if (condition)
        {
            Passed++;
            Console.WriteLine($"PASS: {name}");
        }
        else
        {
            _failures.Add(name);
            Console.WriteLine($"FAIL: {name}{(detail is null ? "" : $" ({detail})")}");
        }

        return condition;
    }

    public bool Equal<T>(T actual, T expected, string name) =>
        Check(EqualityComparer<T>.Default.Equals(actual, expected), name, $"got {actual}, expected {expected}");

    public void Run(string group, Action<CheckRunner> body)
    {
        Group(group);
        try
        {
            body(this);
        }
        catch (Exception error)
        {
            _failures.Add(group);
            Console.WriteLine($"FAIL: {group} threw {error}");
        }
    }

    public int Summarize()
    {
        Console.WriteLine($"{Passed} checks passed, {Failed} failed.");
        foreach (string failure in _failures)
        {
            Console.WriteLine($"  failed: {failure}");
        }

        return Failed == 0 ? 0 : 1;
    }
}
