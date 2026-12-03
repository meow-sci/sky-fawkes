using FallingStar.Physics;
using KSA;

namespace FallingStar.Runtime;

/// <summary>
/// <see cref="IShockGas"/> backed by the game's own per-atmosphere tables (DESIGN 4.1). Falls back to the pure
/// <see cref="StaircaseShockGas"/> for good, for this mixture, after any exception, a non-finite or out-of-range
/// result, or a table that fails its self-test. Allocation-free after construction; never throws.
/// </summary>
/// <remarks>
/// Verified in the 5949 decomp: <c>AtmosphericMixture.ComputeEnthalpy(double T)</c> (KSA/AtmosphericMixture.cs:73)
/// interpolates the frozen table's <c>EnthalpyPerKg</c> (J/kg, zero at 0 K) and clamps outside the table's
/// temperature range (30 to 3000 K for every shipped mixture), so outside it this class extrapolates with the end
/// row's <c>HeatCapacityPerKgK</c>. <c>ComputeEquilibriumState(double enthalpy, double pressure)</c> (:79) is
/// <c>EquilibriumGasTable.Lookup</c> (KSA/EquilibriumGasTable.cs:15): bilinear in (ln h, ln p) with h in J/kg on the same
/// 0 K reference and p in Pa, clamped at both ends of both axes (h up to 5e9 J/kg); temperature in K and density in
/// kg/m^3 from the unclamped pressure. Both are pure reads of immutable arrays (safe on any thread; called on the main
/// thread here). Units therefore match <see cref="IShockGas"/> directly: per kilogram.
/// </remarks>
internal sealed class GameShockGas : IShockGas
{
    private const double MaxShockTemperature = 1.0e6;

    private readonly AtmosphericMixture _mixture;
    private readonly IShockGas _fallback;
    private readonly double _minTemperature;
    private readonly double _maxTemperature;
    private readonly double _lowHeatCapacity;
    private readonly double _highHeatCapacity;
    private readonly double _lowEnthalpy;
    private readonly double _highEnthalpy;

    internal GameShockGas(AtmosphericMixture mixture, IShockGas fallback)
    {
        _mixture = mixture;
        _fallback = fallback;
        try
        {
            ThermalCondition[] frozen = mixture.FrozenConditions;
            EquilibriumGasTable table = mixture.EquilibriumConditions;
            if (frozen is null || frozen.Length < 2)
            {
                Fail("the frozen property table is missing");
                return;
            }

            if (table.LnEnthalpy is null || table.LnPressure is null || table.Properties is null
                || table.LnEnthalpy.Length < 2 || table.LnPressure.Length < 1
                || table.Properties.Length != table.LnEnthalpy.Length * table.LnPressure.Length)
            {
                Fail("the equilibrium table is missing or malformed");
                return;
            }

            _minTemperature = frozen[0].Temperature;
            _maxTemperature = frozen[^1].Temperature;
            _lowHeatCapacity = frozen[0].HeatCapacityPerKgK;
            _highHeatCapacity = frozen[^1].HeatCapacityPerKgK;
            _lowEnthalpy = mixture.ComputeEnthalpy(_minTemperature);
            _highEnthalpy = mixture.ComputeEnthalpy(_maxTemperature);
            if (!(_maxTemperature > _minTemperature) || !(_lowEnthalpy > 0.0) || !(_highEnthalpy > _lowEnthalpy)
                || !(_lowHeatCapacity > 0.0) || !(_highHeatCapacity > 0.0))
            {
                Fail("the frozen enthalpy table is incomplete");
                return;
            }

            // Self-test: 7 km/s into 1e4 Pa must give a hot shock layer in any gas (hydrogen included).
            ShockGasState probe = Equilibrium(FrozenEnthalpy(250.0) + 0.5 * 7000.0 * 7000.0, 1.0e4);
            if (!Faulted && !(probe.Temperature > 500.0 && probe.Density > 0.0))
                Fail($"the equilibrium table failed its self-test (T {probe.Temperature:G4} K)");
        }
        catch (Exception error)
        {
            Fail(error.GetType().Name + ": " + error.Message);
        }
    }

    /// <summary>True once this mixture has switched to the staircase fallback for good.</summary>
    internal bool Faulted { get; private set; }

    /// <summary>Why it switched, or null.</summary>
    internal string? FaultReason { get; private set; }

    /// <summary>Calls answered by the game's equilibrium table.</summary>
    internal long TableCalls { get; private set; }

    public double FrozenEnthalpy(double temperature)
    {
        if (Faulted) return _fallback.FrozenEnthalpy(temperature);
        if (!double.IsFinite(temperature) || !(temperature > 0.0)) return 0.0;
        if (temperature < _minTemperature) return Math.Max(0.0, _lowEnthalpy - _lowHeatCapacity * (_minTemperature - temperature));
        if (temperature > _maxTemperature) return _highEnthalpy + _highHeatCapacity * (temperature - _maxTemperature);
        try
        {
            double enthalpy = _mixture.ComputeEnthalpy(temperature);
            if (double.IsFinite(enthalpy) && enthalpy > 0.0) return enthalpy;
            Fail($"frozen enthalpy {enthalpy:G4} J/kg at {temperature:F0} K");
        }
        catch (Exception error)
        {
            Fail(error.GetType().Name + ": " + error.Message);
        }

        return _fallback.FrozenEnthalpy(temperature);
    }

    public ShockGasState Equilibrium(double enthalpy, double pressure)
    {
        if (Faulted) return _fallback.Equilibrium(enthalpy, pressure);
        if (!(enthalpy > 0.0) || !double.IsFinite(enthalpy) || !(pressure > 0.0) || !double.IsFinite(pressure)) return default;
        try
        {
            EquilibriumGasState state = _mixture.ComputeEquilibriumState(enthalpy, pressure);
            if (double.IsFinite(state.Temperature) && state.Temperature >= 1.0 && state.Temperature <= MaxShockTemperature
                && double.IsFinite(state.Density) && state.Density > 0.0)
            {
                TableCalls++;
                return new ShockGasState(state.Temperature, state.Density);
            }

            Fail($"equilibrium state T {state.Temperature:G4} K, rho {state.Density:G4} kg/m^3 at h {enthalpy:G4} J/kg, p {pressure:G4} Pa");
        }
        catch (Exception error)
        {
            Fail(error.GetType().Name + ": " + error.Message);
        }

        return _fallback.Equilibrium(enthalpy, pressure);
    }

    private void Fail(string reason)
    {
        if (Faulted) return;
        Faulted = true;
        FaultReason = reason;
        RuntimeLog.WarnOnce("shock-gas:" + _mixture.Id,
            $"Using the built-in shock-gas model for {_mixture.Id}: the game's table could not be used ({reason}).");
    }
}
