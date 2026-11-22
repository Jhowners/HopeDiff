using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace ApexCoach.Models;

public sealed class OverlaySettings
{
    [JsonPropertyName("language")]
    public string Language { get; set; } = DetectDefaultLanguage();

    [JsonPropertyName("opacity")]
    public double Opacity { get; set; } = 0.94;

    [JsonPropertyName("hotkey")]
    public string Hotkey { get; set; } = "F9";

    [JsonPropertyName("always_on_top")]
    public bool AlwaysOnTop { get; set; } = true;

    [JsonPropertyName("preferred_role")]
    public string PreferredRole { get; set; } = "MID";

    [JsonPropertyName("include_hard_champs")]
    public bool IncludeHardChamps { get; set; } = true;

    [JsonPropertyName("preferred_champions")]
    public List<string> PreferredChampions { get; set; } = new();

    [JsonPropertyName("riot_api_key")]
    public string RiotApiKey { get; set; } = "";

    [JsonPropertyName("riot_region")]
    public string RiotRegion { get; set; } = "na1";

    [JsonPropertyName("llm_provider")]
    public string LlmProvider { get; set; } = "gemini";

    [JsonPropertyName("llm_api_key")]
    public string LlmApiKey { get; set; } = "";

    [JsonPropertyName("post_match_prompt")]
    public bool PostMatchPromptEnabled { get; set; } = true;

    [JsonPropertyName("feedback_url")]
    public string FeedbackWebhookUrl { get; set; } = "";

    public static string DetectDefaultLanguage()
    {
        var ui = CultureInfo.CurrentUICulture.Name.ToLowerInvariant();
        if (ui.StartsWith("pt")) return "pt_BR";
        if (ui.StartsWith("es")) return "es_ES";
        if (ui.StartsWith("ja")) return "ja_JP";
        // Fallback check on system installed UI / region if Windows is en-US in Brazil
        var region = RegionInfo.CurrentRegion.TwoLetterISORegionName.ToUpperInvariant();
        if (region == "BR" || region == "PT") return "pt_BR";
        return "en_US";
    }

    public static OverlaySettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<OverlaySettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        var fresh = new OverlaySettings();
        fresh.Save(path);
        return fresh;
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch { }
    }
}

public sealed class RuneSetupData
{
    [JsonPropertyName("primary_tree")] public int PrimaryTree { get; set; }
    [JsonPropertyName("secondary_tree")] public int SecondaryTree { get; set; }
    [JsonPropertyName("perks")] public List<int> Perks { get; set; } = new();
    [JsonPropertyName("note")] public string Note { get; set; } = "";
}

public sealed class BuildTemplateData
{
    [JsonPropertyName("starter")] public List<int> Starter { get; set; } = new();
    [JsonPropertyName("boots")] public List<int> Boots { get; set; } = new();
    [JsonPropertyName("core")] public List<int> Core { get; set; } = new();
    [JsonPropertyName("situational")] public List<int> Situational { get; set; } = new();
    [JsonPropertyName("summoners")] public List<int> Summoners { get; set; } = new();
    [JsonPropertyName("skill_max")] public string SkillMax { get; set; } = "Q > W > E";
    [JsonPropertyName("runes")] public RuneSetupData Runes { get; set; } = new();
    [JsonPropertyName("laning_plan")] public string LaningPlan { get; set; } = "";
    [JsonPropertyName("mid_late_plan")] public string MidLatePlan { get; set; } = "";
    [JsonPropertyName("powerspikes")] public string Powerspikes { get; set; } = "";
}

public sealed class ChampionProfileData
{
    [JsonPropertyName("roles")] public List<string> Roles { get; set; } = new() { "MID" };
    [JsonPropertyName("damage")] public string Damage { get; set; } = "AD";
    [JsonPropertyName("tier")] public string Tier { get; set; } = "A";
    [JsonPropertyName("difficulty")] public string Difficulty { get; set; } = "Med";
    [JsonPropertyName("archetype")] public string Archetype { get; set; } = "bruiser_fighter";
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();
    [JsonPropertyName("counters")] public List<string> Counters { get; set; } = new();
    [JsonPropertyName("synergies")] public List<string> Synergies { get; set; } = new();
    [JsonPropertyName("blind_safe")] public bool BlindSafe { get; set; }
    [JsonPropertyName("early_ganker")] public bool EarlyGanker { get; set; }
}

