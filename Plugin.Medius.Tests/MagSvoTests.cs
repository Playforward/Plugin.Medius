using System.Text;
using System.Xml.Linq;
using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Web;

namespace Plugin.Medius.Tests;

/// <summary>MAG's SVO pages in the shapes the 2.12 client parses (login 0x11fc28, career stats 0x72d9bc).</summary>
public sealed class MagSvoTests
{
    private static (MagSvo Svo, MagCharacter Soldier) Service()
    {
        MagStatTable table = MagStatTable.Embedded(MagClientVersion.Patch212);
        MagCharacter soldier = new() { Name = "Raven1", Experience = 900 };
        soldier.RecordGame("GameType64", new Dictionary<string, long> { ["EnemiesKilled"] = 5, ["BattlesCompleted"] = 1 }, table);
        soldier.RecordGame("GameType128", new Dictionary<string, long> { ["EnemiesKilled"] = 2 }, table);
        MagCharacter other = new() { Name = "Valor1" };
        other.RecordGame("GameType64", new Dictionary<string, long> { ["EnemiesKilled"] = 1 }, table);
        MagSettings settings = new() { Protocol = MagProtocols.Patch212 };
        return (new MagSvo(settings, id => id == 7 ? soldier : null, () => [soldier, other], id => id == 7 ? "dyllan" : null), soldier);
    }

    private static XElement Get(MagSvo svo, string target)
    {
        MediusWebResponse response = svo.Serve(new MediusWebRequest { Target = target })!;
        Assert.Equal("text/xml", response.ContentType);
        return XDocument.Parse(Encoding.UTF8.GetString(response.Body)).Root!;
    }

    [Fact]
    public void The_login_names_the_account_and_says_it_succeeded()
    {
        XElement root = Get(Service().Svo, "/mag/svo/account/SP_Login_Submit_MAG.do?MediusAccountID=7&MediusAccountName=dyllan&applicationID=20231");
        Assert.Equal("xml", root.Name.LocalName.ToLowerInvariant());   // the client compares without case
        XElement first = root.Elements().First();
        Assert.Equal("7", first.Element("accountID")!.Value);
        Assert.Equal("acct_login_success", first.Element("status")!.Element("message")!.Value);
    }

    private static Dictionary<string, XElement> Stats(MagSvo svo, int gameMode) =>
        Get(svo, $"/mag/svo/stats/Stats_CareerStatsByID.do?PlayerID=7&gameMode={gameMode}").Elements().First()
            .Elements("stat").ToDictionary(s => s.Attribute("name")!.Value);

    [Fact]
    public void Both_character_stat_sets_are_the_whole_career_with_percentiles()
    {
        MagSvo svo = Service().Svo;
        // The client asks for sets 0 and 1 together and merges them into one table (2.12 0x72d9bc).
        foreach (int set in new[] { 0, 1 })
        {
            Dictionary<string, XElement> stats = Stats(svo, set);
            Assert.Equal("7", stats["ENEMIES KILLED"].Value);   // 5 + 2 over both game types
            Assert.Equal("50", stats["ENEMIES KILLED"].Attribute("percentile")!.Value);   // above 1 of the 2 soldiers
            Assert.Equal("900", stats["TOTAL EXPERIENCE"].Value);
            Assert.Equal("1", stats["BATTLES COMPLETED"].Value);
        }
    }

    [Fact]
    public void The_kill_death_ratio_is_sent_ten_thousand_times_over()
    {
        MagStatTable table = MagStatTable.Embedded(MagClientVersion.Patch212);
        MagCharacter soldier = new() { Name = "Raven1" };
        soldier.RecordGame("GameType64", new Dictionary<string, long> { ["EnemiesKilled"] = 28, ["Deaths"] = 25 }, table);
        MagSvo svo = new(new MagSettings { Protocol = MagProtocols.Patch212 }, id => id == 7 ? soldier : null, () => [soldier], _ => "dyllan");
        Assert.Equal("11200", Stats(svo, 0)["KILL DEATH RATIO"].Value);   // the client prints 1.12
    }

    [Fact]
    public void Weapon_stat_sets_are_empty_until_weapon_stats_are_kept()
    {
        foreach (int set in new[] { 2, 3, 4, 5, 6, 7 })
            Assert.Empty(Stats(Service().Svo, set));
    }

    [Fact]
    public void The_awards_blob_has_ribbon_counts_and_career_medals_as_the_client_parses_them()
    {
        MagStatTable table = MagStatTable.Embedded(MagClientVersion.Patch212);
        MagCharacter soldier = new() { Name = "Raven1" };
        soldier.AddRibbons([30, 30, 2]);
        // Medal 0 (MEDALS_Grim_Reaper) is 2000 career kills; medal 32 (MEDALS_Streaker) a 15-kill streak.
        soldier.RecordGame("GameType64", new Dictionary<string, long> { ["EnemiesKilled"] = 1500, ["KillStreakMax"] = 15 }, table);
        soldier.RecordGame("GameType128", new Dictionary<string, long> { ["EnemiesKilled"] = 500 }, table);
        MagSvo svo = new(new MagSettings { Protocol = MagProtocols.Patch212 }, id => id == 7 ? soldier : null, () => [soldier], _ => "dyllan");

        MediusWebResponse response = svo.Serve(new MediusWebRequest { Target = "/mag/svo/stats/Stats_BinaryStatsDownload_Submit.do?accountID=7&gameMode=0&blobType=1" })!;
        byte[] blob = response.Body;
        Assert.Equal(3 + 256 * 4 + 32, blob.Length);
        Assert.Equal(new byte[] { 0x90, 1, 1 }, blob[..3]);   // 0x72faf8 refuses anything else
        uint Count(int ribbon) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(3 + ribbon * 4));
        Assert.Equal(2u, Count(30));
        Assert.Equal(1u, Count(2));
        Assert.Equal(0u, Count(0));
        uint MedalWord(int word) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(3 + 1024 + word * 4));
        Assert.Equal(1u, MedalWord(0));          // medal 0: bit 0 of word 0
        Assert.Equal(1u, MedalWord(1));          // medal 32: bit 0 of word 1
    }

    [Fact]
    public void Other_blob_types_are_left_unanswered()
    {
        Assert.Null(Service().Svo.Serve(new MediusWebRequest { Target = "/mag/svo/stats/Stats_BinaryStatsDownload_Submit.do?accountID=7&gameMode=0&blobType=2" }));
    }

    [Fact]
    public void The_logout_is_answered()
    {
        MediusWebResponse? response = Service().Svo.Serve(new MediusWebRequest { Target = "/mag/svo/account/Account_Logout.do?" });
        Assert.Equal(200, response!.Status);
    }

    [Fact]
    public void Other_paths_are_left_to_the_other_services()
    {
        Assert.Null(Service().Svo.Serve(new MediusWebRequest { Target = "/killzone2/index" }));
    }
}
