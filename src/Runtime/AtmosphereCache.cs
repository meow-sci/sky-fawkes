using FallingStar.Physics;
using KSA;

namespace FallingStar.Runtime;

/// <summary>Mixture constants and the shock gas for one atmosphere.</summary>
internal sealed class AtmosphereEntry
{
    internal AtmosphereEntry(AtmosphericMixture? mixture, AtmosphereModel model, GameShockGas? gameGas)
    {
        Mixture = mixture;
        Model = model;
        GameGas = gameGas;
        Gas = gameGas is null ? model.Staircase : gameGas;
    }

    /// <summary>The game's mixture this entry was built from (null for the built-in Earth-air preview model).</summary>
    internal AtmosphericMixture? Mixture { get; }

    internal AtmosphereModel Model { get; }

    internal IShockGas Gas { get; }

    internal GameShockGas? GameGas { get; }

    /// <summary>Which equilibrium model answers, for the diagnostics.</summary>
    internal string GasSource => GameGas is null
        ? "built-in staircase model"
        : GameGas.Faulted ? "built-in staircase model (game table rejected)" : "game equilibrium table";
}

/// <summary>
/// Per-atmosphere cache keyed by <c>AtmosphericMixture.Id</c> (KSA/AtmosphericMixture.cs:9). Entries hold game
/// objects, so the runtime clears the cache whenever a world is loaded; an entry whose mixture object differs from
/// the one asked for (content reloaded under the same id) is rebuilt. Lookups do not allocate.
/// </summary>
internal sealed class AtmosphereCache
{
    // Earth air, research/atmosphere-data.md 3.1 (Core/Atmospheres.xml, EarthAtmosphere).
    private static readonly GasComponent[] EarthAirComponents =
    [
        new("N2", 0.780793),
        new("O2", 0.209447),
        new("Ar", 0.009339),
        new("CO2", 0.000420),
    ];

    private readonly Dictionary<string, AtmosphereEntry?> _byId = new(StringComparer.Ordinal);
    private AtmosphericMixture? _lastMixture;
    private AtmosphereEntry? _lastEntry;
    private AtmosphereEntry? _earthAir;

    internal int Count => _byId.Count;

    /// <summary>The built-in Earth air used by the preview over bodies without an atmosphere.</summary>
    internal AtmosphereEntry EarthAir => _earthAir ??= new AtmosphereEntry(null, AtmosphereModel.Create("falling-star:earth-air", EarthAirComponents), null);

    /// <summary>The entry for <paramref name="mixture"/>, built on first use; null if it cannot be modelled.</summary>
    internal AtmosphereEntry? Get(AtmosphericMixture mixture)
    {
        if (ReferenceEquals(mixture, _lastMixture)) return _lastEntry;
        string id = mixture.Id ?? string.Empty;
        if (!_byId.TryGetValue(id, out AtmosphereEntry? entry) || (entry is not null && !ReferenceEquals(entry.Mixture, mixture)))
        {
            entry = Build(mixture, id);
            _byId[id] = entry;
        }

        _lastMixture = mixture;
        _lastEntry = entry;
        return entry;
    }

    internal void Clear()
    {
        _byId.Clear();
        _lastMixture = null;
        _lastEntry = null;
    }

    private static AtmosphereEntry? Build(AtmosphericMixture mixture, string id)
    {
        try
        {
            AtmosphericComponent[] source = mixture.Components ?? [];
            var components = new List<GasComponent>(source.Length);
            foreach (AtmosphericComponent component in source)
            {
                // Substance.Id is the chemical formula ("N2"); never the gas id ("N2(g)") or display names.
                string formula = component.Gas?.Substance?.Id ?? string.Empty;
                if (formula.Length > 0 && double.IsFinite(component.MoleFraction) && component.MoleFraction > 0.0)
                    components.Add(new GasComponent(formula, component.MoleFraction));
            }

            AtmosphereModel model = AtmosphereModel.Create(id, components);
            if (model.IsEmpty)
            {
                RuntimeLog.WarnOnce("atmosphere-empty:" + id, $"Atmosphere {id} has no usable components; no plasma there.");
                return null;
            }

            if (model.UnknownFormulas.Count > 0)
            {
                RuntimeLog.WarnOnce("atmosphere-unknown:" + id,
                    $"Atmosphere {id}: species {string.Join(", ", model.UnknownFormulas)} are not in the species table; using generic values for them.");
            }

            return new AtmosphereEntry(mixture, model, new GameShockGas(mixture, model.Staircase));
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Atmosphere model for " + id, error);
            return null;
        }
    }
}