public sealed class KnowledgeBaseRoot
{
    [JsonPropertyName("profiles")] public Dictionary<string, ChampionProfileData> Profiles { get; set; } = new();
    [JsonPropertyName("archetype_templates")] public Dictionary<string, BuildTemplateData> ArchetypeTemplates { get; set; } = new();
    [JsonPropertyName("champion_overrides")] public Dictionary<string, BuildTemplateData> ChampionOverrides { get; set; } = new();
    [JsonPropertyName("heavy_healers")] public HashSet<string> HeavyHealers { get; set; } = new();
    [JsonPropertyName("heavy_shielders")] public HashSet<string> HeavyShielders { get; set; } = new();
    [JsonPropertyName("tank_armor_stackers")] public HashSet<string> TankArmorStackers { get; set; } = new();
    [JsonPropertyName("hard_cc_pick_threats")] public HashSet<string> HardCcPickThreats { get; set; } = new();
    [JsonPropertyName("dash_heavy_champs")] public HashSet<string> DashHeavyChamps { get; set; } = new();
    [JsonPropertyName("ult_gank_junglers")] public HashSet<string> UltGankJunglers { get; set; } = new();
    [JsonPropertyName("high_mmr_meta_reasons")] public Dictionary<string, string> HighMmrMetaReasons { get; set; } = new();
}

public sealed class ChampSelectMember
{
    public int CellId { get; set; }
    public string Role { get; set; } = "";
    public int ChampKey { get; set; }
    public int HoverKey { get; set; }
}

public sealed class ChampSelectState
{
    public bool Active { get; set; }
    public string Phase { get; set; } = "";
    public string MyRole { get; set; } = "";
    public int MyChampKey { get; set; }
    public int MyHoverKey { get; set; }
    public List<ChampSelectMember> Allies { get; set; } = new();
    public List<ChampSelectMember> Enemies { get; set; } = new();
    public List<int> Bans { get; set; } = new();
}

public sealed class LivePlayerInfo
{
    public string SummonerName { get; set; } = "";
    public string ChampionName { get; set; } = "";
    public string RawChampionName { get; set; } = "";
    public string Team { get; set; } = "ORDER";
    public string Position { get; set; } = "";
    public int Level { get; set; } = 1;
    public int Kills { get; set; }
    public int Deaths { get; set; }
    public int Assists { get; set; }
    public int CreepScore { get; set; }
    public double WardScore { get; set; }
    public List<int> ItemIds { get; set; } = new();
    public bool IsDead { get; set; }
    public double RespawnTimer { get; set; }
    public string Spell1 { get; set; } = "";
    public string Spell2 { get; set; } = "";
    public string Keystone { get; set; } = "";
}

