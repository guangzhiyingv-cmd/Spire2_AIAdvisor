using System.IO.Compression;
using System.Text.Json;

namespace AlphaDefectAdvisor;

internal sealed record PickCounts(string Id, int Offered, int Picked)
{
    public double Rate => Offered == 0 ? 0 : (double)Picked / Offered;
    // At tier boundaries the displayed percentage must not round into the next tier.
    public string DisplayRate {
        get {
            decimal pct = Offered == 0 ? 0 : 100m*Picked/Offered;
            decimal rounded = decimal.Round(pct,1);
            if (rounded == 0 && pct > 0) return "<0.1%";
            if (pct < rounded && rounded is 5 or 15 or 30 or 50 or 70 or 100)
                return decimal.Round(pct,2)<rounded ? $"{pct:0.00}%" : $"<{rounded:0}%";
            return $"{pct:0.0}%";
        }
    }
    public int Tier => Offered == 0 ? 6 : Rate switch {
        >= .70 => 0, >= .50 => 1, >= .30 => 2, >= .15 => 3, >= .05 => 4, _ => 5
    };
}

internal sealed record PickFloor(int Act, int Floor, int Rewards, PickCounts[] Cards);
internal sealed record PickTotals(int Rewards, Dictionary<string, PickCounts> Cards)
{
    internal static PickTotals From(IEnumerable<PickFloor> floors)
    {
        int rewards = 0;
        var sums = new Dictionary<string, (int Offered, int Picked)>(StringComparer.Ordinal);
        foreach (var floor in floors) {
            rewards += floor.Rewards;
            foreach (var card in floor.Cards) {
                var previous = sums.GetValueOrDefault(card.Id);
                sums[card.Id] = (previous.Offered + card.Offered, previous.Picked + card.Picked);
            }
        }
        return new(rewards, sums.ToDictionary(p => p.Key,
            p => new PickCounts(p.Key, p.Value.Offered, p.Value.Picked), StringComparer.Ordinal));
    }
}
internal sealed record PickCharacter(string Id, string Source, string ModelVersion, string ModelSha256,
    int Games, int Wins, int Rewards, PickFloor[] Floors, string[]? NormalPoolIds)
{
    internal PickTotals AllFloors { get; set; } = null!;
    internal Dictionary<int, PickTotals> ByAct { get; set; } = null!;
}
internal sealed record CardPickData(int Schema, string GameVersion, int Ascension, PickCharacter[] Characters)
{
    static readonly string FilePath = Path.Combine(RuntimeFiles.Mod, "cardstats", "card-picks-v1.json.gz");
    static DateTime lastWrite;
    static Task<CardPickData>? cachedRead;

    // Called on the game thread. Reopening reuses the parsed snapshot until the
    // sampler replaces the bundled file; all decompression and parsing run off-thread.
    internal static Task<CardPickData> ReadAsync()
    {
        var stamp = File.GetLastWriteTimeUtc(FilePath);
        if (cachedRead == null || stamp != lastWrite || cachedRead.IsFaulted) {
            lastWrite = stamp;
            cachedRead = Task.Run(Load);
        }
        return cachedRead;
    }

    static CardPickData Load()
    {
        using var file = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var zip = new GZipStream(file, CompressionMode.Decompress);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var data = JsonSerializer.Deserialize<CardPickData>(zip, options);
        if (data is not { Schema: 1, Ascension: 10 } || data.Characters == null)
            throw new InvalidDataException("Unsupported card statistics format");
        foreach (var character in data.Characters) {
            if (character.Games < 0 || character.Wins < 0 || character.Wins > character.Games ||
                character.Floors == null || character.Floors.Any(f =>
                f.Act <= 0 || f.Floor <= 0 || f.Rewards < 0 || f.Cards == null ||
                f.Cards.Any(c => c.Offered < 0 || c.Picked < 0 || c.Picked > c.Offered)))
                throw new InvalidDataException("Invalid card statistics for " + character.Id);
            character.AllFloors = PickTotals.From(character.Floors);
            character.ByAct = character.Floors.GroupBy(f => f.Act)
                .ToDictionary(group => group.Key, group => PickTotals.From(group));
        }
        return data;
    }
}
