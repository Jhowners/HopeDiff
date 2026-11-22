using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ApexCoach.Models;

namespace ApexCoach.Services;

public sealed class HighEloBuildService
{
    private const string McpEndpoint = "https://mcp-api.op.gg/mcp";
    private const double CacheTtlSeconds = 6 * 3600;

    private static readonly Dictionary<string, string> RoleMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TOP"] = "top",
        ["JUNGLE"] = "jungle",
        ["MID"] = "mid",
        ["ADC"] = "adc",
        ["SUPPORT"] = "support",
    };

    private static readonly string[] AnalysisFields =
    {
        "champion",
        "data.summary.average_stats.{tier,win_rate,pick_rate,ban_rate,play}",
        "data.starter_items.{ids[],play,win,pick_rate}",
        "data.boots.{ids[],play,win,pick_rate}",
        "data.core_items.{ids[],play,win,pick_rate}",
        "data.fourth_items[].{ids[],play,win,pick_rate}",
        "data.fifth_items[].{ids[],play,win,pick_rate}",
        "data.runes.{id,primary_page_id,primary_rune_ids[],secondary_page_id,secondary_rune_ids[],stat_mod_ids[],play,win,pick_rate}",
        "data.skill_masteries.{ids[],play,win}",
        "data.summoner_spells.{ids[],play,win}",
        "data.summary.positions[].counters[].{champion_name,play,win}",
    };

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, HighEloBuildData> _memCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<HighEloBuildData?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public HighEloBuildService(string cacheDir)
    {
        _cacheDir = cacheDir;
        Directory.CreateDirectory(_cacheDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HopeDiff/2.0");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
    }

    private static string CacheKey(string champId, string role, string? oppId = null) =>
        string.IsNullOrWhiteSpace(oppId)
            ? $"{champId}_{role.ToUpperInvariant()}"
            : $"{champId}_{role.ToUpperInvariant()}_vs_{oppId}";

    private string CachePath(string champId, string role, string? oppId = null) =>
        Path.Combine(_cacheDir, $"highelo_{CacheKey(champId, role, oppId)}.json");

    public HighEloBuildData? TryGetCached(string champId, string role, string? oppId = null)
    {
        if (string.IsNullOrWhiteSpace(champId) || string.IsNullOrWhiteSpace(role)) return null;
        string key = CacheKey(champId, role, oppId);
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (_memCache.TryGetValue(key, out var mem))
            return (mem.SchemaVersion >= 3 && (now - mem.FetchedAt) < CacheTtlSeconds) ? mem : null;

        string path = CachePath(champId, role, oppId);
        if (!File.Exists(path)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<HighEloBuildData>(File.ReadAllText(path));
            if (data != null && data.SchemaVersion >= 3 && data.HasValidBuild && (now - data.FetchedAt) < CacheTtlSeconds)
            {
                _memCache[key] = data;
                return data;
            }
        }
        catch { }
        return null;
    }

    public HighEloBuildData? TryGetStaleDiskFallback(string champId, string role, string? oppId = null)
    {
        if (string.IsNullOrWhiteSpace(champId) || string.IsNullOrWhiteSpace(role)) return null;
        foreach (var k in string.IsNullOrWhiteSpace(oppId) ? new[] { CacheKey(champId, role) } : new[] { CacheKey(champId, role, oppId), CacheKey(champId, role) })
        {
            if (_memCache.TryGetValue(k, out var mem)) return mem;
            string path = Path.Combine(_cacheDir, $"highelo_{k}.json");
            if (!File.Exists(path)) continue;
            try
            {
                var data = JsonSerializer.Deserialize<HighEloBuildData>(File.ReadAllText(path));
                if (data != null && data.HasValidBuild)
                {
                    _memCache[k] = data;
                    return data;
                }
            }
            catch { }
        }
        return null;
    }

    public Task<HighEloBuildData?> FetchBuildAsync(DataDragonService dd, string champId, string role, string? oppId = null, bool force = false)
    {
        if (!force)
        {
            var cached = TryGetCached(champId, role, oppId);
            if (cached != null) return Task.FromResult<HighEloBuildData?>(cached);
        }

        string key = CacheKey(champId, role, oppId);
        return _inFlight.GetOrAdd(key, async _ =>
        {
            try
            {
                return await FetchFromOpggInternalAsync(dd, champId, role, oppId);
            }
            finally
            {
                _inFlight.TryRemove(key, out var _);
            }
        });
    }

    private async Task<HighEloBuildData?> FetchFromOpggInternalAsync(DataDragonService dd, string champId, string role, string? oppId)
    {
        string opggChamp = ToOpggChampionKey(dd, champId);
        string opggPos = RoleMap.GetValueOrDefault(role, "mid");

        var chalTask = QueryTierAsync(dd, champId, role, opggChamp, opggPos, "challenger");
        var mplusTask = QueryTierAsync(dd, champId, role, opggChamp, opggPos, "master_plus");
        var muTask = !string.IsNullOrWhiteSpace(oppId)
            ? QueryMatchupGuideAsync(dd, champId, role, oppId!)
            : Task.FromResult<(List<HighEloBuildOption> Cores, List<HighEloBuildOption> Boots, List<HighEloBuildOption> Summs, List<int> Last)>((new(), new(), new(), new()));

        await Task.WhenAll(chalTask, mplusTask, muTask);

        var chal = await chalTask;
        var mplus = await mplusTask;
        var mu = await muTask;

        HighEloBuildData? chosen = null;
        if (chal != null && chal.Games >= 30 && chal.CoreItems.Count >= 3)
        {
            chosen = chal;
            if (mplus != null)
            {
                foreach (var sid in mplus.SituationalItems)
                    if (!chosen.CoreItems.Contains(sid) && !chosen.SituationalItems.Contains(sid))
                        chosen.SituationalItems.Add(sid);
            }
        }
        else if (mplus != null && mplus.HasValidBuild)
        {
            chosen = mplus;
            if (chal != null && chal.Games >= 15)
            {
                if (chal.BootsIds.Count > 0 && !chosen.BootsIds.Contains(chal.BootsIds[0]))
                    chosen.BootsIds.Insert(0, chal.BootsIds[0]);
            }
        }
        else if (chal != null && chal.HasValidBuild)
        {
            chosen = chal;
        }

        if (chosen == null) return TryGetStaleDiskFallback(champId, role, oppId);

        chosen.LaneOpponentId = oppId ?? "";
        if (mu.Cores.Count > 0) chosen.CoreOptions = mu.Cores;
        if (mu.Boots.Count > 0) chosen.BootOptions = mu.Boots;
        if (mu.Summs.Count > 0) chosen.SummonerOptions = mu.Summs;
        foreach (var lid in mu.Last)
            if (!chosen.CoreItems.Contains(lid) && !chosen.SituationalItems.Contains(lid))
                chosen.SituationalItems.Add(lid);

        if (chosen.CoreOptions.Count == 0 && chosen.CoreItems.Count >= 3)
        {
            chosen.CoreOptions.Add(new HighEloBuildOption
            {
                Items = new List<int>(chosen.CoreItems),
                Games = chosen.Games,
                Wins = (int)Math.Round(chosen.WinRate * chosen.Games / 100.0),
                PickRate = chosen.PickRate / 100.0,
            });
        }

        chosen.SituationalItems = chosen.SituationalItems
            .Where(id => !chosen.CoreItems.Contains(id))
            .Distinct()
            .Take(6)
            .ToList();

        _memCache[CacheKey(champId, role, oppId)] = chosen;
        try
        {
            var json = JsonSerializer.Serialize(chosen, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(CachePath(champId, role, oppId), json);
        }
        catch { }

        return chosen;
    }

    private static bool IsFinishedLegendary(DataDragonService dd, int id)
    {
        if (id <= 0 || id == 1082 || id == 2003 || id == 2055) return false;
        return dd.ItemsById.TryGetValue(id.ToString(), out var info)
            ? (!info.Tags.Contains("Boots") && info.TotalGold >= 1900)
            : id >= 2500;
    }

    private static List<int> BuildStarterList(IEnumerable<int> rawStart, IEnumerable<int> rawCore, string role)
    {
        var starters = new List<int>();
        if (role.Equals("SUPPORT", StringComparison.OrdinalIgnoreCase)) starters.Add(3865);
        var startList = rawStart.ToList();
        foreach (int id in startList)
        {
            if (id > 0 && id != 2003 && !starters.Contains(id))
                starters.Add(id);
        }
        if (rawCore.Contains(3070) && !starters.Contains(3070)) starters.Add(3070);
        if (startList.Contains(2003) && !starters.Contains(2003)) starters.Add(2003);
        return starters;
    }

    private async Task<(List<HighEloBuildOption> Cores, List<HighEloBuildOption> Boots, List<HighEloBuildOption> Summs, List<int> Last)> QueryMatchupGuideAsync(
        DataDragonService dd, string champId, string role, string opponentId)
    {
        var cores = new List<HighEloBuildOption>();
        var boots = new List<HighEloBuildOption>();
        var summs = new List<HighEloBuildOption>();
        var last = new List<int>();
        try
        {
            var payload = new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new
                {
                    name = "lol_get_lane_matchup_guide",
                    arguments = new
                    {
                        lang = "en_US",
                        position = RoleMap.GetValueOrDefault(role, "mid"),
                        my_champion = ToOpggChampionKey(dd, champId),
                        opponent_champion = ToOpggChampionKey(dd, opponentId),
                    },
                },
            };
            string? text = await PostMcpAsync(payload);
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{')) return (cores, boots, summs, last);

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("result", out _) && !doc.RootElement.TryGetProperty("data", out _))
            {
                // `text` already starts with {"lang":..., "data":...}
            }
            if (!doc.RootElement.TryGetProperty("data", out var data)) return (cores, boots, summs, last);

            static List<HighEloBuildOption> ParseOpts(JsonElement d, string prop, Func<int, bool>? filter = null)
            {
                var list = new List<HighEloBuildOption>();
                if (!d.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
                foreach (var el in arr.EnumerateArray())
                {
                    var ids = new List<int>();
                    if (el.TryGetProperty("ids", out var idArr) && idArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var x in idArr.EnumerateArray())
                        {
                            int id = x.GetInt32();
                            if (id > 0 && (filter == null || filter(id)) && !ids.Contains(id)) ids.Add(id);
                        }
                    }
                    int play = el.TryGetProperty("play", out var pl) ? pl.GetInt32() : 0;
                    int win = el.TryGetProperty("win", out var wn) ? wn.GetInt32() : 0;
                    double pr = el.TryGetProperty("pick_rate", out var prEl) ? prEl.GetDouble() : 0;
                    if (ids.Count > 0 && play > 0)
                        list.Add(new HighEloBuildOption { Items = ids, Games = play, Wins = win, PickRate = pr });
                }
                return list;
            }

            cores = ParseOpts(data, "core_items", id => IsFinishedLegendary(dd, id))
                .Where(o => o.Items.Count >= 3)
                .Take(6)
                .ToList();
            boots = ParseOpts(data, "boots").Take(4).ToList();
            summs = ParseOpts(data, "summoner_spells").Where(o => o.Items.Count >= 2).Take(4).ToList();
            foreach (var lOpt in ParseOpts(data, "last_items", id => IsFinishedLegendary(dd, id)))
                foreach (int id in lOpt.Items)
                    if (!last.Contains(id)) last.Add(id);
        }
        catch { }
        return (cores, boots, summs, last);
    }

    private async Task<HighEloBuildData?> QueryTierAsync(
        DataDragonService dd, string champId, string role, string opggChamp, string opggPos, string tier)
    {
        try
        {
            var payload = new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "lol_get_champion_analysis",
                    arguments = new
                    {
                        game_mode = "ranked",
                        champion = opggChamp,
                        position = opggPos,
                        tier,
                        lang = "en_US",
                        desired_output_fields = AnalysisFields,
                    },
                },
            };

            string? text = await PostMcpAsync(payload);
            if (string.IsNullOrWhiteSpace(text)) return null;

            var rootObj = OpggMcpAstParser.Parse(text) as OpggNode;
            var dataNode = rootObj?.GetNode("data");
            if (dataNode == null) return null;

            var res = new HighEloBuildData
            {
                ChampId = champId,
                Role = role.ToUpperInvariant(),
                SourceTier = tier,
                FetchedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };

            var avg = dataNode.GetNode("summary")?.GetNode("average_stats");
            if (avg != null)
            {
                res.Games = avg.GetInt("play");
                res.WinRate = Math.Round(avg.GetDouble("win_rate") * 100.0, 1);
                res.PickRate = Math.Round(avg.GetDouble("pick_rate") * 100.0, 1);
                res.BanRate = Math.Round(avg.GetDouble("ban_rate") * 100.0, 1);
            }

            var coreRaw = dataNode.GetNode("core_items")?.GetIntList("ids") ?? new List<int>();
            foreach (int id in coreRaw)
            {
                if (IsFinishedLegendary(dd, id) && !res.CoreItems.Contains(id))
                    res.CoreItems.Add(id);
            }

            var startRaw = dataNode.GetNode("starter_items")?.GetIntList("ids") ?? new List<int>();
            res.StarterIds = BuildStarterList(startRaw, coreRaw, role);

            var fourth = CollectOptionItems(dataNode.GetNodeList("fourth_items"), id => IsFinishedLegendary(dd, id));
            var fifth = CollectOptionItems(dataNode.GetNodeList("fifth_items"), id => IsFinishedLegendary(dd, id));

            foreach (int id in fourth)
            {
                if (res.CoreItems.Count < 3 && !res.CoreItems.Contains(id))
                    res.CoreItems.Add(id);
                else if (!res.CoreItems.Contains(id) && !res.SituationalItems.Contains(id))
                    res.SituationalItems.Add(id);
            }
            foreach (int id in fifth)
            {
                if (!res.CoreItems.Contains(id) && !res.SituationalItems.Contains(id))
                    res.SituationalItems.Add(id);
            }

            var bootsRaw = dataNode.GetNode("boots")?.GetIntList("ids") ?? new List<int>();
            res.BootsIds = bootsRaw.Where(id => id > 0).Distinct().ToList();

            var sumRaw = dataNode.GetNode("summoner_spells")?.GetIntList("ids") ?? new List<int>();
            res.SummonerIds = sumRaw.Where(id => id > 0).Distinct().Take(2).ToList();

            var skRaw = dataNode.GetNode("skill_masteries")?.GetStringList("ids") ?? new List<string>();
            if (skRaw.Count >= 3)
                res.SkillMax = string.Join(" > ", skRaw.Take(3).Select(s => s.ToUpperInvariant()));

            var runeNode = dataNode.GetNode("runes");
            if (runeNode != null)
            {
                res.PrimaryTree = runeNode.GetInt("primary_page_id");
                res.SecondaryTree = runeNode.GetInt("secondary_page_id");
                var pIds = runeNode.GetIntList("primary_rune_ids");
                var sIds = runeNode.GetIntList("secondary_rune_ids");
                var mIds = runeNode.GetIntList("stat_mod_ids");
                res.Perks = pIds.Concat(sIds).Concat(mIds).Where(id => id > 0).ToList();
            }

            foreach (var pos in dataNode.GetNode("summary")?.GetNodeList("positions") ?? new List<OpggNode>())
            {
                foreach (var c in pos.GetNodeList("counters"))
                {
                    int play = c.GetInt("play");
                    int win = c.GetInt("win");
                    string cname = c.GetString("champion_name");
                    if (play > 0 && !string.IsNullOrEmpty(cname))
                    {
                        res.MatchupCounters.Add(new HighEloCounterEntry
                        {
                            ChampName = cname,
                            Games = play,
                            WinRateVs = Math.Round(win * 100.0 / play, 1),
                        });
                    }
                }
            }

            return res.HasValidBuild ? res : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<Dictionary<string, ChallengerChampStat>> FetchLaneMetaStatsAsync(DataDragonService dd)
    {
        var result = new Dictionary<string, ChallengerChampStat>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var payload = new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new
                {
                    name = "lol_list_lane_meta_champions",
                    arguments = new
                    {
                        lang = "en_US",
                        desired_output_fields = new[]
                        {
                            "data.positions.top[].{champion,tier,win_rate,play}",
                            "data.positions.jungle[].{champion,tier,win_rate,play}",
                            "data.positions.mid[].{champion,tier,win_rate,play}",
                            "data.positions.adc[].{champion,tier,win_rate,play}",
                            "data.positions.support[].{champion,tier,win_rate,play}",
                        },
                    },
                },
            };

            string? text = await PostMcpAsync(payload);
            if (string.IsNullOrWhiteSpace(text)) return result;

            var rootObj = OpggMcpAstParser.Parse(text) as OpggNode;
            var posNode = rootObj?.GetNode("data")?.GetNode("positions");
            if (posNode == null) return result;

            foreach (var field in posNode.Fields.Values)
            {
                if (field is not List<object?> list) continue;
                foreach (var entry in list.OfType<OpggNode>())
                {
                    string rawName = entry.GetString("champion");
                    int play = entry.GetInt("play");
                    double wr = entry.GetDouble("win_rate");
                    string? cid = dd.ResolveChampionId(rawName);
                    if (string.IsNullOrEmpty(cid) || play <= 0) continue;

                    int wins = (int)Math.Round(wr * play);
                    if (!result.TryGetValue(cid, out var cur) || play > cur.Games)
                    {
                        result[cid] = new ChallengerChampStat
                        {
                            ChampId = cid,
                            Games = play,
                            Wins = wins,
                        };
                    }
                }
            }
        }
        catch { }
        return result;
    }

    private async Task<string?> PostMcpAsync(object payload)
    {
        var body = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, McpEndpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var resp = await _http.SendAsync(req);
        if (!resp.IsSuccessStatusCode) return null;

        var raw = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("result", out var r) &&
            r.TryGetProperty("content", out var c) &&
            c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0)
        {
            return c[0].TryGetProperty("text", out var t) ? t.GetString() : null;
        }
        return null;
    }

    private static List<int> CollectOptionItems(List<OpggNode> nodes, Func<int, bool> filter)
    {
        var items = new List<int>();
        foreach (var node in nodes)
        {
            foreach (int id in node.GetIntList("ids"))
            {
                if (filter(id) && !items.Contains(id))
                    items.Add(id);
            }
        }
        return items;
    }

    public static string ToOpggChampionKey(DataDragonService dd, string champId)
    {
        if (champId.Equals("MonkeyKing", StringComparison.OrdinalIgnoreCase)) return "MONKEYKING";
        if (champId.Equals("Nunu", StringComparison.OrdinalIgnoreCase)) return "NUNU";

        string clean = dd.ChampionsById.TryGetValue(champId, out var info) ? info.Id : champId;
        var sb = new StringBuilder();
        for (int i = 0; i < clean.Length; i++)
        {
            char c = clean[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(clean[i - 1]) || (i + 1 < clean.Length && char.IsLower(clean[i + 1]))))
                sb.Append('_');
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }
}