public sealed class LiveGameState
{
    public bool Active { get; set; }
    public double GameTime { get; set; }
    public string GameMode { get; set; } = "";
    public string MyChampion { get; set; } = "";
    public string MyRole { get; set; } = "";
    public string MyTeam { get; set; } = "ORDER";
    public int MyLevel { get; set; } = 1;
    public double MyGold { get; set; }
    public int MyCs { get; set; }
    public int MyKills { get; set; }
    public int MyDeaths { get; set; }
    public int MyAssists { get; set; }
    public List<int> MyItems { get; set; } = new();
    public List<LivePlayerInfo> Allies { get; set; } = new();
    public List<LivePlayerInfo> Enemies { get; set; } = new();
    public int DragonsAlly { get; set; }
    public int DragonsEnemy { get; set; }
    public int BaronsAlly { get; set; }
    public int BaronsEnemy { get; set; }
    public double LastDragonKillTime { get; set; }
    public double LastBaronKillTime { get; set; }
    public int AllyTurretsLost { get; set; }
    public int EnemyTurretsLost { get; set; }
    public double MyWardScore { get; set; }
    public Dictionary<string, double> PlayerLastEventTime { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class PatchChangeEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("champ_id")] public string? ChampId { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "CHAMPION";
    [JsonPropertyName("direction")] public string Direction { get; set; } = "ADJUSTED";
    [JsonPropertyName("patch_label")] public string PatchLabel { get; set; } = "";
    [JsonPropertyName("context")] public string Context { get; set; } = "";
    [JsonPropertyName("changes")] public List<string> Changes { get; set; } = new();
}

public sealed class ChallengerChampStat
{
    [JsonPropertyName("champ_id")] public string ChampId { get; set; } = "";
    [JsonPropertyName("games")] public int Games { get; set; }
    [JsonPropertyName("wins")] public int Wins { get; set; }
    [JsonPropertyName("top_items")] public List<int> TopItems { get; set; } = new();
    [JsonIgnore] public double WinRate => Games > 0 ? Wins * 100.0 / Games : 50.0;
}

public sealed class MetaSnapshot
{
    [JsonPropertyName("patch_label")] public string PatchLabel { get; set; } = "26.23";
    [JsonPropertyName("ddragon_version")] public string DdragonVersion { get; set; } = "16.23.1";
    [JsonPropertyName("synced_at")] public double SyncedAt { get; set; }
    [JsonPropertyName("source_summary")] public string SourceSummary { get; set; } = "";
    [JsonPropertyName("locale")] public string Locale { get; set; } = "en_US";
    [JsonPropertyName("champion_changes")] public Dictionary<string, PatchChangeEntry> ChampionChanges { get; set; } = new();
    [JsonPropertyName("item_changes")] public List<PatchChangeEntry> ItemChanges { get; set; } = new();
    [JsonPropertyName("challenger_stats")] public Dictionary<string, ChallengerChampStat> ChallengerStats { get; set; } = new();
}

public sealed class BadgeChip
{
    public string Text { get; set; } = "";
    public string BackgroundHex { get; set; } = "#1E3A5F";
    public string ForegroundHex { get; set; } = "#F5EFE6";
}

public sealed class PickRecommendation
{
    public string ChampId { get; set; } = "";
    public string ChampName { get; set; } = "";
    public double Score { get; set; }
    public string Grade { get; set; } = "A";
    public string Tier { get; set; } = "A";
    public string DamageType { get; set; } = "AD";
    public bool IsTopPick { get; set; }
    public ImageSource? Icon { get; set; }
    public List<BadgeChip> Badges { get; set; } = new();
    public List<string> BeatsNames { get; set; } = new();
    public List<string> CounteredByNames { get; set; } = new();
    public List<string> SynergyNames { get; set; } = new();
    public List<string> Reasons { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string SummaryLine { get; set; } = "";
    public string BeatsLine { get; set; } = "";
    public string WeakLine { get; set; } = "";
    public string SynergyLine { get; set; } = "";
}

public sealed class DraftHealthReport
{
    public string DamageSplit { get; set; } = "";
    public bool HasFrontline { get; set; }
    public bool HasEngage { get; set; }
    public bool HasPeel { get; set; }
    public bool HasWaveclear { get; set; }
    public string ScalingLabel { get; set; } = "";
    public List<string> Warnings { get; set; } = new();
}

public sealed class ThreatAlert
{
    public string Severity { get; set; } = "HIGH";
    public string Title { get; set; } = "";
    public string Action { get; set; } = "";
    public int SuggestedItemId { get; set; }
}

public sealed class AdaptiveBuildGuide
{
    public string ChampId { get; set; } = "";
    public string ChampName { get; set; } = "";
    public string Role { get; set; } = "";
    public List<int> Starter { get; set; } = new();
    public int RecommendedBoot { get; set; }
    public string BootReason { get; set; } = "";
    public List<int> AllBootOptions { get; set; } = new();
    public List<int> CoreItems { get; set; } = new();
    public List<int> SituationalItems { get; set; } = new();
    public List<int> Summoners { get; set; } = new();
    public string SkillMax { get; set; } = "Q > W > E";
    public int PrimaryTree { get; set; }
    public int SecondaryTree { get; set; }
    public List<int> Perks { get; set; } = new();
    public string RuneNote { get; set; } = "";
    public List<ThreatAlert> Alerts { get; set; } = new();
    public List<int> OwnedItemIds { get; set; } = new();
    public List<int> AdaptiveItemIds { get; set; } = new();
    public int? NextBuyId { get; set; }
    public int NextBuyGoldNeeded { get; set; }
    public string NextBuyReason { get; set; } = "";
    public string SourceBadge { get; set; } = "";
    public bool IsHighEloLive { get; set; }
    public string BestBuildHeadline { get; set; } = "";
    public string BestBuildWhy { get; set; } = "";
}

public sealed class HighEloBuildOption
{
    public List<int> Items { get; set; } = new();
    public int Games { get; set; }
    public int Wins { get; set; }
    public double PickRate { get; set; }

