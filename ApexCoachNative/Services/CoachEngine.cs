using System;
using System.Collections.Generic;
using System.Linq;
using ApexCoach.Models;

namespace ApexCoach.Services;

public sealed class CoachEngine
{
    private static readonly Dictionary<string, double> TierBaseScore = new()
    {
        ["S+"] = 78.0, ["S"] = 72.0, ["A"] = 65.0, ["B"] = 58.0,
    };

    private readonly KnowledgeBaseRoot _kb;
    private readonly LocalizationService _i18n;

    public CoachEngine(KnowledgeBaseRoot kb, LocalizationService i18n)
    {
        _kb = kb;
        _i18n = i18n;
    }

    public ChampionProfileData GetProfile(string champId)
        => _kb.Profiles.TryGetValue(champId, out var p) ? p : new ChampionProfileData();

    public BuildTemplateData GetBuildTemplate(string champId, string role)
    {
        if (_kb.ChampionOverrides.TryGetValue(champId, out var ov)) return ov;
        var prof = GetProfile(champId);
        if (_kb.ArchetypeTemplates.TryGetValue(prof.Archetype, out var arch)) return arch;
        return _kb.ArchetypeTemplates.Values.First();
    }

    private static string TierGrade(double score) =>
        score >= 88 ? "S+" : (score >= 80 ? "S" : (score >= 71 ? "A" : "B"));

    private Dictionary<string, double> AnalyzeComp(IEnumerable<string> champIds)
    {
        var comp = new Dictionary<string, double>
        {
            ["ad"] = 0, ["ap"] = 0, ["tanks"] = 0, ["engage"] = 0, ["frontline"] = 0,
            ["peel"] = 0, ["dashes"] = 0, ["healers"] = 0, ["shielders"] = 0, ["poke"] = 0, ["immobile"] = 0,
        };
        foreach (var cid in champIds)
        {
            if (string.IsNullOrEmpty(cid)) continue;
            var p = GetProfile(cid);
            if (p.Damage == "AD") comp["ad"]++;
            else if (p.Damage == "AP") comp["ap"]++;
            else if (p.Damage == "HYBRID") { comp["ad"] += 0.5; comp["ap"] += 0.5; }
            else if (p.Damage == "TANK") comp["tanks"]++;

            if (_kb.TankArmorStackers.Contains(cid) || p.Tags.Contains("frontline")) comp["frontline"]++;
            if (p.Tags.Contains("engage") || p.Tags.Contains("hook")) comp["engage"]++;
            if (p.Tags.Contains("peel") || p.Tags.Contains("enchanter")) comp["peel"]++;
            if (_kb.DashHeavyChamps.Contains(cid) || p.Tags.Contains("dash_heavy")) comp["dashes"]++;
            if (_kb.HeavyHealers.Contains(cid) || p.Tags.Contains("healer")) comp["healers"]++;
            if (_kb.HeavyShielders.Contains(cid) || p.Tags.Contains("shielder")) comp["shielders"]++;
            if (p.Tags.Contains("poke")) comp["poke"]++;
            if (p.Tags.Contains("immobile")) comp["immobile"]++;
        }
        return comp;
    }

    public List<PickRecommendation> RecommendPicks(
        DataDragonService dd,
        string myRole,
        IEnumerable<string> allies,
        IEnumerable<string> enemies,
        IEnumerable<string> bans,
        IEnumerable<string> preferredChamps,
        bool includeHardChamps,
        int limit,
        MetaSyncService? metaSync)
    {
        string lang = dd.Locale;
        string role = string.IsNullOrEmpty(myRole) ? "MID" : myRole.ToUpperInvariant();
        var allySet = new HashSet<string>(allies.Where(x => !string.IsNullOrEmpty(x)));
        var enemySet = new HashSet<string>(enemies.Where(x => !string.IsNullOrEmpty(x)));
        var unavailable = new HashSet<string>(allySet);
        unavailable.UnionWith(enemySet);
        foreach (var b in bans) if (!string.IsNullOrEmpty(b)) unavailable.Add(b);
        var prefSet = new HashSet<string>(preferredChamps);

        var allyComp = AnalyzeComp(allySet);
        var enemyComp = AnalyzeComp(enemySet);
        bool earlyDraft = enemySet.Count <= 2;

        var allIds = new HashSet<string>(_kb.Profiles.Keys);
        foreach (var k in dd.ChampionsById.Keys) allIds.Add(k);

        var recs = new List<PickRecommendation>();
        foreach (var cid in allIds)
        {
            if (unavailable.Contains(cid)) continue;
            var prof = GetProfile(cid);
            if (!prof.Roles.Contains(role)) continue;
            if (!includeHardChamps && prof.Difficulty == "High") continue;

            double score = TierBaseScore.TryGetValue(prof.Tier, out var bs) ? bs : 65.0;
            var badges = new List<BadgeChip>();
            var reasons = new List<string>();
            var warnings = new List<string>();

            if (prof.Roles.Count > 0 && prof.Roles[0] == role) score += 3.0;

            var beatenEnemies = enemySet.Where(e => prof.Counters.Contains(e)).ToList();
            var beatsNames = beatenEnemies.Select(dd.GetChampionName).ToList();
            if (beatenEnemies.Count > 0)
            {
                score += Math.Min(16.0, 8.5 * beatenEnemies.Count);
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_COUNTER"), BackgroundHex = "#14532D", ForegroundHex = "#2EE58A" });
                reasons.Add(_i18n.TrCoach(lang, "rec_counter", ("names", string.Join(", ", beatsNames.Take(3)))));
            }

            var counteredBy = enemySet.Where(e => GetProfile(e).Counters.Contains(cid)).ToList();
            var counteredByNames = counteredBy.Select(dd.GetChampionName).ToList();
            if (counteredBy.Count > 0)
            {
                score -= Math.Min(18.0, 9.0 * counteredBy.Count);
                warnings.Add(_i18n.TrCoach(lang, "rec_countered_by", ("names", string.Join(", ", counteredByNames.Take(2)))));
            }

            if (earlyDraft && prof.BlindSafe)
            {
                score += 5.5;
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_BLIND_SAFE"), BackgroundHex = "#1E3A5F" });
                reasons.Add(_i18n.TrCoach(lang, "rec_blind_safe"));
            }

            if (allySet.Count >= 2)
            {
                if (allyComp["ad"] >= 2.5 && allyComp["ap"] < 1.0 && prof.Damage == "AP")
                {
                    score += 9.5;
                    badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_AP_NEEDED"), BackgroundHex = "#312E81" });
                    reasons.Add(_i18n.TrCoach(lang, "rec_ap_needed"));
                }
                else if (allyComp["ap"] >= 2.5 && allyComp["ad"] < 1.0 && prof.Damage == "AD")
                {
                    score += 9.0;
                    badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_AD_NEEDED"), BackgroundHex = "#78350F" });
                    reasons.Add(_i18n.TrCoach(lang, "rec_ad_needed"));
                }

                if (allyComp["frontline"] == 0 && (prof.Tags.Contains("frontline") || prof.Damage == "TANK"))
                {
                    score += 7.0;
                    badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_FRONTLINE"), BackgroundHex = "#1E3A5F" });
                    reasons.Add(_i18n.TrCoach(lang, "rec_frontline"));
                }
                if (allyComp["engage"] == 0 && (prof.Tags.Contains("engage") || prof.Tags.Contains("hook")))
                {
                    score += 6.0;
                    badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_ENGAGE"), BackgroundHex = "#1E3A5F" });
                    reasons.Add(_i18n.TrCoach(lang, "rec_engage"));
                }
            }

            if (enemyComp["tanks"] >= 2 && prof.Tags.Contains("anti_tank"))
            {
                score += 7.5;
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_ANTI_TANK"), BackgroundHex = "#1E3A5F" });
                reasons.Add(_i18n.TrCoach(lang, "rec_anti_tank"));
            }
            if (enemyComp["dashes"] >= 2 && (prof.Tags.Contains("anti_dash") || prof.Tags.Contains("anti_dive")))
            {
                score += 8.0;
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_ANTI_DIVE"), BackgroundHex = "#1E3A5F" });
                reasons.Add(_i18n.TrCoach(lang, "rec_anti_dive"));
            }
            if (enemyComp["ad"] >= 3 && enemyComp["ap"] <= 0.5 && (prof.Tags.Contains("anti_ad") || prof.Damage == "TANK"))
            {
                score += 8.5;
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_VS_FULL_AD"), BackgroundHex = "#1E3A5F" });
                reasons.Add(_i18n.TrCoach(lang, "rec_vs_full_ad"));
            }
            if (enemyComp["ap"] >= 2.5 && prof.Tags.Contains("anti_ap"))
            {
                score += 8.0;
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_VS_HEAVY_AP"), BackgroundHex = "#1E3A5F" });
                reasons.Add(_i18n.TrCoach(lang, "rec_vs_heavy_ap"));
            }

            var synergyHits = allySet.Where(a => prof.Synergies.Contains(a) || GetProfile(a).Synergies.Contains(cid)).ToList();
            if ((allySet.Contains("Yasuo") || allySet.Contains("Samira")) && prof.Tags.Contains("knockup"))
            {
                score += 4.5;
                if (allySet.Contains("Yasuo") && !synergyHits.Contains("Yasuo")) synergyHits.Add("Yasuo");
                if (allySet.Contains("Samira") && !synergyHits.Contains("Samira")) synergyHits.Add("Samira");
                if (badges.All(b => b.Text != _i18n.Tr(lang, "badge_SYNERGY")))
                    badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_KNOCKUP"), BackgroundHex = "#0E4B5A", ForegroundHex = "#00E5D1" });
                reasons.Add(_i18n.TrCoach(lang, "rec_knockup"));
            }

            var synergyNames = synergyHits.Select(dd.GetChampionName).ToList();
            if (synergyHits.Count > 0)
            {
                score += Math.Min(10.0, 5.0 * synergyHits.Count);
                if (badges.All(b => b.Text != _i18n.Tr(lang, "badge_SYNERGY")))
                    badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_SYNERGY"), BackgroundHex = "#0E4B5A", ForegroundHex = "#00E5D1" });
                reasons.Add(_i18n.TrCoach(lang, "rec_synergy", ("names", string.Join(", ", synergyNames.Take(2)))));
            }

            if (prefSet.Contains(cid))
            {
                score += 5.5;
                badges.Add(new BadgeChip { Text = _i18n.Tr(lang, "badge_COMFORT"), BackgroundHex = "#3D2B0D", ForegroundHex = "#F5CE6B" });
            }

            if (metaSync != null)
            {
                var (delta, patchEntry) = metaSync.GetMetaScoreAdjustment(cid);
                score += delta;
                if (patchEntry != null)
                {
                    var dirLbl = _i18n.Tr(lang, $"dir_{patchEntry.Direction}");
                    string pBg = patchEntry.Direction == "BUFFED" ? "#166534" : (patchEntry.Direction == "NERFED" ? "#7F1D1D" : "#78350F");
                    badges.Insert(0, new BadgeChip { Text = $"{dirLbl} {patchEntry.PatchLabel}", BackgroundHex = pBg });
                    if (!string.IsNullOrEmpty(patchEntry.Context))
                    {
                        var shortCtx = patchEntry.Context.Length > 125 ? patchEntry.Context[..122] + "..." : patchEntry.Context;
                        reasons.Add(_i18n.TrCoach(lang, "rec_patch_ctx", ("patch", patchEntry.PatchLabel), ("dir", dirLbl), ("ctx", shortCtx)));
                    }
                }
            }

            if (reasons.Count == 0)
            {
                if (metaSync != null)
                    reasons.Add(metaSync.GetWhyMeta(cid, lang).Split('\n')[^1]);
                else
                    reasons.Add(_i18n.TrCoach(lang, "rec_consistent_tier", ("tier", prof.Tier), ("role", role), ("ver", dd.Version)));
            }

            score = Math.Clamp(Math.Round(score, 1), 40.0, 99.0);
            var grade = TierGrade(score);
            var dmgTxt = _i18n.Tr(lang, $"dmg_{prof.Damage}");

            recs.Add(new PickRecommendation
            {
                ChampId = cid,
                ChampName = dd.GetChampionName(cid),
                Score = score,
                Grade = grade,
                Tier = prof.Tier,
                DamageType = prof.Damage,
                Badges = badges.Take(4).ToList(),
                BeatsNames = beatsNames,
                CounteredByNames = counteredByNames,
                SynergyNames = synergyNames,
                Reasons = reasons.Take(2).ToList(),
                Warnings = warnings.Take(2).ToList(),
                SummaryLine = $"{score:F0}/99 • {dmgTxt}",
                BeatsLine = beatsNames.Count > 0 ? $"{_i18n.Tr(lang, "beats_lbl")} {string.Join(", ", beatsNames.Take(3))}" : "",
                WeakLine = counteredByNames.Count > 0 ? $"{_i18n.Tr(lang, "weak_vs_lbl")} {string.Join(", ", counteredByNames.Take(2))}" : "",
                SynergyLine = synergyNames.Count > 0 ? $"{_i18n.Tr(lang, "synergy_with_lbl")} {string.Join(", ", synergyNames.Take(3))}" : "",
            });
        }

        var ordered = recs.OrderByDescending(r => r.Score).Take(limit).ToList();
        foreach (var r in ordered) r.Icon = dd.GetCachedIcon("champion", r.ChampId);
        if (ordered.Count > 0) ordered[0].IsTopPick = true;
        return ordered;
    }

