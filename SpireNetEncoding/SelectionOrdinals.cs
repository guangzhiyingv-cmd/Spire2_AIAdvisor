namespace SpireHost.Obs.Encoding;

public sealed partial class ObsEncoder
{
    // The canonicalizer groups physically interchangeable pile cards. The UI still
    // labels actual card instances, so retain its mapping for choices and picks.
    internal int SelectionOrdinal(int rawIndex) => _keyEncoder!._newRelOfInstance[rawIndex];
}