    [JsonIgnore]
    public double WinRate => Games > 0 ? Math.Round(Wins * 100.0 / Games, 1) : 50.0;
}

public sealed class HighEloCounterEntry
{
    public string ChampName { get; set; } = "";
    public int Games { get; set; }
    public double WinRateVs { get; set; }
}

public sealed class HighEloBuildData
{
    public int SchemaVersion { get; set; } = 3;
    public string ChampId { get; set; } = "";
    public string Role { get; set; } = "";
    public string LaneOpponentId { get; set; } = "";
    public string SourceTier { get; set; } = "master_plus";
    public double FetchedAt { get; set; }
    public int Games { get; set; }
    public double WinRate { get; set; }
    public double PickRate { get; set; }
    public double BanRate { get; set; }
    public List<int> StarterIds { get; set; } = new();
    public List<int> BootsIds { get; set; } = new();
    public List<int> CoreItems { get; set; } = new();
    public List<int> SituationalItems { get; set; } = new();
    public List<int> SummonerIds { get; set; } = new();
    public string SkillMax { get; set; } = "";
    public int PrimaryTree { get; set; }
    public int SecondaryTree { get; set; }
    public List<int> Perks { get; set; } = new();
    public List<HighEloCounterEntry> MatchupCounters { get; set; } = new();
    public List<HighEloBuildOption> CoreOptions { get; set; } = new();
    public List<HighEloBuildOption> BootOptions { get; set; } = new();
    public List<HighEloBuildOption> SummonerOptions { get; set; } = new();

    [JsonIgnore]
    public bool HasValidBuild => CoreItems.Count >= 3 || (BootsIds.Count > 0 && Perks.Count >= 6);
}

public sealed class JungleRadarReport
{
    public string JunglerId { get; set; } = "";
    public string JunglerName { get; set; } = "";
    public string RiskLevel { get; set; } = "LOW";
    public string RiskLabel { get; set; } = "";
    public string Headline { get; set; } = "";
    public string Prediction { get; set; } = "";
}

public sealed class SynergyCounterItem
{
    public string Text { get; set; } = "";
    public string AccentHex { get; set; } = "#00E5D1";
}

public sealed class CoachActionPlan
{
    public string WinCondition { get; set; } = "";
    public string TeamIdentity { get; set; } = "";
    public string LaningPlan { get; set; } = "";
    public string MatchupTip { get; set; } = "";
    public string JungleWatch { get; set; } = "";
    public string MidLatePlan { get; set; } = "";
    public string Powerspikes { get; set; } = "";
    public string CurrentPhaseTitle { get; set; } = "";
    public List<string> CurrentPhaseTasks { get; set; } = new();
    public string LivePaceSummary { get; set; } = "";
    public string LaneOpponentId { get; set; } = "";
    public string LaneOpponentName { get; set; } = "";
    public string LaneStatus { get; set; } = "";
    public string AllyCarryCallout { get; set; } = "";
    public string EnemyThreatCallout { get; set; } = "";
    public string RecallCallout { get; set; } = "";
    public string ObjectiveWindowCallout { get; set; } = "";
    public string DeathDisciplineCallout { get; set; } = "";
    public List<string> UpcomingHints { get; set; } = new();
    public string LaneDiffSummary { get; set; } = "";
    public List<string> EnemyCombatWatches { get; set; } = new();
    public JungleRadarReport? JungleRadar { get; set; }
    public List<SynergyCounterItem> AllySynergyCombos { get; set; } = new();
    public List<SynergyCounterItem> EnemyCounterPlaybook { get; set; } = new();
}

public sealed class MetaHeroEntry
{
    public string ChampId { get; set; } = "";
    public string ChampName { get; set; } = "";
    public List<string> Roles { get; set; } = new();
    public string MetaTier { get; set; } = "A";
    public double MetaScore { get; set; }
    public string DamageType { get; set; } = "AD";
    public string WhyMeta { get; set; } = "";
    public string PatchBadge { get; set; } = "";
    public string PatchDirection { get; set; } = "";
    public double? ChallengerWr { get; set; }
    public int ChallengerGames { get; set; }
    public ImageSource? Icon { get; set; }
}
