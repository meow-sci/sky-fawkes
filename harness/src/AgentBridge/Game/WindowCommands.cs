using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.GlfwApi;
using Brutal.Numerics;
using KSA;
using KsaAgent.Protocol;

namespace AgentBridge.Game;

/// <summary>
/// The game window's size. What a run pays for, and what a screenshot contains, is the framebuffer: the window's
/// size in pixels, which on a high-density display is a multiple of its size in screen units. Asking for a
/// framebuffer size gives the same picture size and GPU load on every display.
/// </summary>
internal static class WindowCommands
{
    private const int MinSide = 320;
    private const int MaxSide = 8192;
    private const int SettleFrames = 6;

    [BridgeCommand("window.get", "The game window: size in screen units, framebuffer size in pixels, their ratio, position, and whether it is focused, minimised or full screen.")]
    public static object Get(CommandContext context) => Describe(Program.GetWindow());

    [BridgeCommand(
        "window.set",
        "Resizes or moves the game window. Give either the framebuffer size (pixels: the size of screenshots, and what GPU load follows) or the window size (screen units). The game rebuilds its render targets, which takes a few frames.",
        Params =
        [
            "framebufferWidth:int - wanted framebuffer width in pixels, with framebufferHeight",
            "framebufferHeight:int - wanted framebuffer height in pixels",
            "width:int - wanted window width in screen units, with height (instead of the framebuffer size)",
            "height:int - wanted window height in screen units",
            "x:int - new left edge in screen units, with y",
            "y:int - new top edge in screen units",
        ])]
    public static IEnumerator<object?> Set(CommandContext context)
    {
        GlfwWindow window = Program.GetWindow();
        if (window.IsFullscreen)
        {
            throw new BridgeException(BridgeProtocol.Errors.Failed, "The window is full screen; set display.mode to \"Windowed\" in the instance's settings.toml.");
        }

        bool byFramebuffer = context.Has("framebufferWidth") || context.Has("framebufferHeight");
        bool byWindow = context.Has("width") || context.Has("height");
        if (byFramebuffer && byWindow)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "Give the framebuffer size or the window size, not both.");
        }

        if (context.Has("x") || context.Has("y"))
        {
            window.Position = new int2(Required(context, "x", int.MinValue, int.MaxValue), Required(context, "y", int.MinValue, int.MaxValue));
        }

        if (byFramebuffer || byWindow)
        {
            int width = Required(context, byFramebuffer ? "framebufferWidth" : "width", MinSide, MaxSide);
            int height = Required(context, byFramebuffer ? "framebufferHeight" : "height", MinSide, MaxSide);
            if (byFramebuffer)
            {
                // Pixels per screen unit, measured on this window rather than assumed.
                int2 size = window.Size;
                int2 pixels = window.FramebufferSize;
                double scaleX = size.X > 0 && pixels.X > 0 ? (double)pixels.X / size.X : 1.0;
                double scaleY = size.Y > 0 && pixels.Y > 0 ? (double)pixels.Y / size.Y : 1.0;
                width = Math.Max(1, (int)Math.Round(width / scaleX));
                height = Math.Max(1, (int)Math.Round(height / scaleY));
            }

            window.Size = new int2(width, height);
        }

        for (int i = 0; i < SettleFrames; i++)
        {
            yield return null;
        }

        context.Result = Describe(window);
    }

    private static int Required(CommandContext context, string name, int min, int max)
    {
        if (!context.Has(name))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"'{name}' is required with its partner.");
        }

        int value = context.Int(name, 0);
        return value >= min && value <= max ? value : throw CommandContext.Invalid(name, $"between {min} and {max}");
    }

    private static JsonObject Describe(GlfwWindow window)
    {
        int2 size = window.Size;
        int2 pixels = window.FramebufferSize;
        int2 position = window.Position;
        var swapchain = Program.GetRenderer().SwapchainExtent;
        return new JsonObject
        {
            ["width"] = size.X,
            ["height"] = size.Y,
            ["framebufferWidth"] = pixels.X,
            ["framebufferHeight"] = pixels.Y,
            ["pixelsPerUnit"] = size.X > 0 ? Math.Round((double)pixels.X / size.X, 3) : null,
            ["renderWidth"] = (int)swapchain.Width,
            ["renderHeight"] = (int)swapchain.Height,
            ["x"] = position.X,
            ["y"] = position.Y,
            ["focused"] = window.IsFocused,
            ["minimised"] = window.IsIconified,
            ["fullScreen"] = window.IsFullscreen,
            ["visible"] = window.Visible,
        };
    }
}
