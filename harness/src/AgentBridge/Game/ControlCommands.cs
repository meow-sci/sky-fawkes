using System.Reflection;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.GlfwApi;
using HarmonyLib;
using KSA;
using KsaAgent.Protocol;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>
/// Flying a vehicle: engines, throttle, staging and the game's own input actions. Everything goes through the
/// same methods the game's key bindings call, so a vehicle reacts exactly as it would to a player.
/// </summary>
internal static class ControlCommands
{
    private const string IdParam = "id:string - vehicle id; the controlled vehicle when absent";

    private static readonly FieldInfo? ManualInputs = AccessTools.Field(typeof(Vehicle), "_manualControlInputs");
    private static readonly FieldInfo? ControlOverride = AccessTools.Field(typeof(Vehicle), "_overrideIsControllable");

    [BridgeCommand(
        "vehicle.controls",
        "A vehicle's control state: whether it accepts control, the main engine switch, the throttle and the stage sequences.",
        Params = [IdParam])]
    public static object Controls(CommandContext context) => Describe(VehicleFor(context));

    [BridgeCommand(
        "vehicle.engine",
        "Switches a vehicle's main engines on or off and sets the throttle.",
        Params =
        [
            IdParam,
            "on:bool - ignite (true) or shut down (false); unchanged when absent",
            "throttle:number - 0 to 1; the game keeps it at or above the engines' minimum throttle",
        ])]
    public static IEnumerator<object?> Engine(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        if (context.NumOrNull("throttle") is { } throttle)
        {
            if (throttle is < 0.0 or > 1.0)
            {
                throw CommandContext.Invalid("throttle", "between 0 and 1");
            }

            if (ManualInputs?.GetValue(vehicle) is not ManualControlInputs inputs)
            {
                throw new BridgeException(BridgeProtocol.Errors.Failed, "This game version keeps the throttle somewhere the bridge does not know; use vehicle.input with MainEngineThrottleUp or MainEngineThrottleDown.");
            }

            inputs.EngineThrottle = Math.Clamp((float)throttle, vehicle.GetMinThrottle(), 1f);
            ManualInputs.SetValue(vehicle, inputs);
        }

        if (context.Has("on"))
        {
            InputAction action = context.Flag("on", false) ? InputAction.MainEngineStartup : InputAction.MainEngineShutdown;
            vehicle.ProcessInput(action, GlfwKeyAction.Press, default);
        }

        // The engines answer in the next simulation step.
        yield return null;
        yield return null;
        context.Result = Describe(vehicle);
    }

    [BridgeCommand(
        "vehicle.stage",
        "Activates the vehicle's next stage sequence, as the staging key does.",
        Params = [IdParam])]
    public static IEnumerator<object?> Stage(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        vehicle.Parts.SequenceList.ActivateNextSequence(vehicle);
        yield return null;
        yield return null;
        context.Result = Describe(vehicle);
    }

    [BridgeCommand(
        "vehicle.input",
        "Sends one of the game's input actions to a vehicle, as its key binding would. Vehicles act on: MainEngineStartup, MainEngineShutdown, MainEngineThrottleUp and MainEngineThrottleDown (held), ToggleRCS, ToggleStabilization, ToggleManualThrustMode, CameraUp (next stage sequence), and the thruster actions Forward, Backward, Left, Right, RollLeft, RollRight and Translate* (held).",
        Params =
        [
            IdParam,
            "action:string! - an input action name",
            "state:string - tap (default: pressed for 'frames' frames, then released), press or release",
            "frames:int - how long a tap stays pressed, 1 to 600 (default 1)",
        ])]
    public static IEnumerator<object?> Input(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        string name = context.RequireStr("action");
        if (!Enum.TryParse(name, ignoreCase: true, out InputAction action) || !Enum.IsDefined(action) || action == InputAction.None)
        {
            throw CommandContext.Invalid("action", "an input action name such as MainEngineStartup or ToggleRCS");
        }

        string state = context.Str("state", "tap")!;
        switch (state)
        {
            case "press":
                vehicle.ProcessInput(action, GlfwKeyAction.Press, default);
                break;
            case "release":
                vehicle.ProcessInput(action, GlfwKeyAction.Release, default);
                break;
            case "tap":
                int frames = Math.Clamp(context.Int("frames", 1), 1, 600);
                vehicle.ProcessInput(action, GlfwKeyAction.Press, default);
                for (int i = 0; i < frames; i++)
                {
                    yield return null;
                }

                if (!vehicle.IsDisposed)
                {
                    vehicle.ProcessInput(action, GlfwKeyAction.Release, default);
                }

                break;
            default:
                throw CommandContext.Invalid("state", "\"tap\", \"press\" or \"release\"");
        }

        yield return null;
        context.Result = Describe(vehicle);
    }

    [BridgeCommand(
        "vehicle.unlockControls",
        "The game's own debug switch \"Override Is Controllable\": with it on, every vehicle accepts control whether or not it has crew or a working control module. A vehicle launched with vehicle.spawn has no crew.",
        Params = ["enabled:bool - new setting; unchanged when absent"])]
    public static object UnlockControls(CommandContext context)
    {
        if (ControlOverride is null)
        {
            throw new BridgeException(BridgeProtocol.Errors.Failed, "This game version has no control override the bridge knows.");
        }

        if (context.Has("enabled"))
        {
            ControlOverride.SetValue(null, context.Flag("enabled", false));
        }

        return new JsonObject
        {
            ["enabled"] = ControlOverride.GetValue(null) as bool?,
            ["controlled"] = Program.ControlledVehicle?.Id,
            ["controllable"] = Program.ControlledVehicle?.IsControllable,
        };
    }

    private static JsonObject Describe(Vehicle vehicle)
    {
        var sequences = new JsonArray();
        SequenceList list = vehicle.Parts.SequenceList;
        foreach (Sequence sequence in list.Sequences)
        {
            sequences.Add(new JsonObject
            {
                ["number"] = sequence.Number,
                ["activated"] = sequence.Activated,
                ["parts"] = sequence.Parts.Length,
            });
        }

        return new JsonObject
        {
            ["id"] = vehicle.Id,
            ["controllable"] = vehicle.IsControllable,
            ["engineOn"] = ManualInputs?.GetValue(vehicle) is ManualControlInputs inputs ? inputs.EngineOn : null,
            ["throttle"] = N(vehicle.GetManualThrottle()),
            ["minThrottle"] = N(vehicle.GetMinThrottle()),
            ["activeSequence"] = list.ActiveSequence,
            ["sequences"] = sequences,
            ["propellantMass"] = N(vehicle.PropellantMass, 1),
            ["simTime"] = N(Universe.GetElapsedSeconds()),
        };
    }
}
