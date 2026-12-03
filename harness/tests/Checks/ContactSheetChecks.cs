using System.Text.Json.Nodes;
using KsaAgent.Cli;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Imaging;

namespace KsaAgent.Checks;

/// <summary>The labelled grid of pictures and the small font that writes its labels.</summary>
public static class ContactSheetChecks
{
    public static void Run(CheckRunner checks)
    {
        Font(checks);
        Layout(checks);
        Refusals(checks);
        Commands(checks);
    }

    /// <summary>The sheet through the command line, a scenario run and the MCP tools, and the scenario check.</summary>
    private static void Commands(CheckRunner checks)
    {
        checks.Group("contact sheet and scenario check: commands");
        using var project = new TestProject();
        for (int i = 0; i < 3; i++)
        {
            Png.Save(Solid(200, 100, (byte)(50 + (60 * i))), project.PathOf($"shots/p{i}.png"));
        }

        (int exit, string output, string errors) = McpChecks.Cli(project, "image", "sheet", "shots/p0.png", "shots/p1.png", "shots/p2.png", "--out", "out/sheet.png", "--columns", "3");
        JsonObject sheet = Parse(output);
        checks.Check(exit == CliApp.ExitOk && (bool?)sheet["ok"] == true && (int?)sheet["columns"] == 3 && (string?)sheet["pictures"]?[1]?["label"] == "p1"
            && Png.Load(project.PathOf("out/sheet.png")).Width == (3 * 200) + (4 * 6), "image sheet: several files become one grid, labelled with their names", output + errors);
        (exit, output, _) = McpChecks.Cli(project, "image", "sheet", "shots/p0.png", "shots/p1.png", "--out", "out/two.png", "--labels", "before,after", "--max-width", "300");
        sheet = Parse(output);
        checks.Check(exit == CliApp.ExitOk && (string?)sheet["pictures"]?[1]?["label"] == "after" && (int?)sheet["width"] == 300 && (int?)sheet["columns"] == 2,
            "image sheet: labels and a maximum width are taken from the options", output);
        checks.Check(McpChecks.Cli(project, "image", "sheet", "shots/p0.png", "shots/p1.png", "--out", "out/x.png", "--labels", "only").Exit == CliApp.ExitUsage,
            "image sheet: a label count that does not match is a usage error");
        checks.Check(McpChecks.Cli(project, "image", "sheet", "shots/p0.png").Exit == CliApp.ExitUsage, "image sheet: --out is required");
        (exit, output, _) = McpChecks.Cli(project, "image", "sheet", "shots/p0.png", "shots/none.png", "--out", "out/x.png");
        checks.Check(exit == CliApp.ExitFailed && (string?)Parse(output)["error"]?["code"] == ErrorCodes.NotFound, "image sheet: a missing picture is not_found", output);

        // Validation without a game: no bridge is running for this project yet.
        project.WriteFile("good.json", """
            { "name": "good", "steps": [
              { "call": "test.mark", "save": "m" }, { "shot": "one" }, { "sleep": 1 },
              { "expect": { "path": "m.altitude", "min": 1 } }, { "call": "test.mark" }, { "shot": "two" } ] }
            """);
        (exit, output, _) = McpChecks.Cli(project, "run", "good.json", "--check");
        JsonObject validated = Parse(output);
        checks.Check(exit == CliApp.ExitOk && (bool?)validated["checked"] == true && (int?)validated["steps"] == 6 && (int?)validated["expectations"] == 1
            && validated["calls"]!.AsArray().Count == 1 && (string?)validated["shots"]?[1] == "two", "run --check: a valid scenario is summarised without a game", output);
        project.WriteFile("bad.json", """{ "steps": [ { "call": "x", "parms": {} }, { "expect": { "path": "nothing.here", "min": 1 } } ] }""");
        (exit, output, _) = McpChecks.Cli(project, "run", "bad.json", "--check");
        checks.Check(exit == CliApp.ExitFailed && (string?)Parse(output)["error"]?["code"] == ErrorCodes.ScenarioInvalid && Parse(output)["problems"]!.AsArray().Count == 2,
            "run --check: an invalid scenario fails with every problem", output);

        // A run writes sheet.png with one cell per picture taken; a run without pictures has none.
        using var bridge = new InProcessBridge(project.Layout.BridgeStateDir);
        JsonObject run = project.Agent().RunScenario("good.json", "out/good", false);
        string? sheetFile = (string?)run["sheet"];
        checks.Check((bool?)run["ok"] == true && sheetFile == project.PathOf("out/good/sheet.png") && File.Exists(sheetFile)
            && (string?)JsonText.ParseObject(File.ReadAllText(project.PathOf("out/good/report.json")))["sheet"] == sheetFile,
            "a scenario run writes a sheet of its pictures and names it in the report", run["error"]?.ToJsonString());
        project.WriteFile("plain.json", """{ "steps": [ { "call": "test.mark" } ] }""");
        JsonObject plain = project.Agent().RunScenario("plain.json", "out/plain", false);
        checks.Check(plain.ContainsKey("sheet") && plain["sheet"] is null && !File.Exists(project.PathOf("out/plain/sheet.png")), "a run without pictures has no sheet");

        // A log line fills in references to saved results, and a reference to nothing is caught before the run.
        project.WriteFile("logs.json", """{ "steps": [ { "call": "test.mark", "save": "m" }, { "log": "at ${m.altitude} m, $${literal}" }, { "log": "${m.altitude}" } ] }""");
        JsonArray logged = project.Agent().RunScenario("logs.json", "out/logs", false)["steps"]!.AsArray();
        checks.Check((string?)logged[1]?["text"] == "at 70500.5 m, ${literal}" && (string?)logged[2]?["text"] == "70500.5" && (string?)logged[1]?["template"] == "at ${m.altitude} m, $${literal}",
            "a log step writes saved values into its text", logged[1]?.ToJsonString());
        project.WriteFile("badlog.json", """{ "steps": [ { "log": "at ${m.altitude} m" } ] }""");
        (exit, output, _) = McpChecks.Cli(project, "run", "badlog.json", "--check");
        checks.Check(exit == CliApp.ExitFailed && ((string?)Parse(output)["problems"]?[0])!.Contains("no earlier step saves 'm'"), "a log step that refers to nothing saved is invalid", output);

        // An expectation can compare against a saved value, and a reference to nothing is caught before the run.
        project.WriteFile("compare.json", """
            { "steps": [
              { "call": "test.mark", "params": { "n": 5, "label": "five" }, "save": "a" },
              { "call": "test.mark", "params": { "n": 5, "label": "five" }, "save": "b" },
              { "expect": { "path": "b.marked.n", "equals": "${a.marked.n}" } },
              { "expect": { "path": "b.marked.label", "equals": "${a.marked.label}" } },
              { "expect": { "path": "b.altitude", "min": "${a.marked.n}", "max": "${a.altitude}" } },
              { "expect": { "path": "b.marked.n", "max": "${a.marked.label}" }, "optional": true },
              { "expect": { "path": "b.marked.n", "equals": "${a.altitude}" }, "optional": true } ] }
            """);
        JsonObject compared = project.Agent().RunScenario("compare.json", "out/compare", false);
        JsonArray comparisons = compared["steps"]!.AsArray();
        checks.Check((bool?)compared["ok"] == true && (int?)compared["passed"] == 5 && (int?)comparisons[2]?["equals"] == 5 && (double?)comparisons[4]?["max"] == 70500.5,
            "an expectation compares against saved values, and the report shows the values used", compared["error"]?.ToJsonString() ?? comparisons[4]?.ToJsonString());
        checks.Check(((string?)comparisons[5]?["message"])!.Contains("not a number") && ((string?)comparisons[6]?["message"])!.Contains("70500.5"),
            "a limit that is not a number and a value that differs from the saved one both fail with the reason", comparisons[5]?.ToJsonString());
        project.WriteFile("badexpect.json", """
            { "steps": [ { "call": "test.mark", "save": "a" },
              { "expect": { "path": "a.altitude", "equals": "${nothing.here}" } },
              { "expect": { "path": "a.altitude", "min": "about ${a.altitude}" } } ] }
            """);
        (exit, output, _) = McpChecks.Cli(project, "run", "badexpect.json", "--check");
        checks.Check(exit == CliApp.ExitFailed && Parse(output)["problems"]!.AsArray().Count == 2 && output.Contains("no earlier step saves 'nothing'") && output.Contains("one reference to a saved number"),
            "an expectation that refers to nothing saved, or whose limit is neither a number nor one reference, is invalid", output);

        // A failed run still returns the pictures it took.
        project.WriteFile("fails.json", """{ "steps": [ { "shot": "seen" }, { "call": "test.fail" } ] }""");
        const string initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"checks","version":"1"}}}""";
        List<JsonObject> replies = McpChecks.Serve(project,
            initialize,
            McpChecks.Request(2, "tools/list"),
            McpChecks.Call(3, "ksa_image_sheet", new JsonObject { ["paths"] = new JsonArray(project.PathOf("shots/p0.png"), project.PathOf("shots/p2.png")), ["labels"] = new JsonArray("a", "b") }),
            McpChecks.Call(4, "ksa_run_scenario", new JsonObject { ["path"] = project.PathOf("fails.json"), ["out"] = project.PathOf("out/fails") }),
            McpChecks.Call(5, "ksa_run_scenario", new JsonObject { ["path"] = project.PathOf("good.json"), ["check"] = true }),
            McpChecks.Call(6, "ksa_run_scenario", new JsonObject { ["path"] = project.PathOf("good.json"), ["out"] = project.PathOf("out/quiet"), ["includeImage"] = false }));
        JsonArray Content(int id) => replies.First(r => (int?)r["id"] == id)["result"]!["content"]!.AsArray();
        checks.Check(replies.First(r => (int?)r["id"] == 2)["result"]!["tools"]!.AsArray().Any(t => (string?)t!["name"] == "ksa_image_sheet"), "mcp: the sheet tool is listed");
        checks.Check(Content(3).Count == 2 && (string?)Content(3)[1]?["type"] == "image"
            && Png.Decode(Convert.FromBase64String((string)Content(3)[1]!["data"]!)).Width == (2 * 200) + (3 * 6), "mcp: the sheet tool returns the grid as an image");
        checks.Check((bool?)replies.First(r => (int?)r["id"] == 4)["result"]!["isError"] == true && Content(4).Count == 2 && (string?)Content(4)[1]?["type"] == "image",
            "mcp: a failed scenario run still returns the pictures it took");
        checks.Check(Content(5).Count == 1 && (bool?)Parse((string)Content(5)[0]!["text"]!)["checked"] == true, "mcp: a scenario can be validated only");
        checks.Check(Content(6).Count == 1 && File.Exists(project.PathOf("out/quiet/sheet.png")), "mcp: the grid is left out of the reply on request and still written");
    }

    private static JsonObject Parse(string json) => JsonText.ParseObject(json);

    private static void Font(CheckRunner checks)
    {
        const string needed = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_.,:/()%+=#*<>!?";
        checks.Check(needed.All(TinyFont.Has), "font: capitals, digits and file-name punctuation all have shapes",
            "missing: " + new string([.. needed.Where(c => !TinyFont.Has(c))]));
        checks.Check(TinyFont.Rows('a').SequenceEqual(TinyFont.Rows('A')), "font: a small letter is drawn as its capital");
        checks.Check(TinyFont.Rows('~').SequenceEqual(TinyFont.Rows('?')), "font: an unknown character is drawn as a question mark");
        checks.Check(TinyFont.Rows(' ').ToArray().All(row => row == 0), "font: a space is empty");

        // Every shape uses only its five columns, is not empty, and no two characters share a shape.
        var seen = new Dictionary<string, char>();
        var problems = new List<string>();
        foreach (char c in TinyFont.Known)
        {
            byte[] rows = TinyFont.Rows(c).ToArray();
            if (rows.Length != TinyFont.GlyphHeight || rows.Any(row => row >= 1 << TinyFont.GlyphWidth) || rows.All(row => row == 0))
            {
                problems.Add($"'{c}' is malformed");
            }

            string key = string.Join(",", rows);
            if (!seen.TryAdd(key, c))
            {
                problems.Add($"'{c}' looks like '{seen[key]}'");
            }
        }

        checks.Check(problems.Count == 0, "font: every shape is well formed and distinct", string.Join("; ", problems));

        // The letter L: a full left column and a full bottom row, nothing else.
        byte[] l = TinyFont.Rows('L').ToArray();
        checks.Check(l.Take(6).All(row => row == 0b10000) && l[6] == 0b11111, "font: the shape of L is a left column and a bottom row");

        var image = new RgbaImage(40, 20, hasAlpha: false);
        TinyFont.Draw(image, "L", 3, 2, 2, 40, (255, 255, 255));
        checks.Check(Lit(image, 3, 2) && Lit(image, 4, 3) && !Lit(image, 5, 2) && Lit(image, 12, 15) && !Lit(image, 13, 15) && !Lit(image, 3, 16),
            "font: drawing at scale 2 turns each font pixel into a 2x2 block at the given corner");

        checks.Equal(TinyFont.Fits(60, 2), 5, "font: five characters of 12 pixels fit into 60 (the last needs no gap after it)");
        var cut = new RgbaImage(60, 20, hasAlpha: false);
        TinyFont.Draw(cut, "ABCDEFGH", 0, 0, 2, 60, (255, 255, 255));
        var expected = new RgbaImage(60, 20, hasAlpha: false);
        TinyFont.Draw(expected, "ABC..", 0, 0, 2, 60, (255, 255, 255));
        checks.Check(cut.Pixels.SequenceEqual(expected.Pixels), "font: text that does not fit is cut and ends in two dots");

        var edge = new RgbaImage(8, 8, hasAlpha: false);
        TinyFont.Draw(edge, "WWW", -3, -3, 3, 1000, (255, 255, 255));
        checks.Check(true, "font: drawing across the image's edges does not throw");
    }

    private static void Layout(CheckRunner checks)
    {
        // Four 400x200 pictures in 2 columns within 500 pixels: cells of (500 - 3*6) / 2 = 241 wide, pictures shrunk
        // to that width with their aspect kept, label strip 7*2 + 2*4 = 22.
        SheetCell[] four = [.. Enumerable.Range(0, 4).Select(i => new SheetCell($"p{i}", Solid(400, 200, (byte)(60 + (40 * i)))))];
        RgbaImage sheet = ContactSheet.Build(four, 2, 500);
        int tall = ImageOps.FitWidth(400, 200, 241).Height;
        checks.Check(tall is 120 or 121 && sheet.Width == 500 && sheet.Height == 6 + (2 * (tall + 22 + 6)),
            "sheet: the size follows from columns, gaps, picture heights and label strips", $"{sheet.Width}x{sheet.Height}");
        checks.Check(Grey(sheet, 6 + 120, 6 + 60) == 60 && Grey(sheet, 6 + 241 + 6 + 120, 6 + 60) == 100
            && Grey(sheet, 6 + 120, 6 + tall + 22 + 6 + 60) == 140 && Grey(sheet, 6 + 241 + 6 + 120, 6 + tall + 22 + 6 + 60) == 180,
            "sheet: pictures are placed in reading order");
        checks.Check(Grey(sheet, 2, 2) == 22 && Grey(sheet, 6 + 241 + 2, 60) == 22, "sheet: the gaps between pictures are background");
        checks.Check(Enumerable.Range(0, 60).Any(x => Enumerable.Range(0, 22).Any(y => Lit(sheet, 6 + x, 6 + tall + y))),
            "sheet: a label is written under its picture");
        checks.Check(!sheet.HasAlpha, "sheet: the sheet is opaque");

        checks.Equal(ContactSheet.DefaultColumns(1), 1, "sheet: one picture, one column");
        checks.Equal(ContactSheet.DefaultColumns(5), 3, "sheet: five pictures default to three columns");
        checks.Equal(ContactSheet.DefaultColumns(9), 3, "sheet: nine pictures default to three columns");

        // Small pictures are not enlarged: two 100x50 pictures make a sheet only as wide as they need.
        RgbaImage small = ContactSheet.Build([new("a", Solid(100, 50, 200)), new("b", Solid(100, 50, 90))], 0, 1600);
        checks.Check(small.Width == (2 * 100) + (3 * 6) && small.Height == 6 + 50 + 22 + 6, "sheet: pictures are never enlarged", $"{small.Width}x{small.Height}");

        // Mixed sizes: a row is as tall as its tallest picture, and a narrower picture is centred in its cell.
        RgbaImage mixed = ContactSheet.Build([new("wide", Solid(300, 100, 200)), new("narrow", Solid(100, 240, 90))], 2, 1600);
        checks.Check(mixed.Height == 6 + 240 + 22 + 6, "sheet: a row is as tall as its tallest picture", $"{mixed.Height}");
        checks.Check(Grey(mixed, 6 + 300 + 6 + 100 + 50, 100) == 90 && Grey(mixed, 6 + 300 + 6 + 10, 100) == 22,
            "sheet: a narrower picture is centred in its cell");

        // Transparency is flattened onto the background.
        var transparent = new RgbaImage(100, 50, hasAlpha: true);
        for (int i = 0; i < transparent.Pixels.Length; i += 4)
        {
            transparent.Pixels[i] = 255;
            transparent.Pixels[i + 1] = 255;
            transparent.Pixels[i + 2] = 255;
            transparent.Pixels[i + 3] = 0;
        }

        RgbaImage flattened = ContactSheet.Build([new("clear", transparent)], 1, 1600);
        checks.Check(Grey(flattened, 6 + 50, 6 + 25) == 22, "sheet: a fully transparent picture shows the background");

        // The result survives the PNG codec.
        RgbaImage again = Png.Decode(Png.Encode(sheet));
        checks.Check(again.Width == sheet.Width && again.Height == sheet.Height && again.Pixels.SequenceEqual(sheet.Pixels), "sheet: a sheet saves and loads as a PNG unchanged");
    }

    private static void Refusals(CheckRunner checks)
    {
        checks.Check(Refuses(() => ContactSheet.Build([], 0, 1600)), "sheet: no pictures is refused");
        checks.Check(Refuses(() => ContactSheet.Build([new("a", Solid(10, 10, 1))], 2, 1600)), "sheet: more columns than pictures is refused");
        checks.Check(Refuses(() => ContactSheet.Build([.. Enumerable.Range(0, 8).Select(i => new SheetCell("x", Solid(200, 100, 1)))], 8, 400)),
            "sheet: columns too narrow to read are refused");
        checks.Check(Refuses(() => ContactSheet.Build([.. Enumerable.Range(0, ContactSheet.MaxCells + 1).Select(i => new SheetCell("x", Solid(8, 8, 1)))], 0, 1600)),
            "sheet: too many pictures are refused");
    }

    private static bool Refuses(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (AgentException error)
        {
            return error.Code == ErrorCodes.Usage;
        }
    }

    private static RgbaImage Solid(int width, int height, byte grey)
    {
        var image = new RgbaImage(width, height, hasAlpha: false);
        for (int i = 0; i < image.Pixels.Length; i += 4)
        {
            image.Pixels[i] = grey;
            image.Pixels[i + 1] = grey;
            image.Pixels[i + 2] = grey;
            image.Pixels[i + 3] = 255;
        }

        return image;
    }

    private static int Grey(RgbaImage image, int x, int y) => image.Pixels[image.Offset(x, y)];

    private static bool Lit(RgbaImage image, int x, int y) => image.Pixels[image.Offset(x, y)] > 200;
}