internal sealed class OpggNode
{
    public string TypeName { get; }
    public Dictionary<string, object?> Fields { get; }

    public OpggNode(string typeName, Dictionary<string, object?> fields)
    {
        TypeName = typeName;
        Fields = fields;
    }

    public OpggNode? GetNode(string key) => Fields.TryGetValue(key, out var v) ? v as OpggNode : null;

    public List<OpggNode> GetNodeList(string key) =>
        Fields.TryGetValue(key, out var v) && v is List<object?> list
            ? list.OfType<OpggNode>().ToList()
            : new List<OpggNode>();

    public List<int> GetIntList(string key)
    {
        var res = new List<int>();
        if (!Fields.TryGetValue(key, out var v) || v is not List<object?> list) return res;
        foreach (var item in list)
        {
            if (item is double d) res.Add((int)Math.Round(d));
            else if (item is long l) res.Add((int)l);
        }
        return res;
    }

    public List<string> GetStringList(string key)
    {
        var res = new List<string>();
        if (!Fields.TryGetValue(key, out var v) || v is not List<object?> list) return res;
        foreach (var item in list)
            if (item is string s) res.Add(s);
        return res;
    }

    public int GetInt(string key)
    {
        if (!Fields.TryGetValue(key, out var v)) return 0;
        if (v is double d) return (int)Math.Round(d);
        if (v is long l) return (int)l;
        return 0;
    }