    public DraftHealthReport AnalyzeDraftHealth(DataDragonService dd, IEnumerable<string> allies, IEnumerable<string> enemies)
    {
        string lang = dd.Locale;
        var allyList = allies.Where(x => !string.IsNullOrEmpty(x)).ToList();
        var enemyList = enemies.Where(x => !string.IsNullOrEmpty(x)).ToList();
        var comp = AnalyzeComp(allyList);

        bool hasFront = comp["frontline"] >= 1 || comp["tanks"] >= 1;
        bool hasEngage = comp["engage"] >= 1;
        bool hasPeel = comp["peel"] >= 1;
        bool hasWc = allyList.Any(a => GetProfile(a).Tags.Contains("waveclear"));

        int early = allyList.Count(a => GetProfile(a).Tags.Any(t => t is "early_lane" or "early_gank" or "assassin"));
        int scale = allyList.Count(a => GetProfile(a).Tags.Any(t => t is "scaler" or "hypercarry"));
        string scaleLbl = scale > early + 1
            ? _i18n.TrCoach(lang, "scale_late")
            : (early > scale + 1 ? _i18n.TrCoach(lang, "scale_early") : _i18n.TrCoach(lang, "scale_mid"));

        var warnings = new List<string>();
        if (allyList.Count >= 3)
        {
            if (comp["ap"] < 0.8) warnings.Add(_i18n.TrCoach(lang, "warn_all_ad"));
            else if (comp["ad"] < 0.8) warnings.Add(_i18n.TrCoach(lang, "warn_all_ap"));
            if (!hasFront) warnings.Add(_i18n.TrCoach(lang, "warn_no_frontline"));
            if (!hasEngage) warnings.Add(_i18n.TrCoach(lang, "warn_no_engage"));
        }
        var enemyComp = AnalyzeComp(enemyList);
        if (enemyComp["tanks"] >= 2 && !allyList.Any(a => GetProfile(a).Tags.Contains("anti_tank")))
            warnings.Add(_i18n.TrCoach(lang, "warn_double_tank"));

        return new DraftHealthReport
        {
            DamageSplit = _i18n.TrCoach(lang, "split_fmt", ("ad", comp["ad"].ToString("F0")), ("ap", comp["ap"].ToString("F0")), ("tank", (int)comp["tanks"])),
            HasFrontline = hasFront,
            HasEngage = hasEngage,
            HasPeel = hasPeel,
            HasWaveclear = hasWc,
            ScalingLabel = scaleLbl,
            Warnings = warnings.Take(3).ToList(),
        };
    }

