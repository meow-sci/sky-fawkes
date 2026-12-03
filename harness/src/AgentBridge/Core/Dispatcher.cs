using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using KsaAgent.Protocol;

namespace AgentBridge.Core;

/// <summary>How a command ended: a result, or an error code and message.</summary>
internal readonly record struct Outcome(JsonNode? Result, string? ErrorCode, string? ErrorMessage)
{
    public bool Ok => ErrorCode is null;

    public static Outcome Success(JsonNode? result) => new(result, null, null);

    public static Outcome Failure(string code, string message) => new(null, code, message);
}

/// <summary>
/// Carries commands from the connection threads to the game's main thread. Connection threads call
/// <see cref="Submit"/> and wait; the game calls <see cref="Pump"/> once per frame, which starts the commands that
/// arrived and advances the ones that span frames.
/// </summary>
internal sealed class Dispatcher
{
    private readonly ConcurrentQueue<Call> _incoming = new();
    private readonly List<Call> _running = [];
    private long _frame;
    private long _lastPumpTimestamp;
    private int _runningCount;
    private volatile bool _closed;

    /// <summary>Number of <see cref="Pump"/> calls so far.</summary>
    public long Frame => Interlocked.Read(ref _frame);

    /// <summary>Milliseconds since the main thread last pumped, or -1 if it never has.</summary>
    public double IdleMilliseconds
    {
        get
        {
            long last = Interlocked.Read(ref _lastPumpTimestamp);
            return last == 0 ? -1.0 : Stopwatch.GetElapsedTime(last).TotalMilliseconds;
        }
    }

    public int Queued => _incoming.Count;

    /// <summary>True while a command is waiting to start or is part-way through its frames.</summary>
    public bool Busy => !_incoming.IsEmpty || Volatile.Read(ref _runningCount) > 0;

    /// <summary>
    /// Raised on the submitting (connection) thread when a command is queued, so a main thread that is pacing
    /// itself slowly can be woken at once.
    /// </summary>
    public event Action? Submitted;

    /// <summary>
    /// Queues a command and blocks the calling (connection) thread until it finishes or <paramref name="timeout"/>
    /// passes.
    /// </summary>
    public Outcome Submit(CommandInfo info, CommandContext context, TimeSpan timeout)
    {
        if (_closed)
        {
            return Outcome.Failure(BridgeProtocol.Errors.ShuttingDown, "The bridge is shutting down.");
        }

        var call = new Call(info, context);
        _incoming.Enqueue(call);
        Submitted?.Invoke();
        if (call.Done.Wait(timeout))
        {
            return call.Outcome;
        }

        // The pump may finish the call between the wait giving up and this line; Finish reports who won.
        bool started = call.Started;
        string code = started ? BridgeProtocol.Errors.Timeout : BridgeProtocol.Errors.MainThreadIdle;
        string message = started
            ? $"'{info.Name}' did not finish within {timeout.TotalSeconds:0.#} s."
            : $"The game's main thread did not run '{info.Name}' within {timeout.TotalSeconds:0.#} s (last frame {IdleDescription()}). " +
              "It is loading, in a blocking screen, or hung.";
        call.Finish(Outcome.Failure(code, message));
        return call.Outcome;
    }

    /// <summary>Runs on the game's main thread, once per frame.</summary>
    public void Pump()
    {
        Interlocked.Increment(ref _frame);
        Interlocked.Exchange(ref _lastPumpTimestamp, Stopwatch.GetTimestamp());

        while (_incoming.TryDequeue(out Call? call))
        {
            if (call.Finished)
            {
                continue;
            }

            call.Started = true;
            try
            {
                object? value = call.Info.Invoke(call.Context);
                if (value is IEnumerator<object?> routine)
                {
                    call.Routine.Push(routine);
                    _running.Add(call);
                }
                else
                {
                    call.Finish(Outcome.Success(JsonUtil.ToNode(value)));
                }
            }
            catch (Exception error)
            {
                call.Finish(Failure(call.Info, error));
            }
        }

        for (int i = 0; i < _running.Count; i++)
        {
            Call call = _running[i];
            if (!call.Finished && Step(call))
            {
                continue;
            }

            call.DisposeRoutine();
            _running.RemoveAt(i--);
        }

        Volatile.Write(ref _runningCount, _running.Count);
    }

    /// <summary>Fails everything still queued or running; later submissions are refused.</summary>
    public void Close()
    {
        _closed = true;
        Outcome closing = Outcome.Failure(BridgeProtocol.Errors.ShuttingDown, "The bridge is shutting down.");
        while (_incoming.TryDequeue(out Call? call))
        {
            call.Finish(closing);
        }

        foreach (Call call in _running)
        {
            call.Finish(closing);
            call.DisposeRoutine();
        }

        _running.Clear();
        Volatile.Write(ref _runningCount, 0);
    }

    /// <summary>Advances a multi-frame command by one frame. False when it has ended.</summary>
    private static bool Step(Call call)
    {
        try
        {
            while (call.Routine.Count > 0)
            {
                IEnumerator<object?> top = call.Routine.Peek();
                if (!top.MoveNext())
                {
                    call.Routine.Pop().Dispose();
                    continue;
                }

                if (top.Current is IEnumerator<object?> nested)
                {
                    // A routine may yield another routine to run it to completion first.
                    call.Routine.Push(nested);
                    continue;
                }

                return true;
            }

            call.Finish(Outcome.Success(JsonUtil.ToNode(call.Context.Result)));
        }
        catch (Exception error)
        {
            call.Finish(Failure(call.Info, error));
        }

        return false;
    }

    private static Outcome Failure(CommandInfo info, Exception error)
    {
        if (error is BridgeException known)
        {
            return Outcome.Failure(known.Code, known.Message);
        }

        BridgeLog.Error($"command '{info.Name}'", error);
        return Outcome.Failure(BridgeProtocol.Errors.Failed, $"{error.GetType().Name}: {error.Message}");
    }

    private string IdleDescription()
    {
        double idle = IdleMilliseconds;
        return idle < 0 ? "never ran" : $"{idle / 1000.0:0.#} s ago";
    }

    private sealed class Call(CommandInfo info, CommandContext context)
    {
        private int _finished;

        public CommandInfo Info { get; } = info;

        public CommandContext Context { get; } = context;

        public Stack<IEnumerator<object?>> Routine { get; } = new();

        public ManualResetEventSlim Done { get; } = new(false);

        public Outcome Outcome { get; private set; }

        public volatile bool Started;

        public bool Finished => Volatile.Read(ref _finished) != 0;

        /// <summary>Records the outcome unless one is already recorded; the first caller wins.</summary>
        public void Finish(Outcome outcome)
        {
            if (Interlocked.CompareExchange(ref _finished, 1, 0) != 0)
            {
                // Another thread got there first: wait until its outcome is visible before returning.
                Done.Wait();
                return;
            }

            Outcome = outcome;
            Done.Set();
        }

        public void DisposeRoutine()
        {
            while (Routine.Count > 0)
            {
                try
                {
                    Routine.Pop().Dispose();
                }
                catch (Exception error)
                {
                    BridgeLog.Error($"cleanup of '{Info.Name}'", error);
                }
            }
        }
    }
}
