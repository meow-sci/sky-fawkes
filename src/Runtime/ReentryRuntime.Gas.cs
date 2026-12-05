using KSA;

namespace SkyFawkes.Runtime;

/// <summary>
/// The gas-body diagnostic (DESIGN 5.3, <c>GasBody</c>): every effect takes its gas from one chosen body's atmosphere
/// in place of the body each vehicle flies through. Resolved once per choice and star system, so a frame pays one
/// read while nothing is chosen and two comparisons while something is.
/// </summary>
internal sealed partial class ReentryRuntime
{
    private string? _gasBodyFor;
    private object? _gasBodySystem;
    private AtmosphereEntry? _gasOverride;

    /// <summary>Why the chosen gas body gives no gas (no such body here, no atmosphere, not modelled), or null.</summary>
    private string? _gasBodyFault;

    /// <summary>The gas every effect takes in place of its own body's, or null for each vehicle's own.</summary>
    private AtmosphereEntry? GasOverride()
    {
        string? id = _settings.GasBody;
        if (id is null) return null;
        if (!ReferenceEquals(id, _gasBodyFor) || !ReferenceEquals(_system, _gasBodySystem)) ResolveGasBody(id);
        return _gasOverride;
    }

    private void ResolveGasBody(string id)
    {
        _gasBodyFor = id;
        _gasBodySystem = _system;
        _gasOverride = null;
        _gasBodyFault = null;
        Astronomical? body = Universe.CurrentSystem?.All.Get(id);
        if (body is null)
        {
            _gasBodyFault = $"there is no body '{id}' in this star system";
            return;
        }

        AtmosphericMixture? mixture = WithAtmosphere(body);
        if (mixture is null)
        {
            _gasBodyFault = $"{id} has no atmosphere";
            return;
        }

        _gasOverride = _atmospheres.Get(mixture);
        if (_gasOverride is null) _gasBodyFault = $"the atmosphere of {id} cannot be modelled";
    }

    /// <summary>Forgets the resolved gas body, so the next frame resolves it again (the atmosphere cache was cleared).</summary>
    private void ForgetGasBody()
    {
        _gasBodyFor = null;
        _gasOverride = null;
        _gasBodyFault = null;
    }

    /// <summary>The ids of the current star system's bodies that have an atmosphere, in the system's order. Allocates;
    /// for the settings window and the agent commands only.</summary>
    internal static List<string> GasBodies()
    {
        var ids = new List<string>();
        CelestialSystem? system = Universe.CurrentSystem;
        if (system is null) return ids;
        foreach (Astronomical body in system.All.AsSpan())
        {
            if (body is not null && WithAtmosphere(body) is not null && !string.IsNullOrEmpty(body.Id)) ids.Add(body.Id);
        }

        return ids;
    }

    private static AtmosphericMixture? WithAtmosphere(Astronomical body)
    {
        PhysicalAtmosphere? atmosphere = body.GetPhysicalAtmosphere();
        return atmosphere is not null && atmosphere.Height > 0.0 ? atmosphere.Mixture : null;
    }
}
