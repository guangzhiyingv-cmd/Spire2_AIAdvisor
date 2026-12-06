using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AlphaDefectAdvisor;

// Called on the game thread. A full counter can stay unchanged for many frames
// while the relic flashes. Read the game's activation flag, then let the normal
// encoder sample DisplayAmount again. Another card may have been played by then.
internal static class RelicCounterWait
{
    static readonly Dictionary<Type, FieldInfo?> flags = new();

    internal static bool Active(RelicModel relic)
    {
        var type = relic.GetType();
        if (!flags.TryGetValue(type, out var flag)) {
            // Only the built-in relics have the audited meaning of this field.
            // An unrelated mod can use the same name for a persistent state.
            flag = type.Assembly == typeof(RelicModel).Assembly
                ? type.GetField("_isActivating", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                : null;
            flags[type] = flag = flag?.FieldType == typeof(bool) ? flag : null;
        }
        return flag?.GetValue(relic) is true && relic.ShowCounter;
    }

    internal static bool Any(IReadOnlyList<Player> players)
    {
        for (int seat = 0; seat < players.Count; seat++) {
            var relics = players[seat].Relics;
            for (int i = 0; i < relics.Count; i++)
                if (Active(relics[i])) return true;
        }
        return false;
    }
}
