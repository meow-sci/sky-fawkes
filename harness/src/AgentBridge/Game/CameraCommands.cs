using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.Numerics;
using KSA;
using KsaAgent.Protocol;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>The main viewport's camera. Angles are in degrees on the wire.</summary>
internal static class CameraCommands
{
    [BridgeCommand("camera.get", "The main camera: mode, what it follows, field of view, and the orbit view around the followed object.")]
    public static object Get(CommandContext context)
    {
        LoadedSystem();
        return Describe();
    }

    [BridgeCommand(
        "camera.orbit",
        "Points the main camera at a vehicle or body from a given direction and distance (the game's orbit camera). The view is applied at once, without the game's swing animation, so a screenshot can follow after a frame or two.",
        Params =
        [
            "target:string - vehicle or body id to follow; unchanged when absent",
            "frame:string - what the angles are relative to: Chase (the vehicle's own axes), Surface (east/north/up), Orbit (orbital velocity), Parent, Stars (inertial). Chase and Stars never switch on their own; the others can when the vehicle changes region.",
            "azimuth:number - degrees around the target",
            "elevation:number - degrees above the frame's horizontal plane (-90 to 90)",
            "distance:number - metres from the target",
            "distanceRadii:number - distance as a multiple of the target's bounding radius, instead of distance (minimum 0.5)",
            "fieldOfView:number - vertical field of view, degrees",
        ])]
    public static IEnumerator<object?> Orbit(CommandContext context)
    {
        Flight();
        IGameViewport viewport = Program.MainViewport;
        Camera camera = viewport.BaseCamera;

        if (context.Str("target") is { Length: > 0 } targetId)
        {
            Astronomical? target = null;
            foreach (Astronomical item in LoadedSystem().All.AsSpan())
            {
                if (string.Equals(item.Id, targetId, StringComparison.OrdinalIgnoreCase))
                {
                    target = item;
                    break;
                }
            }

            if (target is not IFollowable followable)
            {
                throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is nothing called '{targetId}' to follow. vehicle.list and game.bodies show the ids.");
            }

            // Following must not take control away from the vehicle under test, which the game's default does.
            camera.SetFollow(followable, tidalLocking: false, changeControl: false, alert: false);
        }

        if (camera.Following is not { } following)
        {
            throw new BridgeException(BridgeProtocol.Errors.NotReady, "The camera follows nothing; pass 'target'.");
        }

        if (viewport.Mode != CameraMode.Orbit)
        {
            viewport.SetCameraMode(CameraMode.Orbit);
        }

        OrbitView view = following.OrbitView;
        if (context.Str("frame") is { Length: > 0 } frameName)
        {
            if (!Enum.TryParse(frameName, ignoreCase: true, out CameraReferenceFrame frame))
            {
                throw CommandContext.Invalid("frame", "one of " + string.Join(", ", Enum.GetNames<CameraReferenceFrame>()));
            }

            view.ReferenceFrame = frame;
        }

        if (context.NumOrNull("azimuth") is { } azimuth)
        {
            view.Azimuth = Radians(azimuth);
        }

        if (context.NumOrNull("elevation") is { } elevation)
        {
            view.Elevation = Radians(Math.Clamp(elevation, -89.9, 89.9));
        }

        double radius = Math.Max(following.MeanRadius, 1e-3);
        if (context.NumOrNull("distance") is { } distance)
        {
            view.DistancePower = Math.Max(distance / radius, 0.5);
        }
        else if (context.NumOrNull("distanceRadii") is { } radii)
        {
            view.DistancePower = Math.Max(radii, 0.5);
        }

        if (context.NumOrNull("fieldOfView") is { } fieldOfView)
        {
            camera.SetFieldOfView((float)Math.Clamp(fieldOfView, 1.0, 170.0));
        }

        // The controller eases its live values toward the view over about a second; start it at the goal instead.
        OrbitController controller = viewport.OrbitController;
        controller.Azimuth = view.Azimuth;
        controller.Elevation = view.Elevation;
        controller.DistancePower = view.DistancePower;

        // The camera's pose is rebuilt from the view during the frame's viewport update, after this point.
        yield return null;
        yield return null;
        controller.Azimuth = view.Azimuth;
        controller.Elevation = view.Elevation;
        controller.DistancePower = view.DistancePower;
        yield return null;
        context.Result = Describe();
    }

    [BridgeCommand(
        "camera.mode",
        "Switches the main camera's mode.",
        Params = ["mode:string! - Orbit, Free, Map, IVA or Fixed"])]
    public static object Mode(CommandContext context)
    {
        Flight();
        if (!Enum.TryParse(context.RequireStr("mode"), ignoreCase: true, out CameraMode mode))
        {
            throw CommandContext.Invalid("mode", "one of " + string.Join(", ", Enum.GetNames<CameraMode>()));
        }

        Program.MainViewport.SetCameraMode(mode);
        return Describe();
    }

    [BridgeCommand(
        "camera.turn",
        "Turns the main camera where it stands, as the mouse would: about its own up axis, then its right axis. In IVA (the seat's first-person view) this is how to look out of a window; the game keeps the turn and holds it within its own limits for the seat.",
        Params =
        [
            "yaw:number - degrees to the right (negative: to the left)",
            "pitch:number - degrees up (negative: down)",
        ])]
    public static IEnumerator<object?> Turn(CommandContext context)
    {
        Flight();
        Camera camera = Program.MainViewport.GetCamera();
        double yaw = context.Num("yaw", 0.0) * (Math.PI / 180.0);
        double pitch = context.Num("pitch", 0.0) * (Math.PI / 180.0);
        if (!double.IsFinite(yaw) || !double.IsFinite(pitch))
        {
            throw CommandContext.Invalid("yaw", "finite degrees");
        }

        doubleQuat turn = QuaternionEx.CreateFromAxisAngle(camera.GetUpEcl(), -yaw)
            * QuaternionEx.CreateFromAxisAngle(camera.GetRightEcl(), pitch);
        camera.LocalRotation = turn * camera.LocalRotation;
        // The controller applies its limits in its next frame.
        yield return null;
        context.Result = Describe();
    }

    private static JsonObject Describe()
    {
        IGameViewport viewport = Program.MainViewport;
        Camera camera = viewport.GetCamera();
        IFollowable? following = camera.Following;
        var info = new JsonObject
        {
            ["mode"] = viewport.Mode.ToString(),
            ["following"] = following?.Id,
            ["fieldOfView"] = N(Degrees(camera.GetFieldOfView()), 2),
            ["positionEcl"] = V(camera.PositionEcl, 1),
        };

        if (following is not null)
        {
            OrbitView view = following.OrbitView;
            info["orbit"] = new JsonObject
            {
                ["frame"] = view.ReferenceFrame.ToString(),
                ["azimuth"] = N(Degrees(view.Azimuth), 3),
                ["elevation"] = N(Degrees(view.Elevation), 3),
                ["distanceRadii"] = N(view.DistancePower, 4),
                ["distance"] = N(view.DistancePower * following.MeanRadius, 2),
                ["targetRadius"] = N(following.MeanRadius, 2),
            };
        }

        return info;
    }
}
