using System.Buffers.Binary;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using HarmonyLib;
using KSA;
using KsaAgent.Protocol;

namespace AgentBridge.Game;

/// <summary>
/// Pictures of what the game renders, taken with the game's own screenshot capture: it reads the finished frame
/// back from the GPU, so the window does not have to be visible, focused or even on screen.
/// </summary>
internal static class CaptureCommands
{
    private const int MaxFramesWithoutFile = 900;

    private static readonly byte[] PngEnd = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
    private static int _counter;

    [BridgeCommand(
        "capture.screenshot",
        "Writes a PNG of the current frame and returns its path and size. By default the picture is the 3D scene alone; 'hud' keeps the in-world gauges and orbit lines, 'ui' captures exactly what the window shows, menus and console included. The picture shows the simulation at the moment of capture: pause first (time.set speed 0) when the instant matters.",
        Params =
        [
            "path:string - absolute path of the .png to write; a new file under <instance>/agent-bridge/captures when absent",
            "ui:bool - capture the window as shown, interface included (default false)",
            "hud:bool - keep in-world gauges and orbit lines in a scene capture (default false)",
            "scale:int - render the scene at this multiple of the window size, 1 to 8 (default 1; slow and memory-hungry above 2)",
            "warmFrames:int - frames to render before capturing, 0 to 600; clouds and exhaust need about 30 after a camera cut or teleport (default 0)",
        ])]
    public static IEnumerator<object?> Screenshot(CommandContext context)
    {
        GameAccess.LoadedSystem();
        if (Program.EditorFlag)
        {
            throw new BridgeException(BridgeProtocol.Errors.NotReady, "The game cannot take screenshots while the vehicle editor is open.");
        }

        string path = TargetPath(context.Str("path"));
        bool ui = context.Flag("ui", false);
        bool hud = context.Flag("hud", false);
        int scale = Math.Clamp(context.Int("scale", 1), 1, 8);
        int warm = Math.Clamp(context.Int("warmFrames", 0), 0, 600);

        for (int waited = 0; Program.Instance.IsScreenshotCaptureActive; waited++)
        {
            if (waited > MaxFramesWithoutFile)
            {
                throw new BridgeException(BridgeProtocol.Errors.Failed, "An earlier screenshot capture never finished.");
            }

            yield return null;
        }

        string folder = Path.Combine(Constants.DocumentsFolderPath, "exports", "screenshots");
        Dictionary<string, (long Length, DateTime Written)> before = Snapshot(folder);
        var flags = new List<string>();
        if (ui)
        {
            flags.Add("ui");
        }

        if (hud)
        {
            flags.Add("hud");
        }

        flags.Add("warm=" + warm);
        long mark = ConsoleCapture.Mark();
        Request(scale, string.Join(' ', flags));

        string? produced = null;
        int frames = 0;
        while (produced is null)
        {
            yield return null;
            frames++;
            foreach (string line in ConsoleCapture.Since(mark))
            {
                if (line.StartsWith("Screenshot:", StringComparison.Ordinal) &&
                    (line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("already in progress", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new BridgeException(BridgeProtocol.Errors.Failed, "The game refused the capture: " + line);
                }
            }

            produced = FindNew(folder, before);
            if (produced is null && frames > MaxFramesWithoutFile + warm)
            {
                throw new BridgeException(BridgeProtocol.Errors.Failed, $"The game produced no screenshot within {frames} frames. console.tail shows its messages.");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(produced, path, overwrite: true);
        (int width, int height) = PngSize(path);
        context.Result = new JsonObject
        {
            ["path"] = path,
            ["width"] = width,
            ["height"] = height,
            ["bytes"] = new FileInfo(path).Length,
            ["frames"] = frames,
            ["simTime"] = GameAccess.N(Universe.GetElapsedSeconds()),
        };
    }

    private static void Request(int scale, string flags)
    {
        // The capture object is private to the game's Program; its Request method is what the PrintScreen key and
        // the "screenshot" terminal command both call. The terminal command is the fallback if the field moves.
        if (AccessTools.Field(typeof(Program), "_screenshotCapture")?.GetValue(Program.Instance) is ScreenshotCapture capture)
        {
            capture.Request(scale, flags);
            return;
        }

        Program.TerminalInterface.Execute($"screenshot {scale} \"{flags}\"");
    }

    private static string TargetPath(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            int number = Interlocked.Increment(ref _counter);
            string name = $"shot-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{number:000}.png";
            return Path.Combine(Bridge.StateFolder, BridgeProtocol.CaptureFolder, name);
        }

        if (!Path.IsPathFullyQualified(requested) || !requested.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            throw CommandContext.Invalid("path", "an absolute path ending in .png");
        }

        return Path.GetFullPath(requested);
    }

    private static Dictionary<string, (long, DateTime)> Snapshot(string folder)
    {
        var files = new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal);
        if (Directory.Exists(folder))
        {
            foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles("*.png"))
            {
                files[file.FullName] = (file.Length, file.LastWriteTimeUtc);
            }
        }

        return files;
    }

    /// <summary>A PNG that was not there before the request, or has been rewritten since, and is complete.</summary>
    private static string? FindNew(string folder, Dictionary<string, (long Length, DateTime Written)> before)
    {
        if (!Directory.Exists(folder))
        {
            return null;
        }

        foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles("*.png"))
        {
            bool known = before.TryGetValue(file.FullName, out (long Length, DateTime Written) old);
            if (known && old.Length == file.Length && old.Written == file.LastWriteTimeUtc)
            {
                continue;
            }

            if (IsComplete(file.FullName))
            {
                return file.FullName;
            }
        }

        return null;
    }

    /// <summary>The game writes the file from another thread; it is whole once it ends with the PNG end chunk.</summary>
    private static bool IsComplete(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < 64)
            {
                return false;
            }

            Span<byte> tail = stackalloc byte[12];
            stream.Seek(-12, SeekOrigin.End);
            stream.ReadExactly(tail);
            return tail.SequenceEqual(PngEnd);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static (int Width, int Height) PngSize(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        return (BinaryPrimitives.ReadInt32BigEndian(header[16..]), BinaryPrimitives.ReadInt32BigEndian(header[20..]));
    }
}
