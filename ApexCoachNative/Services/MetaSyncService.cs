using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ApexCoach.Models;

namespace ApexCoach.Services;

public sealed class MetaSyncService
{
    private static readonly Dictionary<string, string> RiotWebLocale = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en_US"] = "en-us",
        ["pt_BR"] = "pt-br",
        ["es_ES"] = "es-es",
        ["ja_JP"] = "ja-jp",
    };

    private static readonly Regex BulletLiRegex = new(@"<li>(.*?)</li>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BlockRegex = new(@"<div class=""patch-change-block[^>]*>(.*?)</div></div></div>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex TitleRegex = new(@"<h3 class=""change-title""[^>]*>(.*?)</h3>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ContextRegex = new(@"<blockquote class=""blockquote context""[^>]*>(.*?)</blockquote>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex NextDataRegex = new(@"<script id=""__NEXT_DATA__"" type=""application/json"">(.*?)</script>", RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly KnowledgeBaseRoot _kb;
    private readonly LocalizationService _i18n;

    public MetaSnapshot Snapshot { get; private set; } = new();

    public MetaSyncService(string cacheDir, KnowledgeBaseRoot kb, LocalizationService i18n)
    {
        _cacheDir = cacheDir;
        _kb = kb;
        _i18n = i18n;
        Directory.CreateDirectory(_cacheDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ApexCoach/2.0");
    }

    private string CachePathFor(string locale) =>
        locale == "en_US"
            ? Path.Combine(_cacheDir, "meta_snapshot.json")
            : Path.Combine(_cacheDir, $"meta_snapshot_{locale}.json");

    public void EnsureLocale(string locale)
    {
        if (Snapshot.Locale == locale) return;
        Snapshot = LoadCachedSnapshot(locale);
    }

    private MetaSnapshot LoadCachedSnapshot(string locale)
    {
        var path = CachePathFor(locale);
        if (File.Exists(path))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<MetaSnapshot>(File.ReadAllText(path));
                if (snap != null) return snap;
            }
            catch { }
        }
        return new MetaSnapshot
        {
            Locale = locale,
            SourceSummary = _i18n.Tr(locale, "meta_baseline"),
        };
    }

    private void SaveSnapshot(MetaSnapshot snap)
    {
        try
        {
            var json = JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(CachePathFor(snap.Locale), json);
        }
        catch { }
    }

    public async Task<MetaSnapshot> SyncLiveMetaAsync(DataDragonService dd, string riotApiKey = "", string region = "na1", bool force = false, HighEloBuildService? highElo = null)
    {
        string locale = dd.Locale;
        EnsureLocale(locale);
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool fresh = !force && Snapshot.SyncedAt > 0 && (now - Snapshot.SyncedAt) < 10800
                     && Snapshot.DdragonVersion == dd.Version && Snapshot.Locale == locale
                     && Snapshot.ChampionChanges.Count > 0;
        if (fresh) return Snapshot;

        var champChanges = new Dictionary<string, PatchChangeEntry>(Snapshot.ChampionChanges);
        var itemChanges = new List<PatchChangeEntry>(Snapshot.ItemChanges);
        var chalStats = new Dictionary<string, ChallengerChampStat>(Snapshot.ChallengerStats);
        string patchLabel = Snapshot.PatchLabel;
        var sources = new List<string>();

        var patchTask = FetchRecentPatchNotesAsync(dd, locale);
        var rankTask = highElo != null ? highElo.FetchLaneMetaStatsAsync(dd) : Task.FromResult(new Dictionary<string, ChallengerChampStat>());
        await Task.WhenAll(
            patchTask.ContinueWith(_ => { }),
            rankTask.ContinueWith(_ => { }));

        try
        {
            var (pl, cc, ic) = await patchTask;
            if (!string.IsNullOrEmpty(pl)) patchLabel = pl;
            if (cc.Count > 0) champChanges = cc;
            if (ic.Count > 0) itemChanges = ic;
            sources.Add(_i18n.Tr(locale, "meta_riot_src", ("patch", patchLabel)));
        }
        catch
        {
            if (champChanges.Count > 0)
                sources.Add(_i18n.Tr(locale, "meta_cached_src", ("patch", patchLabel)));
        }

        try
        {
            var opggRanks = await rankTask;
            if (opggRanks.Count > 0)
            {
                foreach (var kv in opggRanks) chalStats[kv.Key] = kv.Value;
                sources.Add("OP.GG High-Elo");
            }
        }
        catch { }

        if (sources.Count == 0)
            sources.Add(_i18n.Tr(locale, "meta_baseline"));

        var next = new MetaSnapshot
        {
            PatchLabel = patchLabel,
            DdragonVersion = dd.Version,
            SyncedAt = now,
            SourceSummary = string.Join(" + ", sources),
            Locale = locale,
            ChampionChanges = champChanges,
            ItemChanges = itemChanges,
            ChallengerStats = chalStats,
        };
        Snapshot = next;
        SaveSnapshot(next);
        return next;
    }

    private async Task<(string PatchLabel, Dictionary<string, PatchChangeEntry> Champs, List<PatchChangeEntry> Items)> FetchRecentPatchNotesAsync(
        DataDragonService dd, string locale)
    {
        string webLoc = RiotWebLocale.TryGetValue(locale, out var wl) ? wl : "en-us";
        string indexUrl = $"https://www.leagueoflegends.com/{webLoc}/news/tags/patch-notes/";
        string indexHtml = await _http.GetStringAsync(indexUrl);

        var slugMatches = Regex.Matches(indexHtml, $@"/{Regex.Escape(webLoc)}/news/game-updates/league-of-legends-patch-([0-9]+-[0-9]+)-notes/?");
        var seen = new List<string>();
        foreach (Match m in slugMatches)
        {
            var s = m.Groups[1].Value;
            if (!seen.Contains(s)) seen.Add(s);
        }
        if (seen.Count == 0) return ("", new(), new());

        string latestLabel = seen[0].Replace('-', '.');
        var champs = new Dictionary<string, PatchChangeEntry>();
        var items = new List<PatchChangeEntry>();

        foreach (var slug in seen.Take(2))
        {
            string pLabel = slug.Replace('-', '.');
            string pUrl = $"https://www.leagueoflegends.com/{webLoc}/news/game-updates/league-of-legends-patch-{slug}-notes";
            string pHtml = await _http.GetStringAsync(pUrl);
            var nm = NextDataRegex.Match(pHtml);
            if (!nm.Success) continue;

            using var doc = JsonDocument.Parse(nm.Groups[1].Value);
            string body = "";
            if (doc.RootElement.TryGetProperty("props", out var pr) &&
                pr.TryGetProperty("pageProps", out var pp) &&
                pp.TryGetProperty("page", out var pg) &&
                pg.TryGetProperty("blades", out var blades) && blades.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in blades.EnumerateArray())
                {
                    if (b.TryGetProperty("type", out var tp) && tp.GetString() == "patchNotesRichText" &&
                        b.TryGetProperty("richText", out var rt) && rt.TryGetProperty("body", out var bd))
                    {
                        body = bd.GetString() ?? "";
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(body)) continue;

            foreach (Match bm in BlockRegex.Matches(body))
            {
                var block = bm.Groups[1].Value;
                var tm = TitleRegex.Match(block);
                if (!tm.Success) continue;
                string title = StripHtml(tm.Groups[1].Value);
                var cm = ContextRegex.Match(block);
                string ctx = cm.Success ? StripHtml(cm.Groups[1].Value) : "";
                var bullets = BulletLiRegex.Matches(block).Select(x => StripHtml(x.Groups[1].Value)).ToList();
                string dir = InferDirection(ctx, bullets);

                string? cid = dd.ResolveChampionId(title);
                if (!string.IsNullOrEmpty(cid))
                {
                    if (!champs.ContainsKey(cid))
                    {
                        champs[cid] = new PatchChangeEntry
                        {
                            Name = dd.GetChampionName(cid),
                            ChampId = cid,
                            Kind = "CHAMPION",
                            Direction = dir,
                            PatchLabel = pLabel,
                            Context = ctx,
                            Changes = bullets.Take(3).ToList(),
                        };
                    }
                }
                else if (pLabel == latestLabel)
                {
                    items.Add(new PatchChangeEntry
                    {
                        Name = title,
                        ChampId = null,
                        Kind = "ITEM",
                        Direction = dir,
                        PatchLabel = pLabel,
                        Context = ctx,
                        Changes = bullets.Take(2).ToList(),
                    });
                }
            }
        }
        return (latestLabel, champs, items);
    }

    private static string StripHtml(string raw)
    {
        var txt = Regex.Replace(raw, "<[^>]+>", " ");
        txt = WebUtility.HtmlDecode(txt);
        return Regex.Replace(txt, @"\s+", " ").Trim();
    }

    private static string InferDirection(string context, List<string> bullets)
    {
        var text = (context + " " + string.Join(" ", bullets)).ToLowerInvariant();
        if (text.Contains("midscope") || text.Contains("rework") || text.Contains("adjustment") || text.Contains("ajuste") || text.Contains("調整"))
            return "ADJUSTED";

        string[] buffCues = { "buff", "small bump", "stronger", "empower", "fortalec", "ajud", "melhor", "mejora", "ayudar", "バフ", "強化" };
        string[] nerfCues = { "nerf", "too strong", "pulling back", "toning down", "reducing", "enfraquec", "forte demais", "reduz", "diminu", "debilit", "ナーフ", "弱体化" };

        int bScore = buffCues.Count(text.Contains);
        int nScore = nerfCues.Count(text.Contains);

        foreach (var b in bullets)
        {
            if (!b.Contains('⇒')) continue;
            var parts = b.Split('⇒', 2);
            var lm = Regex.Match(parts[0], @"(\d+(?:\.\d+)?)");
            var rm = Regex.Match(parts[1], @"(\d+(?:\.\d+)?)");
            if (lm.Success && rm.Success &&
                double.TryParse(lm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double lv) &&
                double.TryParse(rm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double rv))
            {
                var ll = parts[0].ToLowerInvariant();
                bool isCdOrCost = ll.Contains("cooldown") || ll.Contains("mana") || ll.Contains("cost") || ll.Contains("recarga") || ll.Contains("custo") || ll.Contains("enfriamiento") || ll.Contains("クールダウン");
                if (isCdOrCost) { if (rv < lv) bScore++; else if (rv > lv) nScore++; }
                else { if (rv > lv) bScore++; else if (rv < lv) nScore++; }
            }
        }
        if (bScore > nScore) return "BUFFED";
        if (nScore > bScore) return "NERFED";
        return "ADJUSTED";
    }

    public (double Delta, PatchChangeEntry? Entry) GetMetaScoreAdjustment(string champId)
    {
        double delta = 0;
        if (Snapshot.ChampionChanges.TryGetValue(champId, out var entry))
        {
            double weight = entry.PatchLabel == Snapshot.PatchLabel ? 1.0 : 0.55;
            if (entry.Direction == "BUFFED") delta += 4.5 * weight;
            else if (entry.Direction == "NERFED") delta -= 3.5 * weight;
            else delta += 1.0 * weight;
        }
        if (Snapshot.ChallengerStats.TryGetValue(champId, out var cs) && cs.Games >= 200)
        {
            delta += Math.Clamp((cs.WinRate - 50.0) * 1.1, -4.5, 5.5);
        }
        return (Math.Round(delta, 1), Snapshot.ChampionChanges.TryGetValue(champId, out var e) ? e : null);
    }

    public string GetWhyMeta(string champId, string lang)
    {
        var prof = _kb.Profiles.TryGetValue(champId, out var p) ? p : new ChampionProfileData();
        var locPack = _i18n.GetArchetypePack(lang, prof.Archetype);
        string baseWhy;
        if (locPack != null) baseWhy = locPack.WhyMeta;
        else if (_kb.HighMmrMetaReasons.TryGetValue(champId, out var enReason)) baseWhy = enReason;
        else
        {
            var tagsStr = string.Join(", ", prof.Tags.Take(3).Select(t => t.Replace('_', ' ')));
            baseWhy = _i18n.TrCoach(lang, "meta_why_fallback",
                ("roles", string.Join(", ", prof.Roles)),
                ("tags", string.IsNullOrEmpty(tagsStr) ? prof.Archetype.Replace('_', ' ') : tagsStr),
                ("dmg", prof.Damage));
        }

        if (Snapshot.ChampionChanges.TryGetValue(champId, out var entry))
        {
            var dirLbl = _i18n.Tr(lang, $"dir_{entry.Direction}");
            var ctx = entry.Context;
            if (ctx.Length > 190) ctx = ctx[..187] + "...";
            var patchNote = string.IsNullOrEmpty(ctx) ? $"[Patch {entry.PatchLabel} {dirLbl}]" : $"[Patch {entry.PatchLabel} {dirLbl}] {ctx}";
            return $"{patchNote}\n{baseWhy}";
        }
        return baseWhy;
    }

    public List<MetaHeroEntry> GetMetaTierList(DataDragonService dd, string role = "ALL", bool onlyChanged = false, string? lang = null)
    {
        string activeLang = lang ?? dd.Locale;
        EnsureLocale(activeLang);
        var baseScores = new Dictionary<string, double> { ["S+"] = 92.0, ["S"] = 84.0, ["A"] = 75.0, ["B"] = 66.0 };
        var roleU = role.ToUpperInvariant();
        var allIds = new HashSet<string>(_kb.Profiles.Keys);
        foreach (var k in dd.ChampionsById.Keys) allIds.Add(k);

        var list = new List<MetaHeroEntry>();
        foreach (var cid in allIds)
        {
            var prof = _kb.Profiles.TryGetValue(cid, out var p) ? p : new ChampionProfileData();
            if (roleU != "ALL" && !prof.Roles.Contains(roleU)) continue;
            var (delta, patchEntry) = GetMetaScoreAdjustment(cid);
            if (onlyChanged && patchEntry == null) continue;

            double score = (baseScores.TryGetValue(prof.Tier, out var bs) ? bs : 72.0) + delta;
            string tier = score >= 90 ? "S+" : (score >= 82 ? "S" : (score >= 73 ? "A" : "B"));
            string patchBadge = "", patchDir = "";
            if (patchEntry != null)
            {
                patchBadge = $"{_i18n.Tr(activeLang, $"dir_{patchEntry.Direction}")} {patchEntry.PatchLabel}";
                patchDir = patchEntry.Direction;
            }
            list.Add(new MetaHeroEntry
            {
                ChampId = cid,
                ChampName = dd.GetChampionName(cid),
                Roles = prof.Roles,
                MetaTier = tier,
                MetaScore = Math.Round(score, 1),
                DamageType = prof.Damage,
                WhyMeta = GetWhyMeta(cid, activeLang),
                PatchBadge = patchBadge,
                PatchDirection = patchDir,
            });
        }
        var ordered = list.OrderByDescending(x => x.MetaScore).ThenByDescending(x => x.PatchDirection == "BUFFED").Take(25).ToList();
        foreach (var item in ordered)
            item.Icon = dd.GetCachedIcon("champion", item.ChampId);
        return ordered;
    }
}