    public double GetDouble(string key)
    {
        if (!Fields.TryGetValue(key, out var v)) return 0;
        if (v is double d) return d;
        if (v is long l) return l;
        return 0;
    }

    public string GetString(string key) =>
        Fields.TryGetValue(key, out var v) && v is string s ? s : "";
}

internal static class OpggMcpAstParser
{
    public static object? Parse(string raw)
    {
        var schemas = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string? body = null;

        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed.StartsWith("class ", StringComparison.Ordinal))
            {
                int colon = trimmed.IndexOf(':');
                if (colon > 6)
                {
                    string cls = trimmed[6..colon].Trim();
                    string[] flds = trimmed[(colon + 1)..]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    schemas[cls] = flds;
                }
            }
            else
            {
                body = body == null ? trimmed : $"{body} {trimmed}";
            }
        }

        if (string.IsNullOrEmpty(body)) return null;
        int pos = 0;
        return ParseValue(body, ref pos, schemas);
    }

    private static void SkipWs(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
    }

    private static object? ParseValue(string s, ref int pos, Dictionary<string, string[]> schemas)
    {
        SkipWs(s, ref pos);
        if (pos >= s.Length) return null;

        char ch = s[pos];
        if (ch == '"') return ParseString(s, ref pos);
        if (ch == '[') return ParseArray(s, ref pos, schemas);
        if (ch == '-' || char.IsDigit(ch)) return ParseNumber(s, ref pos);

        int start = pos;
        while (pos < s.Length && (char.IsLetterOrDigit(s[pos]) || s[pos] == '_')) pos++;
        string ident = s[start..pos];

        SkipWs(s, ref pos);
        if (pos < s.Length && s[pos] == '(')
        {
            pos++; // skip '('
            var args = new List<object?>();
            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ')') { pos++; break; }
                args.Add(ParseValue(s, ref pos, schemas));
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ',') pos++;
            }

            var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (schemas.TryGetValue(ident, out var names))
            {
                for (int i = 0; i < Math.Min(names.Length, args.Count); i++)
                    fields[names[i]] = args[i];
            }
            return new OpggNode(ident, fields);
        }

        if (ident == "true") return true;
        if (ident == "false") return false;
        if (ident == "null") return null;
        return ident;
    }

    private static string ParseString(string s, ref int pos)
    {
        pos++; // skip opening '"'
        var sb = new StringBuilder();
        while (pos < s.Length)
        {
            char c = s[pos++];
            if (c == '\\' && pos < s.Length) sb.Append(s[pos++]);
            else if (c == '"') break;
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static List<object?> ParseArray(string s, ref int pos, Dictionary<string, string[]> schemas)
    {
        pos++; // skip '['
        var list = new List<object?>();
        while (pos < s.Length)
        {
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == ']') { pos++; break; }
            list.Add(ParseValue(s, ref pos, schemas));
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == ',') pos++;
        }
        return list;
    }

    private static object ParseNumber(string s, ref int pos)
    {
        int start = pos;
        if (s[pos] == '-') pos++;
        while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] == '.')) pos++;
        var slice = s[start..pos];
        if (!slice.Contains('.') && long.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            return l;
        return double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0;
    }
}
