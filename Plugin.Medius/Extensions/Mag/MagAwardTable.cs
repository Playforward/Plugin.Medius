using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plugin.Medius.Extensions.Mag;

/// <summary>
/// The client's medals (CharacterAwardTable's Medals, <c>scripts/character_awards.zpr</c>),
/// embedded as <c>Data/&lt;version folder&gt;/mag-awards.json</c>: the same file
/// Plugin.MagGameServer embeds, made by its <c>tools/re/awards.py</c>. A medal is
/// won when a career stat reaches its Value; its index is its place in the file
/// (a removed medal stays as null). Ribbons are judged by the game server per game
/// and arrive in the lobby's game records (<see cref="MagCharacter.Ribbons"/>).
/// </summary>
public sealed class MagAwardTable
{
    public const string FileName = "mag-awards.json";
    private const string StatPrefix = "kCharStat";

    [JsonPropertyName("medals")]
    public List<MagAward?> Medals { get; init; } = [];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, MagAwardTable> EmbeddedTables = new();

    /// <summary>The table of <paramref name="version"/>'s client; empty when this build has none embedded.</summary>
    public static MagAwardTable Embedded(MagClientVersion version) => EmbeddedTables.GetOrAdd(version.Protocol, _ =>
    {
        using Stream? stream = typeof(MagAwardTable).Assembly.GetManifestResourceStream(version.MediusResource(FileName));
        return stream is null ? new() : JsonSerializer.Deserialize<MagAwardTable>(stream) ?? new();
    });

    /// <summary>The indexes of the medals <paramref name="career"/> has won (stats named without the kCharStat prefix).</summary>
    public IEnumerable<int> MedalsWon(IReadOnlyDictionary<string, long> career)
    {
        for (int index = 0; index < Medals.Count; index++)
            if (Medals[index] is { Value: > 0, StatName: { } stat } medal
                && career.GetValueOrDefault(stat.StartsWith(StatPrefix, StringComparison.Ordinal) ? stat[StatPrefix.Length..] : stat) >= medal.Value)
                yield return index;
    }
}

public sealed class MagAward
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("statName")] public string? StatName { get; init; }
    [JsonPropertyName("value")] public long Value { get; init; }
}