    public (List<SynergyCounterItem> Combos, List<SynergyCounterItem> Counters) ComputeSynergyAndCounterMatrix(
        DataDragonService dd, string myChampId, IEnumerable<string> allies, IEnumerable<string> enemies)
    {
        string lang = dd.Locale;
        var meProf = GetProfile(myChampId);
        var meName = dd.GetChampionName(myChampId);
        var combos = new List<SynergyCounterItem>();
        var counters = new List<SynergyCounterItem>();

        foreach (var ally in allies.Where(a => !string.IsNullOrEmpty(a) && a != myChampId))
        {
            var aProf = GetProfile(ally);
            var aName = dd.GetChampionName(ally);
            if (meProf.Synergies.Contains(ally) || aProf.Synergies.Contains(myChampId))
            {
                combos.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "syn_direct", ("me", meName), ("ally", aName)), AccentHex = "#00E5D1" });
            }
            else if ((ally is "Yasuo" or "Samira" && (meProf.Tags.Contains("knockup") || meProf.Tags.Contains("engage"))) ||
                     (myChampId is "Yasuo" or "Samira" && (aProf.Tags.Contains("knockup") || aProf.Tags.Contains("engage"))))
            {
                combos.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "syn_wombo", ("me", meName), ("ally", aName)), AccentHex = "#F5CE6B" });
            }
            else if ((meProf.Tags.Contains("peel") || meProf.Tags.Contains("enchanter") || meProf.Tags.Contains("engage") || meProf.Roles.Contains("SUPPORT")) &&
                     (aProf.Tags.Contains("hypercarry") || aProf.Roles.Contains("ADC")))
            {
                combos.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "syn_peel", ("me", meName), ("ally", aName)), AccentHex = "#2EE58A" });
            }
            else if ((aProf.Tags.Contains("peel") || aProf.Tags.Contains("enchanter") || aProf.Tags.Contains("engage") || aProf.Roles.Contains("SUPPORT")) &&
                     (meProf.Tags.Contains("hypercarry") || meProf.Roles.Contains("ADC")))
            {
                combos.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "syn_peel", ("me", meName), ("ally", aName)), AccentHex = "#2EE58A" });
            }
            else if (aProf.Roles.Contains("JUNGLE") || meProf.Roles.Contains("JUNGLE") || meProf.Damage != aProf.Damage)
            {
                combos.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "syn_skirmish", ("me", meName), ("ally", aName)), AccentHex = "#94A3B8" });
            }
        }
        if (combos.Count == 0)
            combos.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "no_syn_yet"), AccentHex = "#94A3B8" });

        foreach (var en in enemies.Where(e => !string.IsNullOrEmpty(e)))
        {
            var eProf = GetProfile(en);
            var eName = dd.GetChampionName(en);
            if (meProf.Counters.Contains(en))
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_beat", ("enemy", eName)), AccentHex = "#2EE58A" });
            else if (eProf.Counters.Contains(myChampId))
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_threat", ("enemy", eName)), AccentHex = "#FF5A67" });
            else if (en is "Malzahar" or "Skarner" or "Warwick")
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_suppression", ("enemy", eName)), AccentHex = "#FF5A67" });
            else if (_kb.HeavyHealers.Contains(en))
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_antiheal", ("enemy", eName)), AccentHex = "#FFB020" });
            else if (_kb.TankArmorStackers.Contains(en) || eProf.Damage == "TANK")
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_antitank", ("enemy", eName)), AccentHex = "#FFB020" });
            else if (_kb.DashHeavyChamps.Contains(en) || eProf.Tags.Contains("assassin"))
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_antidive", ("enemy", eName)), AccentHex = "#00E5D1" });
            else
                counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "ctr_immobile", ("enemy", eName)), AccentHex = "#2EE58A" });
        }
        if (counters.Count == 0)
            counters.Add(new SynergyCounterItem { Text = _i18n.TrCoach(lang, "no_ctr_yet"), AccentHex = "#94A3B8" });

        return (combos.Take(4).ToList(), counters.Take(5).ToList());
    }

    private static readonly HashSet<int> ExplicitFinishedBootIds = new()
    {
        3005, 3006, 3008, 3009, 3010, 3013, 3020, 3047, 3111, 3117, 3158, 3168,
        3170, 3171, 3172, 3173, 3174, 3175, 3176,
        223005, 223006, 223008, 223009, 223020, 223047, 223111, 223158,
        773006, 773009, 773020, 773047, 773111, 773117, 773158,
    };

    private static readonly HashSet<int> AntiTankCoreIds = new() { 3036, 3033, 3071, 6694, 3135, 8010, 3302, 3153, 6653 };
    private static readonly HashSet<int> SurvivalCoreIds = new() { 3157, 6333, 6673, 3053, 3190, 3102, 3156, 3742 };

    public string ResolveLaneOpponent(DataDragonService dd, string myRole, IEnumerable<string> enemyIds, LiveGameState? liveGame = null)
    {
        string roleU = (myRole ?? "MID").ToUpperInvariant();
        if (liveGame is { Active: true })
        {
            var lp = liveGame.Enemies.FirstOrDefault(p => p.Position == roleU);
            if (lp != null)
            {
                var cid = dd.ResolveChampionId(string.IsNullOrEmpty(lp.RawChampionName) ? lp.ChampionName : lp.RawChampionName);
                if (!string.IsNullOrEmpty(cid)) return cid;
            }
        }
        return enemyIds.FirstOrDefault(e => !string.IsNullOrEmpty(e) && GetProfile(e).Roles.Contains(roleU)) ?? "";
    }

    public static int NormalizeBaseItemId(int id) => (id >= 320000 && id < 330000) ? id - 320000 : id;

    public static bool IsFinishedBoot(DataDragonService dd, int rawId)
    {
        int itemId = NormalizeBaseItemId(rawId);
        if (ExplicitFinishedBootIds.Contains(itemId)) return true;
        if (itemId is 1001 or 2422 or 771001) return false;
        return dd.ItemsById.TryGetValue(itemId.ToString(), out var info)
            && info.Tags.Contains("Boots")
            && info.TotalGold >= 500;
    }

    private static int SelectMrDefenseItem(ChampionProfileData prof, string role)
    {
        if (prof.Damage == "TANK") return 2504;
        if (prof.Damage == "SUPPORT") return prof.Archetype == "engage_support" ? 3190 : 3222;
        if (prof.Damage == "AP") return 3102;
        return role == "ADC" ? 3091 : 3156;
    }

    private static int SelectArmorDefenseItem(ChampionProfileData prof, string role)
    {
        if (prof.Damage == "TANK") return (role == "SUPPORT" || prof.Archetype == "engage_support") ? 3110 : 3143;
        if (prof.Damage == "SUPPORT") return prof.Archetype == "engage_support" ? 3109 : 3190;
        if (prof.Damage == "AP") return 3157;
        return 3026;
    }

    public AdaptiveBuildGuide BuildAdaptiveGuide(
        DataDragonService dd, string champId, string role, IEnumerable<string> allies, IEnumerable<string> enemies,
        LiveGameState? liveGame = null, HighEloBuildData? highElo = null)
    {
        string lang = dd.Locale;
        var tpl = GetBuildTemplate(champId, role);
        var prof = GetProfile(champId);
        var enemySet = new HashSet<string>(enemies.Where(x => !string.IsNullOrEmpty(x)));
        var enemyComp = AnalyzeComp(enemySet);

        bool useHighElo = highElo is { HasValidBuild: true };
        var bootPool = (useHighElo && highElo!.BootsIds.Count > 0) ? highElo.BootsIds : tpl.Boots;
        int recBoot = bootPool[0];
        string bootReason = useHighElo
            ? _i18n.TrCoach(lang, "high_elo_boot_reason", ("item", dd.GetItemName(recBoot)))
            : _i18n.TrCoach(lang, "boot_default", ("item", dd.GetItemName(recBoot)));

        if (!useHighElo && prof.Damage != "SUPPORT" && role != "ADC")
        {
            if (enemyComp["ad"] >= 3.5 && tpl.Boots.Contains(3047))
            {
                recBoot = 3047;
                bootReason = _i18n.TrCoach(lang, "boot_heavy_ad", ("item", dd.GetItemName(3047)));
            }
            else if ((enemyComp["ap"] >= 2.5 || enemySet.Intersect(_kb.HardCcPickThreats).Count() >= 2) && tpl.Boots.Contains(3111))
            {
                recBoot = 3111;
                bootReason = _i18n.TrCoach(lang, "boot_heavy_ap_cc", ("item", dd.GetItemName(3111)));
            }
        }

        var alerts = new List<ThreatAlert>();
        bool needAntiTank = enemySet.Any(e => _kb.TankArmorStackers.Contains(e)) &&
            (enemySet.Count(e => _kb.TankArmorStackers.Contains(e)) >= 2 || enemyComp["tanks"] >= 2);
        bool heavyDive = enemySet.Count(e => GetProfile(e).Tags.Any(t => t is "assassin" or "dive")) >= 2;
        bool heavyCc = enemySet.Intersect(_kb.HardCcPickThreats).Count() >= 2 || enemySet.Contains("Malzahar");

        HighEloBuildOption? bestCoreOpt = null;
        string bestCoreReasonKey = "why_highest_wr";
        List<int> selectedCore;
        if (useHighElo && highElo!.CoreOptions.Count > 0)
        {
            double bestScore = -1;
            foreach (var opt in highElo.CoreOptions.Where(o => o.Items.Count >= 3 && o.Games >= 12))
            {
                double s = opt.WinRate + Math.Min(4.0, Math.Log10(Math.Max(1, opt.Games)) * 1.5);
                string rk = "why_highest_wr";
                if (needAntiTank && opt.Items.Any(AntiTankCoreIds.Contains)) { s += 5.5; rk = "why_anti_tank"; }
                else if (heavyDive && opt.Items.Any(SurvivalCoreIds.Contains)) { s += 4.5; rk = "why_survivability"; }
                if (s > bestScore) { bestScore = s; bestCoreOpt = opt; bestCoreReasonKey = rk; }
            }
            selectedCore = bestCoreOpt != null
                ? new List<int>(bestCoreOpt.Items.Take(3))
                : new List<int>(highElo.CoreItems.Take(3));
        }
        else
        {
            selectedCore = (useHighElo && highElo!.CoreItems.Count >= 3)
                ? new List<int>(highElo.CoreItems.Take(3))
                : new List<int>(tpl.Core);
        }

        if (useHighElo && highElo!.BootOptions.Count > 0)
        {
            if (enemyComp["ad"] >= 3.5 && highElo.BootOptions.FirstOrDefault(b => b.Items.Contains(3047) && b.Games >= 20) is { } armBoot)
            {
                recBoot = 3047;
                bootReason = _i18n.TrCoach(lang, "boot_heavy_ad", ("item", dd.GetItemName(3047)));
            }
            else if (heavyCc && highElo.BootOptions.FirstOrDefault(b => b.Items.Contains(3111) && b.Games >= 20) is { } mrBoot)
            {
                recBoot = 3111;
                bootReason = _i18n.TrCoach(lang, "boot_heavy_ap_cc", ("item", dd.GetItemName(3111)));
            }
        }

        var coreItems = selectedCore;
        var sitItems = (useHighElo && highElo!.SituationalItems.Count > 0)
            ? new List<int>(highElo.SituationalItems)
            : new List<int>(tpl.Situational);

        var allowedHighEloSet = useHighElo
            ? new HashSet<int>(highElo!.CoreItems.Concat(highElo.SituationalItems))
            : null;
        bool isEnchanter = prof.Damage == "SUPPORT" && prof.Archetype != "engage_support";

        bool ShouldInjectItem(int itemId, int? compId = null)
        {
            if (allowedHighEloSet != null)
                return allowedHighEloSet.Contains(itemId) || (compId.HasValue && allowedHighEloSet.Contains(compId.Value));
            if (isEnchanter)
                return tpl.Core.Contains(itemId);
            return true;
        }

        var adaptIds = new List<int>();
        var urgentComps = new List<(int Comp, int Upg, string Reason)>();

        if (!useHighElo && coreItems.Count > 0 && coreItems[0] == 6664 && enemyComp["ad"] >= 3.5 && enemyComp["ap"] < 1.5)
        {
            coreItems[0] = 3068;
            adaptIds.Add(3068);
        }

        var healers = enemySet.Where(e => _kb.HeavyHealers.Contains(e)).OrderBy(x => x).ToList();
        if (healers.Count >= 2 || (healers.Count == 1 && healers[0] is "Soraka" or "DrMundo" or "Aatrox" or "Vladimir" or "Briar"))
        {
            string names = string.Join(", ", healers.Take(3).Select(dd.GetChampionName));
            int gwItem, gwComp; string gwTip;
            if ((prof.Damage is "AD" or "HYBRID") && role == "ADC")
            {
                gwItem = 3033; gwComp = 3123; gwTip = _i18n.TrCoach(lang, "gw_adc_tip");
            }
            else if (prof.Damage == "AD") { gwItem = 6609; gwComp = 3123; gwTip = _i18n.TrCoach(lang, "gw_ad_tip"); }
            else if (prof.Damage == "AP" || isEnchanter) { gwItem = 3165; gwComp = 3916; gwTip = _i18n.TrCoach(lang, "gw_ap_tip"); }
            else { gwItem = 3075; gwComp = 3076; gwTip = _i18n.TrCoach(lang, "gw_tank_tip"); }

            if (ShouldInjectItem(gwItem, gwComp))
            {
                if (gwItem == 3033)
                {
                    int idx = coreItems.IndexOf(3036);
                    if (idx >= 0) coreItems[idx] = 3033; else if (coreItems.Count > 2 && !coreItems.Contains(3033)) coreItems[2] = 3033;
                }
                else if (gwItem == 3075 && coreItems.Count >= 3 && !coreItems.Contains(gwItem) && role is "TOP" or "JUNGLE" or "SUPPORT")
                {
                    coreItems[2] = gwItem;
                }
                adaptIds.AddRange(new[] { gwItem, gwComp });
                sitItems.Remove(gwItem); sitItems.Insert(0, gwItem);
                urgentComps.Add((gwComp, gwItem, _i18n.TrCoach(lang, "gw_urgent_reason", ("names", names))));
                alerts.Add(new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "antiheal_title", ("names", names)), Action = gwTip, SuggestedItemId = gwItem });
            }
        }

        var shielders = enemySet.Where(e => _kb.HeavyShielders.Contains(e)).OrderBy(x => x).ToList();
        if (shielders.Count >= 2 && prof.Damage == "AD" && prof.Archetype is "ad_assassin" or "bruiser_fighter" or "caster_adc" && ShouldInjectItem(6695))
        {
            string names = string.Join(", ", shielders.Take(3).Select(dd.GetChampionName));
            adaptIds.Add(6695);
            if (prof.Archetype == "ad_assassin" && coreItems.Count > 2 && !coreItems.Contains(6695)) coreItems[2] = 6695;
            sitItems.Remove(6695); sitItems.Insert(0, 6695);
            alerts.Add(new ThreatAlert { Severity = "MED", Title = _i18n.TrCoach(lang, "shields_title", ("names", names)), Action = _i18n.TrCoach(lang, "shields_action"), SuggestedItemId = 6695 });
        }

        var tanks = enemySet.Where(e => _kb.TankArmorStackers.Contains(e)).OrderBy(x => x).ToList();
        if (tanks.Count >= 2 || enemyComp["tanks"] >= 2)
        {
            string names = tanks.Count > 0 ? string.Join(", ", tanks.Take(3).Select(dd.GetChampionName)) : "Frontline";
            if (prof.Damage == "AP")
            {
                int pen = prof.Archetype is "burst_mage" or "ap_assassin" ? 3135 : 8010;
                if (ShouldInjectItem(pen))
                {
                    if (!coreItems.Contains(pen) && !coreItems.Contains(3137) && coreItems.Count > 2 && coreItems[2] != 3089) coreItems[2] = pen;
                    sitItems.Remove(pen); sitItems.Insert(0, pen); adaptIds.Add(pen);
                    alerts.Add(new ThreatAlert { Severity = "MED", Title = _i18n.TrCoach(lang, "tanks_title", ("names", names)), Action = _i18n.TrCoach(lang, "pen_ap_action", ("item", dd.GetItemName(pen))), SuggestedItemId = pen });
                }
            }
            else if (prof.Damage is "AD" or "HYBRID")
            {
                int pen = role == "ADC" ? (coreItems.Contains(3033) ? 3033 : 3036) : 3071;
                if (ShouldInjectItem(pen))
                {
                    if (!coreItems.Contains(pen) && !coreItems.Contains(6694) && coreItems.Count > 2) coreItems[2] = pen;
                    sitItems.Remove(pen); sitItems.Insert(0, pen); adaptIds.Add(pen);
                    alerts.Add(new ThreatAlert { Severity = "MED", Title = _i18n.TrCoach(lang, "pen_ad_title", ("names", names)), Action = _i18n.TrCoach(lang, "pen_ad_action", ("item", dd.GetItemName(pen))), SuggestedItemId = pen });
                }
            }
        }

        if (enemyComp["ap"] >= 3.0)
        {
            int mrItem = SelectMrDefenseItem(prof, role);
            if (ShouldInjectItem(mrItem))
            {
                if ((prof.Damage == "TANK" || (prof.Damage is "AD" or "HYBRID" && role != "ADC")) && coreItems.Count > 2 && !coreItems.Contains(mrItem))
                    coreItems[2] = mrItem;
                adaptIds.Add(mrItem); sitItems.Remove(mrItem); sitItems.Insert(0, mrItem);
                alerts.Add(new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "heavy_ap_title"), Action = _i18n.TrCoach(lang, "heavy_ap_action", ("item", dd.GetItemName(mrItem))), SuggestedItemId = mrItem });
            }
        }

        if (enemySet.Contains("Malzahar") || enemySet.Contains("Skarner") || enemySet.Contains("Warwick"))
        {
            if (role == "ADC" && ShouldInjectItem(3139, 3140))
            {
                adaptIds.AddRange(new[] { 3139, 3140 });
                sitItems.Remove(3139); sitItems.Insert(0, 3139);
                urgentComps.Add((3140, 3139, _i18n.TrCoach(lang, "qss_urgent_reason")));
                alerts.Add(new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "suppression_title"), Action = _i18n.TrCoach(lang, "qss_action"), SuggestedItemId = 3139 });
            }
            else if (prof.Damage == "SUPPORT" && ShouldInjectItem(3222))
            {
                adaptIds.Add(3222); sitItems.Remove(3222); sitItems.Insert(0, 3222);
                alerts.Add(new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "cleanse_title"), Action = _i18n.TrCoach(lang, "mikael_action"), SuggestedItemId = 3222 });
            }
        }

        var owned = new List<int>();
        if (liveGame is { Active: true })
        {
            owned.AddRange(liveGame.MyItems);
            foreach (var ep in liveGame.Enemies)
            {
                if (ep.Kills >= 4 && ep.Kills >= ep.Deaths + 2)
                {
                    var ecid = dd.ResolveChampionId(string.IsNullOrEmpty(ep.RawChampionName) ? ep.ChampionName : ep.RawChampionName) ?? ep.ChampionName;
                    var eprof = GetProfile(ecid);
                    var edisp = dd.GetChampionName(ecid);
                    if (eprof.Damage == "AP")
                    {
                        int fedMr = SelectMrDefenseItem(prof, role);
                        if (ShouldInjectItem(fedMr))
                        {
                            adaptIds.Add(fedMr); sitItems.Remove(fedMr); sitItems.Insert(0, fedMr);
                            alerts.Insert(0, new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "fed_threat_title", ("name", edisp), ("k", ep.Kills), ("d", ep.Deaths), ("a", ep.Assists)), Action = _i18n.TrCoach(lang, "fed_ap_action", ("item", dd.GetItemName(fedMr))), SuggestedItemId = fedMr });
                        }
                        else
                        {
                            alerts.Insert(0, new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "fed_threat_title", ("name", edisp), ("k", ep.Kills), ("d", ep.Deaths), ("a", ep.Assists)), Action = _i18n.TrCoach(lang, "threat_peel_only"), SuggestedItemId = 0 });
                        }
                    }
                    else if (eprof.Damage == "AD")
                    {
                        int fedAd = SelectArmorDefenseItem(prof, role);
                        if (ShouldInjectItem(fedAd))
                        {
                            adaptIds.Add(fedAd); sitItems.Remove(fedAd); sitItems.Insert(0, fedAd);
                            alerts.Insert(0, new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "fed_threat_title", ("name", edisp), ("k", ep.Kills), ("d", ep.Deaths), ("a", ep.Assists)), Action = _i18n.TrCoach(lang, "fed_ad_action", ("item", dd.GetItemName(fedAd))), SuggestedItemId = fedAd });
                        }
                        else
                        {
                            alerts.Insert(0, new ThreatAlert { Severity = "HIGH", Title = _i18n.TrCoach(lang, "fed_threat_title", ("name", edisp), ("k", ep.Kills), ("d", ep.Deaths), ("a", ep.Assists)), Action = _i18n.TrCoach(lang, "threat_peel_only"), SuggestedItemId = 0 });
                        }
                    }
                }
            }
        }

        coreItems = coreItems.Distinct().ToList();
        sitItems = sitItems.Where(x => !coreItems.Contains(x)).Distinct().ToList();

        var ownedSet = new HashSet<int>();
        foreach (var rawOid in owned)
        {
            ownedSet.Add(rawOid);
            ownedSet.Add(NormalizeBaseItemId(rawOid));
        }
        int? ownedFinishedBoot = null;
        foreach (var oid in owned)
        {
            if (IsFinishedBoot(dd, oid))
            {
                ownedFinishedBoot = NormalizeBaseItemId(oid);
                break;
            }
        }
        if (ownedFinishedBoot.HasValue)
        {
            recBoot = ownedFinishedBoot.Value;
            bootReason = _i18n.TrCoach(lang, "boot_already_owned", ("item", dd.GetItemName(recBoot)));
        }

        var steps = new List<(int Id, string Reason)>();
        if (coreItems.Count > 0) steps.Add((coreItems[0], _i18n.TrCoach(lang, "step_core1")));
        if (!ownedFinishedBoot.HasValue) steps.Add((recBoot, _i18n.TrCoach(lang, "step_boots")));
        foreach (var (cid, upg, rs) in urgentComps)
            if (cid != 3140 && !ownedSet.Contains(cid) && !ownedSet.Contains(upg)) steps.Add((cid, rs));
        if (coreItems.Count > 1)
            steps.Add((coreItems[1], _i18n.TrCoach(lang, adaptIds.Contains(coreItems[1]) ? "step_adapt_core2" : "step_core2")));
        foreach (var (cid, upg, rs) in urgentComps)
            if (cid == 3140 && !ownedSet.Contains(cid) && !ownedSet.Contains(upg)) steps.Add((cid, rs));
        if (coreItems.Count > 2)
            steps.Add((coreItems[2], _i18n.TrCoach(lang, adaptIds.Contains(coreItems[2]) ? "step_adapt_core3" : "step_core3")));
        foreach (var sid in sitItems)
            steps.Add((sid, _i18n.TrCoach(lang, adaptIds.Contains(sid) ? "step_adapt_situational" : "step_situational")));

        int? nextBuyId = null; string nextReason = "";
        foreach (var (pid, rs) in steps)
        {
            if (!ownedSet.Contains(pid)) { nextBuyId = pid; nextReason = rs; break; }
        }
        int goldNeeded = (nextBuyId.HasValue && liveGame is { Active: true })
            ? Math.Max(0, dd.GetItemGold(nextBuyId.Value) - (int)liveGame.MyGold)
            : 0;

        var locArch = _i18n.GetArchetypePack(lang, prof.Archetype);
        var bootOpts = new List<int> { recBoot };
        foreach (var b in bootPool) if (!bootOpts.Contains(b)) bootOpts.Add(b);
        foreach (var b in tpl.Boots) if (!bootOpts.Contains(b)) bootOpts.Add(b);

        var summoners = (useHighElo && highElo!.SummonerIds.Count >= 2) ? new List<int>(highElo.SummonerIds) : new List<int>(tpl.Summoners);
        if (useHighElo && highElo!.SummonerOptions.Count > 0)
        {
            if (heavyCc && highElo.SummonerOptions.FirstOrDefault(s => s.Items.Contains(1) && s.Games >= 15) is { } cleanseOpt)
                summoners = new List<int>(cleanseOpt.Items.Take(2));
            else if (heavyDive && prof.Damage == "SUPPORT" && highElo.SummonerOptions.FirstOrDefault(s => s.Items.Contains(3) && s.Games >= 15) is { } exhOpt)
                summoners = new List<int>(exhOpt.Items.Take(2));
        }

        var skillMax = (useHighElo && !string.IsNullOrEmpty(highElo!.SkillMax)) ? highElo.SkillMax : tpl.SkillMax;
        int pTree = (useHighElo && highElo!.PrimaryTree > 0) ? highElo.PrimaryTree : tpl.Runes.PrimaryTree;
        int sTree = (useHighElo && highElo!.SecondaryTree > 0) ? highElo.SecondaryTree : tpl.Runes.SecondaryTree;
        var perks = (useHighElo && highElo!.Perks.Count >= 6) ? new List<int>(highElo.Perks) : new List<int>(tpl.Runes.Perks);
        string sourceBadge = useHighElo
            ? _i18n.Tr(lang, highElo!.SourceTier == "challenger" ? "high_elo_chal_badge" : "high_elo_mplus_badge",
                ("wr", highElo.WinRate), ("g", highElo.Games))
            : "";

        var starters = (useHighElo && highElo!.StarterIds.Count > 0) ? new List<int>(highElo.StarterIds) : new List<int>(tpl.Starter);

        string bestHeadline = string.Join(" → ", coreItems.Take(3).Select(dd.GetItemName));
        string bestWhy;
        if (useHighElo && bestCoreOpt != null && !string.IsNullOrEmpty(highElo!.LaneOpponentId))
        {
            bestWhy = _i18n.TrCoach(lang, "best_build_vs_wr",
                ("wr", bestCoreOpt.WinRate),
                ("opp", dd.GetChampionName(highElo.LaneOpponentId)),
                ("g", bestCoreOpt.Games),
                ("why", _i18n.TrCoach(lang, bestCoreReasonKey)));
        }
        else if (useHighElo)
        {
            string tierLbl = highElo!.SourceTier == "challenger" ? "CHALLENGER" : "MASTER+";
            double wr = bestCoreOpt is { Games: >= 12 } ? bestCoreOpt.WinRate : highElo.WinRate;
            int gCount = bestCoreOpt is { Games: >= 12 } ? bestCoreOpt.Games : highElo.Games;
            bestWhy = _i18n.TrCoach(lang, "best_build_meta_wr",
                ("tier", tierLbl), ("wr", wr), ("g", gCount),
                ("why", _i18n.TrCoach(lang, bestCoreReasonKey)));
        }
        else
        {
            bestWhy = _i18n.TrCoach(lang, needAntiTank ? "why_anti_tank" : (heavyDive ? "why_survivability" : "why_highest_wr"));
        }

        return new AdaptiveBuildGuide
        {
            ChampId = champId,
            ChampName = dd.GetChampionName(champId),
            Role = role,
            Starter = starters,
            RecommendedBoot = recBoot,
            BootReason = bootReason,
            AllBootOptions = bootOpts,
            CoreItems = coreItems,
            SituationalItems = sitItems,
            Summoners = summoners,
            SkillMax = skillMax,
            PrimaryTree = pTree,
            SecondaryTree = sTree,
            Perks = perks,
            RuneNote = locArch?.RuneNote ?? tpl.Runes.Note,
            Alerts = alerts.Take(5).ToList(),
            OwnedItemIds = owned,
            AdaptiveItemIds = adaptIds.Distinct().ToList(),
            NextBuyId = nextBuyId,
            NextBuyGoldNeeded = goldNeeded,
            NextBuyReason = nextReason,
            SourceBadge = sourceBadge,
            IsHighEloLive = useHighElo,
            BestBuildHeadline = bestHeadline,
            BestBuildWhy = bestWhy,
        };
    }

    public JungleRadarReport? ComputeJungleRadar(DataDragonService dd, string role, LiveGameState? live, string startSide = "AUTO")
    {
        if (live is not { Active: true }) return null;
        string lang = dd.Locale;
        double t = live.GameTime;
        string side = (startSide ?? "AUTO").ToUpperInvariant();
        string roleU = (role ?? "MID").ToUpperInvariant();

        var jg = live.Enemies.FirstOrDefault(p => p.Position == "JUNGLE")
              ?? live.Enemies.FirstOrDefault(p => new[] { "smite", "golpear", "aplastar", "スマイト" }.Any(w =>
                     p.Spell1.Contains(w, StringComparison.OrdinalIgnoreCase) || p.Spell2.Contains(w, StringComparison.OrdinalIgnoreCase)))
              ?? live.Enemies.FirstOrDefault(p => GetProfile(dd.ResolveChampionId(string.IsNullOrEmpty(p.RawChampionName) ? p.ChampionName : p.RawChampionName) ?? "").Roles.Contains("JUNGLE"));
        if (jg == null) return null;

        string jcid = dd.ResolveChampionId(string.IsNullOrEmpty(jg.RawChampionName) ? jg.ChampionName : jg.RawChampionName) ?? jg.ChampionName;
        string jname = dd.GetChampionName(jcid);
        var jprof = GetProfile(jcid);
        int camps = Math.Max(0, jg.CreepScore / 4);
        static int B5(double s) => Math.Max(5, (int)((s + 4) / 5) * 5);

        string clearPred, c1Target, c2Target; bool my1, my2;
        if (side == "BOT")
        {
            clearPred = _i18n.TrCoach(lang, "jg_bot_clear_pred"); c1Target = "Top / Mid"; c2Target = "Bot / Drake";
            my1 = roleU is "TOP" or "MID"; my2 = roleU is "ADC" or "SUPPORT";
        }
        else if (side == "TOP")
        {
            clearPred = _i18n.TrCoach(lang, "jg_top_clear_pred"); c1Target = "Bot / Mid"; c2Target = "Top / Grubs";
            my1 = roleU is "ADC" or "SUPPORT" or "MID"; my2 = roleU is "TOP" or "MID";
        }
        else
        {
            clearPred = _i18n.TrCoach(lang, "jg_auto_pred", ("camps", camps)); c1Target = "Top / Mid / Bot"; c2Target = "Drake / Bot / Top";
            my1 = true; my2 = true;
        }

        double lastEv = live.PlayerLastEventTime.TryGetValue(jg.SummonerName, out var le) ? le : 0.0;
        double evAge = (lastEv > 0 && t >= lastEv) ? (t - lastEv) : 999.0;
        string predText = (evAge is >= 3.0 and <= 45.0)
            ? _i18n.TrCoach(lang, "jg_recent_event", ("sec", B5(evAge))) + " " + clearPred
            : clearPred;

        if (jg.IsDead && jg.RespawnTimer > 3.0)
        {
            return new JungleRadarReport
            {
                JunglerId = jcid, JunglerName = jname, RiskLevel = "LOW",
                RiskLabel = _i18n.TrCoach(lang, "jg_risk_low"),
                Headline = _i18n.TrCoach(lang, "jg_dead", ("jg", jname), ("sec", B5(jg.RespawnTimer))),
                Prediction = predText,
            };
        }

        if (t <= 245.0)
        {
            int gt = jprof.EarlyGanker ? 175 : 205;
            double winStart = jprof.EarlyGanker ? 150.0 : 185.0;
            int mm = gt / 60, ss = gt % 60;
            string msg = _i18n.TrCoach(lang, jprof.EarlyGanker ? "jg_early_gank" : "jg_full_clear", ("jg", jname), ("mm", mm), ("ss", ss), ("target", c1Target));
            if (t < winStart - 25.0)
                return new JungleRadarReport { JunglerId = jcid, JunglerName = jname, RiskLevel = "LOW", RiskLabel = _i18n.TrCoach(lang, "jg_risk_low"), Headline = msg, Prediction = predText };
            if (my1)
                return new JungleRadarReport { JunglerId = jcid, JunglerName = jname, RiskLevel = "HIGH", RiskLabel = _i18n.TrCoach(lang, "jg_risk_high"), Headline = msg, Prediction = predText };
            return new JungleRadarReport { JunglerId = jcid, JunglerName = jname, RiskLevel = "LOW", RiskLabel = _i18n.TrCoach(lang, "jg_risk_low"), Headline = _i18n.TrCoach(lang, "jg_opposite_safe", ("jg", jname)), Prediction = predText };
        }

        if (t <= 340.0)
        {
            return my2
                ? new JungleRadarReport { JunglerId = jcid, JunglerName = jname, RiskLevel = "HIGH", RiskLabel = _i18n.TrCoach(lang, "jg_risk_high"), Headline = _i18n.TrCoach(lang, "jg_respawn_cycle", ("jg", jname), ("target", c2Target)), Prediction = predText }
                : new JungleRadarReport { JunglerId = jcid, JunglerName = jname, RiskLevel = "LOW", RiskLabel = _i18n.TrCoach(lang, "jg_risk_low"), Headline = _i18n.TrCoach(lang, "jg_opposite_safe", ("jg", jname)), Prediction = predText };
        }

        if (_kb.UltGankJunglers.Contains(jcid) && jg.Level >= 6 && t <= 900.0)
        {
            string rlvl = evAge > 35.0 ? "HIGH" : "MED";
            return new JungleRadarReport
            {
                JunglerId = jcid, JunglerName = jname, RiskLevel = rlvl,
                RiskLabel = _i18n.TrCoach(lang, rlvl == "HIGH" ? "jg_risk_high" : "jg_risk_med"),
                Headline = _i18n.TrCoach(lang, "jg_lv6_threat", ("jg", jname), ("lv", jg.Level)),
                Prediction = predText,
            };
        }

        string mLvl = evAge > 40.0 ? "MED" : "LOW";
        return new JungleRadarReport
        {
            JunglerId = jcid, JunglerName = jname, RiskLevel = mLvl,
            RiskLabel = _i18n.TrCoach(lang, mLvl == "MED" ? "jg_risk_med" : "jg_risk_low"),
            Headline = evAge <= 60.0 ? _i18n.TrCoach(lang, "jg_recent_event", ("sec", B5(evAge))) : clearPred,
            Prediction = predText,
        };
    }

    public List<string> ComputeUpcomingHints(DataDragonService dd, string role, LiveGameState? live, string jgStartSide = "AUTO")
    {
        if (live is not { Active: true }) return new();
        string lang = dd.Locale;
        double t = live.GameTime;
        var hints = new List<string>();
        static int B5(double s) => Math.Max(5, (int)((s + 4) / 5) * 5);

        var soonRespawns = live.Enemies.Where(p => p.IsDead && p.RespawnTimer is >= 4.0 and <= 20.0).OrderBy(p => p.RespawnTimer).ToList();
        if (soonRespawns.Count > 0)
        {
            var en = soonRespawns[0];
            var ecid = dd.ResolveChampionId(string.IsNullOrEmpty(en.RawChampionName) ? en.ChampionName : en.RawChampionName) ?? en.ChampionName;
            hints.Add(_i18n.TrCoach(lang, "up_respawn_ambush", ("name", dd.GetChampionName(ecid)), ("sec", B5(en.RespawnTimer))));
        }

        double nextDrake = live.LastDragonKillTime > 0 ? live.LastDragonKillTime + 300.0 : 300.0;
        double drakeIn = nextDrake - t;
        if (drakeIn is >= 5.0 and <= 55.0)
            hints.Add(_i18n.TrCoach(lang, "up_drake_respawn", ("sec", B5(drakeIn))));

        double nextBaron = live.LastBaronKillTime > 0 ? live.LastBaronKillTime + 360.0 : 1200.0;
        double baronIn = nextBaron - t;
        if (t >= 1080.0 && baronIn is >= 5.0 and <= 60.0)
            hints.Add(_i18n.TrCoach(lang, "up_baron_respawn", ("sec", B5(baronIn))));

        if (t is >= 795.0 and < 840.0)
            hints.Add(_i18n.TrCoach(lang, "up_plates_fall", ("sec", B5(840.0 - t))));

        var radar = ComputeJungleRadar(dd, role, live, jgStartSide);
        if (radar is { RiskLevel: "HIGH" }) hints.Add(radar.Headline);

        var opp = live.Enemies.FirstOrDefault(p => p.Position == role);
        if (opp is { Level: 5 } && live.MyLevel <= 6)
        {
            var ocid = dd.ResolveChampionId(string.IsNullOrEmpty(opp.RawChampionName) ? opp.ChampionName : opp.RawChampionName) ?? opp.ChampionName;
            hints.Add(_i18n.TrCoach(lang, "up_lv6_spike", ("name", dd.GetChampionName(ocid))));
        }

        int turrets = live.AllyTurretsLost + live.EnemyTurretsLost;
        if (turrets >= 1 && t is >= 600.0 and <= 1200.0)
            hints.Add(_i18n.TrCoach(lang, "up_turret_rotate", ("n", turrets)));

        if (t is >= 95.0 and <= 1200.0)
        {
            double cannonT = t < 900.0
                ? 125.0 + (Math.Max(0, (int)((t - 125.0) / 90.0)) + 1) * 90.0
                : 905.0 + (Math.Max(0, (int)((t - 905.0) / 60.0)) + 1) * 60.0;
            double cin = cannonT - t;
            if (cin is >= 5.0 and <= 25.0) hints.Add(_i18n.TrCoach(lang, "up_cannon_wave", ("sec", B5(cin))));
        }

        return hints.Take(4).ToList();
    }

    public (string LaneDiff, List<string> Watches) ComputeLaneDiffAndScanners(DataDragonService dd, string role, LiveGameState? live)
    {
        if (live is not { Active: true }) return ("", new());
        string lang = dd.Locale;

        string laneDiff = "";
        var opp = live.Enemies.FirstOrDefault(p => p.Position == role);
        if (opp != null)
        {
            int myGoldVal = live.MyItems.Sum(dd.GetItemGold);
            int oppGoldVal = opp.ItemIds.Sum(dd.GetItemGold);
            int bucket = (int)Math.Round((myGoldVal - oppGoldVal) / 50.0) * 50;
            var ocid = dd.ResolveChampionId(string.IsNullOrEmpty(opp.RawChampionName) ? opp.ChampionName : opp.RawChampionName) ?? opp.ChampionName;
            var oname = dd.GetChampionName(ocid);
            if (bucket >= 450) laneDiff = _i18n.TrCoach(lang, "diff_ahead", ("gold", bucket), ("name", oname));
            else if (bucket <= -450) laneDiff = _i18n.TrCoach(lang, "diff_behind", ("gold", Math.Abs(bucket)), ("name", oname));
            else laneDiff = _i18n.TrCoach(lang, "diff_even", ("name", oname), ("dg", bucket));
        }

        int[] zhonyaIds = { 3157, 2420, 2421 }, gaIds = { 3026 }, qssIds = { 3139, 3140 },
              gwIds = { 3075, 3076, 3123, 3165, 3916, 3033, 6609 }, shIds = { 3102, 3814 };
        var zh = new List<string>(); var ga = new List<string>(); var qs = new List<string>();
        var gw = new List<string>(); var sh = new List<string>();

        foreach (var ep in live.Enemies)
        {
            var ecid = dd.ResolveChampionId(string.IsNullOrEmpty(ep.RawChampionName) ? ep.ChampionName : ep.RawChampionName) ?? ep.ChampionName;
            var ename = dd.GetChampionName(ecid);
            if (ep.ItemIds.Any(zhonyaIds.Contains)) zh.Add(ename);
            if (ep.ItemIds.Any(gaIds.Contains)) ga.Add(ename);
            if (ep.ItemIds.Any(qssIds.Contains) || ep.Spell1.Contains("cleanse", StringComparison.OrdinalIgnoreCase) || ep.Spell2.Contains("cleanse", StringComparison.OrdinalIgnoreCase) || ep.Spell1.Contains("purificar", StringComparison.OrdinalIgnoreCase) || ep.Spell2.Contains("purificar", StringComparison.OrdinalIgnoreCase))
                qs.Add(ename);
            if (ep.ItemIds.Any(gwIds.Contains)) gw.Add(ename);
            if (ep.ItemIds.Any(shIds.Contains)) sh.Add(ename);
        }

        var watches = new List<string>();
        if (zh.Count > 0) watches.Add(_i18n.TrCoach(lang, "scan_zhonya", ("names", string.Join(", ", zh.Take(3)))));
        if (ga.Count > 0) watches.Add(_i18n.TrCoach(lang, "scan_ga", ("names", string.Join(", ", ga.Take(3)))));
        if (qs.Count > 0) watches.Add(_i18n.TrCoach(lang, "scan_qss", ("names", string.Join(", ", qs.Take(3)))));
        if (gw.Count > 0) watches.Add(_i18n.TrCoach(lang, "scan_antiheal", ("names", string.Join(", ", gw.Take(3)))));
        if (sh.Count > 0) watches.Add(_i18n.TrCoach(lang, "scan_spellshield", ("names", string.Join(", ", sh.Take(3)))));

        double mins = live.GameTime > 0 ? live.GameTime / 60.0 : 0.0;
        if (mins >= 8.0 && live.MyWardScore < mins * 0.45)
            watches.Add(_i18n.TrCoach(lang, "scan_vision_low", ("ws", live.MyWardScore), ("m", (int)mins)));
        if (watches.Count == 0) watches.Add(_i18n.TrCoach(lang, "scan_clean"));

        return (laneDiff, watches);
    }

    public Dictionary<string, string> ComputeLiveCallouts(DataDragonService dd, string role, LiveGameState? live, int? nextBuyId = null)
    {
        string lang = dd.Locale;
        if (live is not { Active: true })
        {
            return new()
            {
                ["ally_carry"] = "",
                ["enemy_threat"] = "",
                ["recall"] = "",
                ["objective_window"] = _i18n.TrCoach(lang, "obj_default"),
                ["death_discipline"] = "",
            };
        }
        double mins = live.GameTime > 0 ? live.GameTime / 60.0 : 0.0;
        string myCid = dd.ResolveChampionId(live.MyChampion) ?? "";

        string allyCarry = "";
        var others = live.Allies.Where(p => (dd.ResolveChampionId(string.IsNullOrEmpty(p.RawChampionName) ? p.ChampionName : p.RawChampionName) ?? "") != myCid).ToList();
        if (others.Count > 0)
        {
            var best = others.OrderByDescending(p => p.Kills * 2 + p.Assists + p.CreepScore * 0.05 - p.Deaths * 1.5).First();
            if (best.Kills >= 3)
            {
                var cn = dd.GetChampionName(dd.ResolveChampionId(string.IsNullOrEmpty(best.RawChampionName) ? best.ChampionName : best.RawChampionName) ?? best.ChampionName);
                allyCarry = _i18n.TrCoach(lang, "win_con_ally", ("name", cn), ("k", best.Kills), ("d", best.Deaths), ("a", best.Assists), ("lv", best.Level));
            }
        }

        string enemyThreat = "";
        if (live.Enemies.Count > 0)
        {
            var top = live.Enemies.OrderByDescending(p => p.Kills * 2 + p.Level + p.CreepScore * 0.05 - p.Deaths).First();
            if (top.Kills >= 3)
            {
                var en = dd.GetChampionName(dd.ResolveChampionId(string.IsNullOrEmpty(top.RawChampionName) ? top.ChampionName : top.RawChampionName) ?? top.ChampionName);
                enemyThreat = _i18n.TrCoach(lang, "main_threat", ("name", en), ("k", top.Kills), ("d", top.Deaths), ("a", top.Assists), ("lv", top.Level));
            }
        }

        int dispGold = ((int)live.MyGold / 50) * 50;
        string recall = "";
        if (nextBuyId.HasValue)
        {
            int cost = dd.GetItemGold(nextBuyId.Value);
            if (cost > 0 && live.MyGold >= cost)
                recall = _i18n.TrCoach(lang, "recall_buy_now", ("gold", dispGold), ("item", dd.GetItemName(nextBuyId.Value)));
            else if (live.MyGold >= 1350 && mins >= 3.0)
                recall = _i18n.TrCoach(lang, "recall_tempo", ("gold", dispGold));
        }
        else if (live.MyGold >= 1350 && mins >= 3.0)
            recall = _i18n.TrCoach(lang, "recall_tempo", ("gold", dispGold));

        static int B10(double s) => Math.Max(5, (int)((Math.Max(0, s) + 5) / 10) * 10);
        int deadE = live.Enemies.Count(p => p.IsDead), deadA = live.Allies.Count(p => p.IsDead);
        double nextDrake = live.LastDragonKillTime > 0 ? live.LastDragonKillTime + 300.0 : 300.0;
        double nextBaron = live.LastBaronKillTime > 0 ? live.LastBaronKillTime + 360.0 : 1200.0;

        string objMsg;
        if (deadE >= 2 && deadE > deadA) objMsg = _i18n.TrCoach(lang, "numbers_adv", ("n", deadE));
        else if (live.DragonsAlly == 3) objMsg = _i18n.TrCoach(lang, "soul_point");
        else if (live.DragonsEnemy == 3) objMsg = _i18n.TrCoach(lang, "deny_soul");
        else if (nextDrake - live.GameTime is > 5.0 and <= 60.0) objMsg = _i18n.TrCoach(lang, "clock_drake", ("sec", B10(nextDrake - live.GameTime)));
        else if (mins >= 18.0 && nextBaron - live.GameTime is > 5.0 and <= 60.0) objMsg = _i18n.TrCoach(lang, "clock_baron", ("sec", B10(nextBaron - live.GameTime)));
        else if (mins < 5.0) objMsg = _i18n.TrCoach(lang, "clock_drake", ("sec", B10(300 - live.GameTime)));
        else if (mins < 8.0) objMsg = _i18n.TrCoach(lang, "clock_grubs", ("sec", B10(480 - live.GameTime)));
        else if (mins < 14.0) objMsg = _i18n.TrCoach(lang, "clock_plates");
        else if (mins < 15.0) objMsg = _i18n.TrCoach(lang, "clock_herald", ("sec", B10(900 - live.GameTime)));
        else if (mins < 20.0) objMsg = _i18n.TrCoach(lang, "clock_baron", ("sec", B10(1200 - live.GameTime)));
        else objMsg = _i18n.TrCoach(lang, "clock_late", ("a", live.DragonsAlly), ("e", live.DragonsEnemy));

        string deathMsg = "";
        if (mins >= 4.0)
        {
            if (live.MyDeaths == 0) deathMsg = _i18n.TrCoach(lang, "disc_zero");
            else if (live.MyDeaths >= Math.Max(3, (int)(mins / 4) + 1)) deathMsg = _i18n.TrCoach(lang, "disc_bleed", ("d", live.MyDeaths));
            else deathMsg = _i18n.TrCoach(lang, "disc_ok", ("d", live.MyDeaths));
        }

        return new()
        {
            ["ally_carry"] = allyCarry,
            ["enemy_threat"] = enemyThreat,
            ["recall"] = recall,
            ["objective_window"] = objMsg,
            ["death_discipline"] = deathMsg,
        };
    }

    public CoachActionPlan GenerateCoachPlan(
        DataDragonService dd, string champId, string role, IEnumerable<string> allies, IEnumerable<string> enemies,
        LiveGameState? liveGame = null, int? nextBuyId = null, string jgStartSide = "AUTO")
    {
        string lang = dd.Locale;
        var tpl = GetBuildTemplate(champId, role);
        var prof = GetProfile(champId);
        var allyList = allies.Where(x => !string.IsNullOrEmpty(x)).ToList();
        var enemyList = enemies.Where(x => !string.IsNullOrEmpty(x)).ToList();
        var allyComp = AnalyzeComp(allyList.Append(champId));

        string teamId, winCon;
        if (allyComp["engage"] >= 2 && allyComp["frontline"] >= 1)
        { teamId = _i18n.TrCoach(lang, "team_engage"); winCon = _i18n.TrCoach(lang, "win_engage"); }
        else if (allyComp["poke"] >= 2)
        { teamId = _i18n.TrCoach(lang, "team_poke"); winCon = _i18n.TrCoach(lang, "win_poke"); }
        else if (allyList.Append(champId).Any(a => GetProfile(a).Tags.Contains("splitpush")))
        { teamId = _i18n.TrCoach(lang, "team_split"); winCon = _i18n.TrCoach(lang, "win_split"); }
        else
        { teamId = _i18n.TrCoach(lang, "team_pick"); winCon = _i18n.TrCoach(lang, "win_pick"); }

        string matchupTarget = enemyList.FirstOrDefault(e => GetProfile(e).Roles.Contains(role)) ?? (enemyList.FirstOrDefault() ?? "");
        string laneOppName = "", laneStatus = "", matchupTip;
        if (!string.IsNullOrEmpty(matchupTarget))
        {
            laneOppName = dd.GetChampionName(matchupTarget);
            var tProf = GetProfile(matchupTarget);
            if (prof.Counters.Contains(matchupTarget))
            { laneStatus = _i18n.TrCoach(lang, "lane_favored"); matchupTip = _i18n.TrCoach(lang, "matchup_favored", ("name", laneOppName)); }
            else if (tProf.Counters.Contains(champId))
            { laneStatus = _i18n.TrCoach(lang, "lane_tough"); matchupTip = _i18n.TrCoach(lang, "matchup_tough", ("name", laneOppName)); }
            else if (tProf.Tags.Contains("immobile"))
            { laneStatus = _i18n.TrCoach(lang, "lane_immobile"); matchupTip = _i18n.TrCoach(lang, "matchup_immobile", ("name", laneOppName)); }
            else
            { laneStatus = _i18n.TrCoach(lang, "lane_skill"); matchupTip = _i18n.TrCoach(lang, "matchup_skill", ("name", laneOppName)); }
        }
        else matchupTip = _i18n.TrCoach(lang, "matchup_none");

        var ej = enemyList.FirstOrDefault(e => GetProfile(e).Roles.Contains("JUNGLE"));
        string jungleWatch = !string.IsNullOrEmpty(ej)
            ? _i18n.TrCoach(lang, GetProfile(ej).EarlyGanker ? "jungle_early" : "jungle_full", ("name", dd.GetChampionName(ej)))
            : _i18n.TrCoach(lang, "jungle_generic");

        double gt = liveGame is { Active: true } ? liveGame.GameTime : 0.0;
        double mins = gt > 0 ? gt / 60.0 : 0.0;
        int mm = (int)mins, ss = (int)(gt % 60);
        string pTitle; List<string> pTasks;
        if (liveGame is not { Active: true } || mins < 1.5)
        {
            pTitle = _i18n.TrCoach(lang, "phase_1_title");
            pTasks = new() { _i18n.TrCoach(lang, "phase_1_t1"), _i18n.TrCoach(lang, "phase_1_t2"), _i18n.TrCoach(lang, "phase_1_t3") };
        }
        else if (mins < 5.0)
        {
            pTitle = _i18n.TrCoach(lang, "phase_2_title", ("mm", mm), ("ss", ss));
            pTasks = new() { _i18n.TrCoach(lang, "phase_2_t1"), _i18n.TrCoach(lang, "phase_2_t2"), _i18n.TrCoach(lang, "phase_2_t3") };
        }
        else if (mins < 14.0)
        {
            pTitle = _i18n.TrCoach(lang, "phase_3_title", ("mm", mm), ("ss", ss));
            pTasks = new() { _i18n.TrCoach(lang, "phase_3_t1"), _i18n.TrCoach(lang, "phase_3_t2"), _i18n.TrCoach(lang, "phase_3_t3") };
        }
        else if (mins < 20.0)
        {
            pTitle = _i18n.TrCoach(lang, "phase_4_title", ("mm", mm), ("ss", ss));
            pTasks = new() { _i18n.TrCoach(lang, "phase_4_t1"), _i18n.TrCoach(lang, "phase_4_t2"), _i18n.TrCoach(lang, "phase_4_t3") };
        }
        else
        {
            pTitle = _i18n.TrCoach(lang, "phase_5_title", ("mm", mm), ("ss", ss));
            pTasks = new() { _i18n.TrCoach(lang, "phase_5_t1"), _i18n.TrCoach(lang, "phase_5_t2"), _i18n.TrCoach(lang, "phase_5_t3") };
        }

        string pace = "";
        if (liveGame is { Active: true } && mins >= 2.0)
        {
            double cspm = liveGame.MyCs / mins;
            double target = role == "SUPPORT" ? 4.0 : (role == "JUNGLE" ? 6.5 : 8.0);
            string st = _i18n.TrCoach(lang, cspm >= target - 0.8 ? "pace_on" : "pace_behind");
            pace = _i18n.TrCoach(lang, "pace_fmt",
                ("cs", liveGame.MyCs), ("cspm", cspm), ("target", target), ("status", st),
                ("gold", ((int)liveGame.MyGold / 50) * 50), ("k", liveGame.MyKills), ("d", liveGame.MyDeaths), ("a", liveGame.MyAssists));
        }

        var locArch = _i18n.GetArchetypePack(lang, prof.Archetype);
        var callouts = ComputeLiveCallouts(dd, role, liveGame, nextBuyId);
        var radar = ComputeJungleRadar(dd, role, liveGame, jgStartSide);
        var upcoming = ComputeUpcomingHints(dd, role, liveGame, jgStartSide);
        var (laneDiff, watches) = ComputeLaneDiffAndScanners(dd, role, liveGame);
        var (combos, counters) = ComputeSynergyAndCounterMatrix(dd, champId, allyList, enemyList);

        return new CoachActionPlan
        {
            WinCondition = winCon,
            TeamIdentity = teamId,
            LaningPlan = locArch?.LaningPlan ?? tpl.LaningPlan,
            MatchupTip = matchupTip,
            JungleWatch = jungleWatch,
            MidLatePlan = locArch?.MidLatePlan ?? tpl.MidLatePlan,
            Powerspikes = locArch?.Powerspikes ?? tpl.Powerspikes,
            CurrentPhaseTitle = pTitle,
            CurrentPhaseTasks = pTasks,
            LivePaceSummary = pace,
            LaneOpponentId = matchupTarget,
            LaneOpponentName = laneOppName,
            LaneStatus = laneStatus,
            AllyCarryCallout = callouts["ally_carry"],
            EnemyThreatCallout = callouts["enemy_threat"],
            RecallCallout = callouts["recall"],
            ObjectiveWindowCallout = callouts["objective_window"],
            DeathDisciplineCallout = callouts["death_discipline"],
            UpcomingHints = upcoming,
            LaneDiffSummary = laneDiff,
            EnemyCombatWatches = watches,
            JungleRadar = radar,
            AllySynergyCombos = combos,
            EnemyCounterPlaybook = counters,
        };
    }
}
