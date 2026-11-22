using System.Security;
using System.Text;
using Plugin.Medius.Extensions.Killzone2;
using Plugin.Medius.Web;

namespace Plugin.Medius.Extensions.Mag;

/// <summary>
/// MAG's SVO service: the stats pages the 2.12 client reads over HTTP
/// (scertHttpClient 3.04.51) from its universe's SvoUrl, joined to each page
/// as "%s/%s". Formats from the 2.12 mage_g [C]:
/// <list type="bullet">
/// <item>Login (NetStatsQueryMgr, request 0x11e43c): account/SP_Login_Submit_MAG.do
/// with MediusAccountID, MediusAccountName and applicationID. The answer
/// (0x11fc28) is a document whose root is named "xml" (compared without case,
/// 0xaf21a8), whose first element holds an <c>accountID</c> (decimal) and a
/// <c>status</c> with a <c>message</c> of <c>acct_login_success</c>.</item>
/// <item>Career stats (MagAccountStatsQuery, URL 0x72ea74, query 0x72e850):
/// stats/Stats_CareerStatsByID.do?PlayerID=&lt;account&gt;&amp;gameMode=&lt;set&gt;
/// (Monthly and Weekly are the same with other pages). The answer (0x72d9bc):
/// a root, an element in it, and in that one <c>stat</c> element per stat with
/// a <c>name</c> attribute (the stat's SVO name, character_stats.zpr's SVO,
/// which 0x726448 compares with the string each loaded stat entry holds; id
/// below 138), an optional <c>percentile</c> attribute and the value as
/// decimal text; the names "GAME POINTS" and "OVERALL POINTS" are skipped.</item>
/// <item>PlayerID is the soldier record's m_accountID (2.12 0x70bc8 reads record
/// +0x1d0), which the lobby sets to the owning account. gameMode is a stat set,
/// not a game type (<see cref="CharacterStatSets"/>).</item>
/// <item>The binary blobs (stats/Stats_BinaryStatsDownload_Submit.do: accountID,
/// gameMode, blobType): the awards blob (blobType 1, <see cref="AwardsBlob"/>) is
/// served; the stat trends and weapons blobs aren't yet.</item>
/// </list>
/// The response MAC is the SVO client's (<see cref="SvoMac"/>; the 2.12 key
/// is the same string as Killzone 2's, at 0x12681a8).
/// </summary>
public sealed class MagSvo(MagSettings settings, Func<int, MagCharacter?> characterOf, Func<IEnumerable<MagCharacter>> characters,
    Func<int, string?> accountName)
{
    public const string LoginPage = "account/SP_Login_Submit_MAG.do";
    public const string CareerPage = "stats/Stats_CareerStatsByID.do";
    public const string MonthlyPage = "stats/Stats_MonthlyStatsByID.do";
    public const string WeeklyPage = "stats/Stats_WeeklyStatsByID.do";
    public const string BlobPage = "stats/Stats_BinaryStatsDownload_Submit.do";
    public const string LogoutPage = "account/Account_Logout.do";

    /// <summary>The SVO client's response MAC key (2.12 0x12681a8).</summary>
    public const string ResponseMacKey = "sp9ck0348sld00000000000000000000";

    /// <summary>The answer for a request under <see cref="MagSettings.SvoPath"/>; null for any other path.</summary>
    public MediusWebResponse? Serve(MediusWebRequest request)
    {
        string root = settings.SvoPath.TrimEnd('/') + "/";
        if (!request.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return null;
        string page = request.Path[root.Length..];
        MediusWebResponse? response = page switch
        {
            LoginPage => Login(request),
            CareerPage or MonthlyPage or WeeklyPage => Stats(request, page),
            BlobPage => Blob(request),
            // Sent as the client logs out; no code reads an answer [C: the URL at 2.12
            // 0x1209e08 has no TOC load], so a plain success is enough.
            LogoutPage => Xml("<SP_Logout><status><message>acct_logout_success</message></status></SP_Logout>"),
            _ => null,
        };
        Log.Information("[medius/mag] SVO {Request} from {Remote}: {Result}", request, request.Remote,
            response is null ? "not served" : $"{response.Body.Length} bytes");
        if (response is null || request.Headers.GetValueOrDefault("x-svomac") is not { } mac)
            return response;
        Dictionary<string, string> headers = new(response.Headers) { ["X-SVOMac"] = SvoMac.Response(mac.Trim().ToLowerInvariant(), ResponseMacKey) };
        return new MediusWebResponse { Status = response.Status, ContentType = response.ContentType, Body = response.Body, Headers = headers, SetCookies = response.SetCookies };
    }

    /// <summary>The fields of a request: its query, and a form body if it has one.</summary>
    private static Dictionary<string, string> Fields(MediusWebRequest request)
    {
        Dictionary<string, string> fields = new(request.Query, StringComparer.OrdinalIgnoreCase);
        if (request.Body.Length > 0 && !request.Body.Contains((byte)0))
            foreach ((string key, string value) in MediusWebRequest.ParseQuery(Encoding.ASCII.GetString(request.Body)))
                fields[key] = value;
        return fields;
    }

    /// <summary>The SVO login: the account the client names, if the lobby knows it.</summary>
    private MediusWebResponse Login(MediusWebRequest request)
    {
        Dictionary<string, string> fields = Fields(request);
        int accountId = int.TryParse(fields.GetValueOrDefault("MediusAccountID"), out int id) ? id : 0;
        bool known = accountName(accountId) is not null;
        Log.Information("[medius/mag] SVO login of account {Account} ({Name}, application {App}): {Result}", accountId,
            fields.GetValueOrDefault("MediusAccountName"), fields.GetValueOrDefault("applicationID"), known ? "ok" : "unknown account");
        string message = known ? "acct_login_success" : "acct_login_failure";
        return Xml($"<SP_Login><accountID>{accountId}</accountID><status><message>{message}</message></status></SP_Login>");
    }

    /// <summary>
    /// The stat sets the client asks for by gameMode (the SVO's name; it is not a
    /// game type). Cmd_QueryCharacterStats (2.12 0xac608) asks for 0 and 1 together,
    /// and the parser (0x72d9bc) writes both into the one character stat table, so
    /// between them they are the soldier's whole career. Cmd_QueryWeaponStats
    /// (0xac494) asks for 2 and 3, 4 and 5, or 6 and 7 by weapon category; those
    /// stats are named per weapon (parsed by 0x72d288) and aren't kept yet.
    /// </summary>
    public const int CharacterStatSets = 2;

    /// <summary>
    /// A stats page: for a character stat set (<see cref="CharacterStatSets"/>), the
    /// player's career over every game type, each stat with its percentile among the
    /// lobby's soldiers; for any other set, no stats. The monthly and weekly pages
    /// get the career too, as nothing is kept by period.
    /// </summary>
    private MediusWebResponse Stats(MediusWebRequest request, string page)
    {
        Dictionary<string, string> fields = Fields(request);
        int accountId = int.TryParse(fields.GetValueOrDefault("PlayerID"), out int id) ? id : 0;
        bool characterSet = int.TryParse(fields.GetValueOrDefault("gameMode"), out int set) && set is >= 0 and < CharacterStatSets;
        StringBuilder xml = new("<STATS>");
        if (!characterSet)
            Log.Information("[medius/mag] SVO {Page} for account {Account}, gameMode {Mode}: weapon stats aren't kept; none sent",
                page, accountId, fields.GetValueOrDefault("gameMode"));
        else if (characterOf(accountId) is { } soldier)
        {
            Dictionary<string, long> mine = StatsOf(soldier);
            List<Dictionary<string, long>> everyone = [.. characters().Select(StatsOf)];
            foreach ((string name, MagStatInfo info) in Table.Stats.OrderBy(s => s.Value.Id))
            {
                if (info.Svo is null || !mine.TryGetValue(name, out long value))
                    continue;
                int below = everyone.Count(s => s.GetValueOrDefault(name) < value);
                int percentile = everyone.Count == 0 ? 0 : below * 100 / everyone.Count;
                xml.Append($"<stat name=\"{SecurityElement.Escape(info.Svo)}\" percentile=\"{percentile}\">{value}</stat>");
            }
            Log.Information("[medius/mag] SVO {Page} of {Name} (account {Account}, gameMode {Mode}): {Count} stats",
                page, soldier.Name, accountId, set, mine.Count);
        }
        else
            Log.Information("[medius/mag] SVO {Page} for account {Account}: no soldier", page, accountId);
        return Xml(xml.Append("</STATS>").ToString());
    }

    /// <summary>The client's stats, their SVO names and update rules.</summary>
    private MagStatTable Table => MagStatTable.Embedded(settings.Version);

    /// <summary>
    /// kStatDisplayFloat and kStatDisplayPercent values go on the wire as integers
    /// ten thousand times the value: the client's formatter (2.12 0x726258) prints
    /// value / 10000 with "%.2f" (and × 100 with "%.2f%%" for a percent).
    /// </summary>
    public const double FixedPointScale = 10000;

    /// <summary>
    /// A soldier's career over every game type, as each stat's UpdateType says, plus
    /// the Custom stats the lobby works out: TotalExperience from the soldier and
    /// KillDeathRatio from its kills and deaths (kills alone before any death).
    /// </summary>
    private Dictionary<string, long> StatsOf(MagCharacter soldier)
    {
        Dictionary<string, long> stats;
        lock (soldier)
            stats = soldier.CareerStats.Values.SelectMany(c => c.Keys).Distinct().ToDictionary(n => n, n => soldier.CareerStat(n, Table));
        stats["TotalExperience"] = soldier.Experience;
        long kills = stats.GetValueOrDefault("EnemiesKilled"), deaths = stats.GetValueOrDefault("Deaths");
        stats["KillDeathRatio"] = (long)Math.Round(kills * FixedPointScale / Math.Max(deaths, 1));
        return stats;
    }

    /// <summary>MagAwardsBlobQuery's blobType (2.12 0x72f834 passes 1).</summary>
    public const int AwardsBlobType = 1;

    /// <summary>A binary stats blob; only the awards blob is kept, and an unknown soldier gets an empty one.</summary>
    private MediusWebResponse? Blob(MediusWebRequest request)
    {
        Dictionary<string, string> fields = Fields(request);
        int accountId = int.TryParse(fields.GetValueOrDefault("accountID"), out int id) ? id : 0;
        if (!int.TryParse(fields.GetValueOrDefault("blobType"), out int type) || type != AwardsBlobType)
        {
            Log.Information("[medius/mag] SVO blob type {Type} for account {Account} isn't kept", fields.GetValueOrDefault("blobType"), accountId);
            return null;
        }
        MagCharacter? soldier = characterOf(accountId);
        Dictionary<int, int> ribbons;
        List<int> medals;
        if (soldier is null)
            (ribbons, medals) = ([], []);
        else
        {
            lock (soldier)
                ribbons = new(soldier.Ribbons);
            medals = [.. MagAwardTable.Embedded(settings.Version).MedalsWon(StatsOf(soldier))];
        }
        Log.Information("[medius/mag] SVO awards of {Name} (account {Account}): ribbons {Ribbons}; medals {Medals}",
            soldier?.Name ?? "(no soldier)", accountId,
            ribbons.Count == 0 ? "none" : string.Join(", ", ribbons.OrderBy(r => r.Key).Select(r => $"{r.Key}×{r.Value}")),
            medals.Count == 0 ? "none" : string.Join(", ", medals));
        return MediusWebResponse.Binary(AwardsBlob(ribbons, medals));
    }

    public const int AwardSlots = 256;

    /// <summary>
    /// The awards blob as MagAwardsBlobCacheEntry's parser (2.12 0x72faf8) reads it:
    /// three bytes that must be 0x90, 1, 1; then each ribbon's count, 256 u32 by
    /// ribbon index (AwardsBlobRibbonCount, 0x72f910); then the medals, 256 bits as
    /// 8 u32, medal i at bit i &amp; 31 of word i &gt;&gt; 5 (AwardsBlobHasMedal, 0x72f968).
    /// The reader is a bit stream that copies bytes as they are, so the values are
    /// big-endian and, all being byte-aligned, unpadded.
    /// </summary>
    public static byte[] AwardsBlob(IReadOnlyDictionary<int, int> ribbons, IEnumerable<int> medals)
    {
        byte[] blob = new byte[3 + AwardSlots * 4 + AwardSlots / 8];
        blob[0] = 0x90;
        blob[1] = 1;
        blob[2] = 1;
        foreach ((int ribbon, int count) in ribbons)
            if (ribbon is >= 0 and < AwardSlots)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(3 + ribbon * 4), (uint)Math.Max(count, 0));
        int medalWords = 3 + AwardSlots * 4;
        foreach (int medal in medals)
            if (medal is >= 0 and < AwardSlots)
            {
                Span<byte> word = blob.AsSpan(medalWords + (medal >> 5) * 4, 4);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(word,
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(word) | 1u << (medal & 31));
            }
        return blob;
    }

    private static MediusWebResponse Xml(string element) => new()
    {
        ContentType = "text/xml",
        Body = Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<XML>{element}</XML>"),
    };
}
