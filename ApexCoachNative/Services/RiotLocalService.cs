using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ApexCoach.Models;

namespace ApexCoach.Services;

public sealed class RiotLocalService
{
    private static readonly Dictionary<string, string> RoleMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["top"] = "TOP",
        ["jungle"] = "JUNGLE",
        ["middle"] = "MID",
        ["mid"] = "MID",
        ["bottom"] = "ADC",
        ["utility"] = "SUPPORT",
        ["support"] = "SUPPORT",
    };

    private readonly HttpClient _localHttp;
    private readonly string _leagueDir;
    private string? _cachedLockfilePath;

    public RiotLocalService(string? leagueDir = null)
    {
        _leagueDir = leagueDir ?? @"D:\Riot Games\League of Legends";
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        _localHttp = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(750) };
    }

    private string? FindLockfile()
    {
        if (!string.IsNullOrEmpty(_cachedLockfilePath) && File.Exists(_cachedLockfilePath))
            return _cachedLockfilePath;

        var candidates = new List<string>
        {
            Path.Combine(_leagueDir, "lockfile"),
            @"D:\Riot Games\League of Legends\lockfile",
            @"C:\Riot Games\League of Legends\lockfile",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Riot Games", "League of Legends", "lockfile"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Riot Games", "League of Legends", "lockfile"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "lockfile")),
        };

        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType == DriveType.Fixed && d.IsReady)
                    candidates.Add(Path.Combine(d.RootDirectory.FullName, "Riot Games", "League of Legends", "lockfile"));
            }
        }
        catch { }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                _cachedLockfilePath = path;
                return path;
            }
        }

        try
        {
            foreach (var procName in new[] { "LeagueClientUx", "LeagueClient" })
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        var exe = proc.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe))
                        {
                            var dir = Path.GetDirectoryName(exe);
                            if (!string.IsNullOrEmpty(dir))
                            {
                                var lf = Path.Combine(dir, "lockfile");
                                if (File.Exists(lf))
                                {
                                    _cachedLockfilePath = lf;
                                    return lf;
                                }
                            }
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
        }
        catch { }

        return null;
    }

    private (int Port, string AuthHeader, string Protocol)? ReadLockfile()
    {
        var lf = FindLockfile();
        if (lf == null) return null;
        try
        {
            using var fs = new FileStream(lf, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var raw = sr.ReadToEnd().Trim();
            var parts = raw.Split(':');
            if (parts.Length < 5 || !int.TryParse(parts[2], out int port)) return null;
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"riot:{parts[3]}"));
            return (port, $"Basic {token}", parts[4]);
        }
        catch { return null; }
    }

    private async Task<(int Status, JsonDocument? Doc)> LcuRequestAsync(HttpMethod method, string endpoint, object? payload = null)
    {
        var creds = ReadLockfile();
        if (creds == null) return (0, null);
        var (port, auth, proto) = creds.Value;
        using var req = new HttpRequestMessage(method, $"{proto}://127.0.0.1:{port}{endpoint}");
        req.Headers.Add("Authorization", auth);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (payload != null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }
        try
        {
            using var resp = await _localHttp.SendAsync(req);
            int code = (int)resp.StatusCode;
            var body = await resp.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body)) return (code, null);
            return (code, JsonDocument.Parse(body));
        }
        catch
        {
            return (0, null);
        }
    }

    public async Task<bool> IsLcuConnectedAsync()
    {
        var (status, doc) = await LcuRequestAsync(HttpMethod.Get, "/lol-summoner/v1/current-summoner");
        doc?.Dispose();
        return status == 200;
    }

    public async Task<ChampSelectState> GetChampSelectStateAsync()
    {
        var (status, doc) = await LcuRequestAsync(HttpMethod.Get, "/lol-champ-select/v1/session");
        if (status != 200 || doc == null)
        {
            doc?.Dispose();
            return new ChampSelectState { Active = false };
        }
        using (doc)
        {
            var root = doc.RootElement;
            int localCell = root.TryGetProperty("localPlayerCellId", out var lc) ? lc.GetInt32() : -1;
            string phase = root.TryGetProperty("timer", out var tmr) && tmr.TryGetProperty("phase", out var ph)
                ? (ph.GetString() ?? "")
                : "";

            var cs = new ChampSelectState { Active = true, Phase = phase };
            if (root.TryGetProperty("myTeam", out var myTeam) && myTeam.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in myTeam.EnumerateArray())
                {
                    var posRaw = m.TryGetProperty("assignedPosition", out var ap) ? (ap.GetString() ?? "") : "";
                    var role = RoleMap.TryGetValue(posRaw, out var mapped) ? mapped : "";
                    int cid = m.TryGetProperty("championId", out var cEl) ? cEl.GetInt32() : 0;
                    int hov = m.TryGetProperty("championPickIntent", out var hEl) ? hEl.GetInt32() : 0;
                    int cellId = m.TryGetProperty("cellId", out var idEl) ? idEl.GetInt32() : -1;
                    cs.Allies.Add(new ChampSelectMember { CellId = cellId, Role = role, ChampKey = cid, HoverKey = hov });
                    if (cellId == localCell)
                    {
                        cs.MyRole = role;
                        cs.MyChampKey = cid;
                        cs.MyHoverKey = hov;
                    }
                }
            }
            if (root.TryGetProperty("theirTeam", out var theirTeam) && theirTeam.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in theirTeam.EnumerateArray())
                {
                    var posRaw = m.TryGetProperty("assignedPosition", out var ap) ? (ap.GetString() ?? "") : "";
                    var role = RoleMap.TryGetValue(posRaw, out var mapped) ? mapped : "";
                    int cid = m.TryGetProperty("championId", out var cEl) ? cEl.GetInt32() : 0;
                    int hov = m.TryGetProperty("championPickIntent", out var hEl) ? hEl.GetInt32() : 0;
                    int cellId = m.TryGetProperty("cellId", out var idEl) ? idEl.GetInt32() : -1;
                    cs.Enemies.Add(new ChampSelectMember { CellId = cellId, Role = role, ChampKey = cid, HoverKey = hov });
                }
            }
            if (root.TryGetProperty("bans", out var bansObj) && bansObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "myTeamBans", "theirTeamBans" })
                {
                    if (bansObj.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var b in arr.EnumerateArray())
                        {
                            int bid = b.GetInt32();
                            if (bid > 0 && !cs.Bans.Contains(bid)) cs.Bans.Add(bid);
                        }
                    }
                }
            }
            if (root.TryGetProperty("actions", out var acts) && acts.ValueKind == JsonValueKind.Array)
            {
                foreach (var grp in acts.EnumerateArray())
                {
                    if (grp.ValueKind != JsonValueKind.Array) continue;
                    foreach (var act in grp.EnumerateArray())
                    {
                        var tp = act.TryGetProperty("type", out var tpEl) ? tpEl.GetString() : "";
                        bool comp = act.TryGetProperty("completed", out var cmpEl) && cmpEl.GetBoolean();
                        if (tp == "ban" && comp && act.TryGetProperty("championId", out var cEl))
                        {
                            int bid = cEl.GetInt32();
                            if (bid > 0 && !cs.Bans.Contains(bid)) cs.Bans.Add(bid);
                        }
                    }
                }
            }
            return cs;
        }
    }

    public async Task<(bool Ok, string Message)> PushRunePageAsync(string pageName, int primaryStyleId, int subStyleId, List<int> perks)
    {
        var (status, pagesDoc) = await LcuRequestAsync(HttpMethod.Get, "/lol-perks/v1/pages");
        if (status != 200 || pagesDoc == null || pagesDoc.RootElement.ValueKind != JsonValueKind.Array)
        {
            pagesDoc?.Dispose();
            return (false, "League Client not connected or rune pages unavailable.");
        }

        using (pagesDoc)
        {
            int? existingCoachId = null;
            var editableIds = new List<(int Id, bool Current)>();
            foreach (var p in pagesDoc.RootElement.EnumerateArray())
            {
                bool editable = p.TryGetProperty("isEditable", out var ed) && ed.GetBoolean();
                if (!editable) continue;
                int id = p.GetProperty("id").GetInt32();
                string name = p.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                bool cur = p.TryGetProperty("current", out var cEl) && cEl.GetBoolean();
                if (name.StartsWith("HopeDiff", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ApexCoach", StringComparison.OrdinalIgnoreCase))
                    existingCoachId = id;
                else
                    editableIds.Add((id, cur));
            }

            if (existingCoachId.HasValue)
            {
                var (_, d) = await LcuRequestAsync(HttpMethod.Delete, $"/lol-perks/v1/pages/{existingCoachId.Value}");
                d?.Dispose();
            }
            else
            {
                var (stInv, invDoc) = await LcuRequestAsync(HttpMethod.Get, "/lol-perks/v1/inventory");
                int maxPages = 2;
                if (stInv == 200 && invDoc != null && invDoc.RootElement.TryGetProperty("ownedPageCount", out var op))
                    maxPages = Math.Max(1, op.GetInt32());
                invDoc?.Dispose();
                if (editableIds.Count >= maxPages && editableIds.Count > 0)
                {
                    var target = editableIds.FirstOrDefault(x => x.Current);
                    if (target.Id == 0) target = editableIds[^1];
                    var (_, d) = await LcuRequestAsync(HttpMethod.Delete, $"/lol-perks/v1/pages/{target.Id}");
                    d?.Dispose();
                }
            }
        }

        var payload = new
        {
            name = pageName.Length > 25 ? pageName[..25] : pageName,
            primaryStyleId,
            subStyleId,
            selectedPerkIds = perks,
            current = true,
        };
        var (postStatus, postDoc) = await LcuRequestAsync(HttpMethod.Post, "/lol-perks/v1/pages", payload);
        postDoc?.Dispose();
        return postStatus is 200 or 201
            ? (true, $"Imported '{pageName}' into League Client!")
            : (false, $"Failed to import rune page (HTTP {postStatus}).");
    }

    private static void AddIdCandidate(HashSet<string> set, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var val = raw.Trim();
        set.Add(val);
        int hash = val.IndexOf('#');
        if (hash > 0) set.Add(val[..hash].Trim());
    }

    public async Task<LiveGameState> GetLiveGameStateAsync(string? hintChampId = null)
    {
        try
        {
            var body = await _localHttp.GetStringAsync("https://127.0.0.1:2999/liveclientdata/allgamedata");
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.TryGetProperty("allPlayers", out var allPlayers) || allPlayers.ValueKind != JsonValueKind.Array || allPlayers.GetArrayLength() == 0)
                return new LiveGameState { Active = false };

            root.TryGetProperty("activePlayer", out var activePlayer);
            root.TryGetProperty("gameData", out var gameData);

            var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in new[] { "summonerName", "riotId", "riotIdGameName" })
            {
                if (activePlayer.ValueKind == JsonValueKind.Object && activePlayer.TryGetProperty(k, out var idEl))
                    AddIdCandidate(activeIds, idEl.GetString());
            }

            string activeKs = "";
            if (activePlayer.ValueKind == JsonValueKind.Object &&
                activePlayer.TryGetProperty("fullRunes", out var fr) &&
                fr.TryGetProperty("keystone", out var fks) &&
                fks.TryGetProperty("displayName", out var fkn))
            {
                activeKs = fkn.GetString()?.Trim() ?? "";
            }
            string activeQId = "";
            if (activePlayer.ValueKind == JsonValueKind.Object &&
                activePlayer.TryGetProperty("abilities", out var ab) &&
                ab.TryGetProperty("Q", out var abq) &&
                abq.TryGetProperty("id", out var qIdEl))
            {
                activeQId = qIdEl.GetString()?.Trim() ?? "";
            }
            int activeLv = activePlayer.ValueKind == JsonValueKind.Object && activePlayer.TryGetProperty("level", out var alvEl) ? alvEl.GetInt32() : -1;

            string myTeam = "ORDER", myChamp = "", myRole = "";
            int myCs = 0, myK = 0, myD = 0, myA = 0;
            double myWardScore = 0;
            var myItems = new List<int>();
            bool matched = false;
            var parsed = new List<LivePlayerInfo>();
            var playerCandIds = new List<HashSet<string>>();

            foreach (var p in allPlayers.EnumerateArray())
            {
                var items = new List<int>();
                if (p.TryGetProperty("items", out var itArr) && itArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var it in itArr.EnumerateArray())
                    {
                        if (it.TryGetProperty("itemID", out var iidEl))
                        {
                            int iid = iidEl.GetInt32();
                            if (iid > 0) items.Add(iid);
                        }
                    }
                }
                p.TryGetProperty("scores", out var scores);
                string posRaw = p.TryGetProperty("position", out var posEl) ? (posEl.GetString() ?? "") : "";
                string role = RoleMap.TryGetValue(posRaw, out var mappedRole) ? mappedRole : posRaw.ToUpperInvariant();
                string sname = p.TryGetProperty("summonerName", out var snEl) ? (snEl.GetString() ?? "") : "";
                string riotId = p.TryGetProperty("riotId", out var riEl) ? (riEl.GetString() ?? "") : "";
                string riotGame = p.TryGetProperty("riotIdGameName", out var rgEl) ? (rgEl.GetString() ?? "") : "";
                string rawChamp = p.TryGetProperty("rawChampionName", out var rcEl) ? (rcEl.GetString() ?? "") : "";
                string dispChamp = p.TryGetProperty("championName", out var dcEl) ? (dcEl.GetString() ?? "") : "";

                string sp1 = "", sp2 = "", ks = "";
                if (p.TryGetProperty("summonerSpells", out var sps) && sps.ValueKind == JsonValueKind.Object)
                {
                    if (sps.TryGetProperty("summonerSpellOne", out var s1) && s1.TryGetProperty("displayName", out var d1)) sp1 = d1.GetString() ?? "";
                    if (sps.TryGetProperty("summonerSpellTwo", out var s2) && s2.TryGetProperty("displayName", out var d2)) sp2 = d2.GetString() ?? "";
                }
                if (p.TryGetProperty("runes", out var rObj) && rObj.TryGetProperty("keystone", out var kObj) && kObj.TryGetProperty("displayName", out var kn))
                    ks = kn.GetString() ?? "";

                var info = new LivePlayerInfo
                {
                    SummonerName = !string.IsNullOrEmpty(sname) ? sname : (!string.IsNullOrEmpty(riotId) ? riotId : riotGame),
                    ChampionName = !string.IsNullOrEmpty(rawChamp) ? rawChamp : dispChamp,
                    RawChampionName = rawChamp,
                    Team = p.TryGetProperty("team", out var tmEl) ? (tmEl.GetString() ?? "ORDER") : "ORDER",
                    Position = role,
                    Level = p.TryGetProperty("level", out var lvEl) ? lvEl.GetInt32() : 1,
                    Kills = scores.ValueKind == JsonValueKind.Object && scores.TryGetProperty("kills", out var kEl) ? kEl.GetInt32() : 0,
                    Deaths = scores.ValueKind == JsonValueKind.Object && scores.TryGetProperty("deaths", out var dEl) ? dEl.GetInt32() : 0,
                    Assists = scores.ValueKind == JsonValueKind.Object && scores.TryGetProperty("assists", out var aEl) ? aEl.GetInt32() : 0,
                    CreepScore = scores.ValueKind == JsonValueKind.Object && scores.TryGetProperty("creepScore", out var csEl) ? csEl.GetInt32() : 0,
                    WardScore = scores.ValueKind == JsonValueKind.Object && scores.TryGetProperty("wardScore", out var wsEl) ? wsEl.GetDouble() : 0.0,
                    ItemIds = items,
                    IsDead = p.TryGetProperty("isDead", out var deadEl) && deadEl.GetBoolean(),
                    RespawnTimer = p.TryGetProperty("respawnTimer", out var rtEl) ? rtEl.GetDouble() : 0.0,
                    Spell1 = sp1,
                    Spell2 = sp2,
                    Keystone = ks,
                };
                parsed.Add(info);
                var pNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                AddIdCandidate(pNames, sname);
                AddIdCandidate(pNames, riotId);
                AddIdCandidate(pNames, riotGame);
                playerCandIds.Add(pNames);

                if (activeIds.Count > 0 && pNames.Any(n => activeIds.Contains(n)))
                {
                    matched = true;
                    myTeam = info.Team;
                    myChamp = !string.IsNullOrEmpty(rawChamp) ? rawChamp : dispChamp;
                    myRole = info.Position;
                    myCs = info.CreepScore;
                    myK = info.Kills; myD = info.Deaths; myA = info.Assists;
                    myItems = info.ItemIds;
                    myWardScore = info.WardScore;
                }
            }

            if (!matched && parsed.Count > 0)
            {
                LivePlayerInfo? chosen = null;
                if (!string.IsNullOrEmpty(hintChampId))
                {
                    string cleanHint = new string(hintChampId.Where(char.IsLetterOrDigit).ToArray());
                    var byChamp = parsed.Where(x =>
                    {
                        string rc = new string((x.RawChampionName ?? "").Replace("game_character_displayname_", "").Replace("game_character_champion_name_", "").Where(char.IsLetterOrDigit).ToArray());
                        string dc = new string((x.ChampionName ?? "").Where(char.IsLetterOrDigit).ToArray());
                        return rc.Equals(cleanHint, StringComparison.OrdinalIgnoreCase)
                            || rc.EndsWith(cleanHint, StringComparison.OrdinalIgnoreCase)
                            || dc.Equals(cleanHint, StringComparison.OrdinalIgnoreCase);
                    }).ToList();
                    chosen = byChamp.Count == 1 ? byChamp[0] : byChamp.FirstOrDefault(x => x.Level == activeLv);
                }

                if (chosen == null && !string.IsNullOrEmpty(activeQId))
                {
                    var byAbility = parsed.Where(x =>
                    {
                        string cleanChamp = new string((x.RawChampionName ?? "").Replace("game_character_displayname_", "").Replace("game_character_champion_name_", "").Where(char.IsLetterOrDigit).ToArray());
                        return cleanChamp.Length >= 3 && activeQId.StartsWith(cleanChamp, StringComparison.OrdinalIgnoreCase);
                    }).ToList();
                    chosen = byAbility.Count == 1 ? byAbility[0] : byAbility.FirstOrDefault(x => x.Level == activeLv);
                }

                if (chosen == null && !string.IsNullOrEmpty(activeKs))
                {
                    var byKeystone = parsed.Where(x =>
                        x.Keystone.Equals(activeKs, StringComparison.OrdinalIgnoreCase) &&
                        (activeLv <= 0 || x.Level == activeLv)).ToList();
                    if (byKeystone.Count == 1) chosen = byKeystone[0];
                }

                if (chosen != null)
                {
                    matched = true;
                    myTeam = chosen.Team;
                    myChamp = !string.IsNullOrEmpty(chosen.RawChampionName) ? chosen.RawChampionName : chosen.ChampionName;
                    myRole = chosen.Position;
                    myCs = chosen.CreepScore;
                    myK = chosen.Kills; myD = chosen.Deaths; myA = chosen.Assists;
                    myItems = chosen.ItemIds;
                    myWardScore = chosen.WardScore;
                }
            }

            if ((!matched || myItems.Count == 0) && activeIds.Count > 0)
            {
                var queryId = activePlayer.ValueKind == JsonValueKind.Object && activePlayer.TryGetProperty("riotId", out var rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())
                    ? rEl.GetString()!.Trim()
                    : activeIds.First();
                try
                {
                    string ep = $"https://127.0.0.1:2999/liveclientdata/playeritems?riotId={Uri.EscapeDataString(queryId)}";
                    string piRaw = await _localHttp.GetStringAsync(ep);
                    using var piDoc = JsonDocument.Parse(piRaw);
                    if (piDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        var direct = new List<int>();
                        foreach (var it in piDoc.RootElement.EnumerateArray())
                        {
                            if (it.TryGetProperty("itemID", out var iidEl))
                            {
                                int iid = iidEl.GetInt32();
                                if (iid > 0) direct.Add(iid);
                            }
                        }
                        if (direct.Count > 0) myItems = direct;
                    }
                }
                catch { }
            }

            if (!matched && parsed.Count == 1)
            {
                var only = parsed[0];
                myTeam = only.Team;
                myChamp = !string.IsNullOrEmpty(only.RawChampionName) ? only.RawChampionName : only.ChampionName;
                myRole = only.Position;
                myCs = only.CreepScore;
                myK = only.Kills; myD = only.Deaths; myA = only.Assists;
                myItems = only.ItemIds;
                myWardScore = only.WardScore;
            }

            var allies = parsed.Where(x => x.Team == myTeam).ToList();
            var enemies = parsed.Where(x => x.Team != myTeam).ToList();
            var allyNames = new HashSet<string>(allies.Select(x => x.SummonerName), StringComparer.OrdinalIgnoreCase);

            int dragonsA = 0, dragonsE = 0, baronsA = 0, baronsE = 0, turretsAllyLost = 0, turretsEnemyLost = 0;
            double lastDrake = 0, lastBaron = 0;
            var lastEvByPlayer = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            if (root.TryGetProperty("events", out var evWrap) && evWrap.TryGetProperty("Events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var ev in evArr.EnumerateArray())
                {
                    string ename = ev.TryGetProperty("EventName", out var en) ? (en.GetString() ?? "") : "";
                    double evTime = ev.TryGetProperty("EventTime", out var et) ? et.GetDouble() : 0.0;
                    string killer = ev.TryGetProperty("KillerName", out var kl) ? (kl.GetString() ?? "") : "";
                    string victim = ev.TryGetProperty("VictimName", out var vc) ? (vc.GetString() ?? "") : "";

                    void TrackName(string nm)
                    {
                        if (string.IsNullOrEmpty(nm)) return;
                        lastEvByPlayer[nm] = Math.Max(lastEvByPlayer.TryGetValue(nm, out var prev) ? prev : 0, evTime);
                    }
                    TrackName(killer);
                    TrackName(victim);
                    if (ev.TryGetProperty("Assisters", out var ass) && ass.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in ass.EnumerateArray()) TrackName(a.GetString() ?? "");
                    }

                    if (ename == "DragonKill")
                    {
                        lastDrake = Math.Max(lastDrake, evTime);
                        if (allyNames.Contains(killer)) dragonsA++; else dragonsE++;
                    }
                    else if (ename == "BaronKill")
                    {
                        lastBaron = Math.Max(lastBaron, evTime);
                        if (allyNames.Contains(killer)) baronsA++; else baronsE++;
                    }
                    else if (ename == "TurretKilled")
                    {
                        string tname = ev.TryGetProperty("TurretKilled", out var tk) ? (tk.GetString() ?? "") : "";
                        if ((tname.Contains("T1") && myTeam == "ORDER") || (tname.Contains("T2") && myTeam == "CHAOS"))
                            turretsAllyLost++;
                        else
                            turretsEnemyLost++;
                    }
                }
            }

            return new LiveGameState
            {
                Active = true,
                GameTime = gameData.ValueKind == JsonValueKind.Object && gameData.TryGetProperty("gameTime", out var gt) ? gt.GetDouble() : 0.0,
                GameMode = gameData.ValueKind == JsonValueKind.Object && gameData.TryGetProperty("gameMode", out var gm) ? (gm.GetString() ?? "CLASSIC") : "CLASSIC",
                MyChampion = myChamp,
                MyRole = myRole,
                MyTeam = myTeam,
                MyLevel = activePlayer.ValueKind == JsonValueKind.Object && activePlayer.TryGetProperty("level", out var mlv) ? mlv.GetInt32() : 1,
                MyGold = activePlayer.ValueKind == JsonValueKind.Object && activePlayer.TryGetProperty("currentGold", out var mg) ? mg.GetDouble() : 0.0,
                MyCs = myCs,
                MyKills = myK,
                MyDeaths = myD,
                MyAssists = myA,
                MyItems = myItems,
                Allies = allies,
                Enemies = enemies,
                DragonsAlly = dragonsA,
                DragonsEnemy = dragonsE,
                BaronsAlly = baronsA,
                BaronsEnemy = baronsE,
                LastDragonKillTime = lastDrake,
                LastBaronKillTime = lastBaron,
                AllyTurretsLost = turretsAllyLost,
                EnemyTurretsLost = turretsEnemyLost,
                MyWardScore = myWardScore,
                PlayerLastEventTime = lastEvByPlayer,
            };
        }
        catch
        {
            return new LiveGameState { Active = false };
        }
    }
}
