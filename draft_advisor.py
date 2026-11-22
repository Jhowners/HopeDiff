"""High-MMR Draft Recommender, Adaptive Itemizer, and Real-Time Coaching Engine."""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Dict, List, Optional, Sequence, Tuple

from ddragon_service import DataDragonService
from i18n import get_localized_archetype_texts, tr, tr_coach
from knowledge_base import (
    CHAMPION_PROFILES,
    DASH_HEAVY_CHAMPS,
    HARD_CC_PICK_THREATS,
    HEAVY_HEALERS,
    HEAVY_SHIELDERS,
    TANK_ARMOR_STACKERS,
    BuildTemplate,
    ChampionProfile,
    get_build_template,
    get_champion_profile,
)
from lcu_live_service import LiveGameState
from meta_sync_service import MetaSyncService

TIER_BASE_SCORE = {"S+": 78.0, "S": 72.0, "A": 65.0, "B": 58.0}


@dataclass
class PickRecommendation:
    champ_id: str
    champ_name: str
    score: float
    grade: str
    tier: str
    difficulty: str
    damage_type: str
    badges: List[str] = field(default_factory=list)
    reasons: List[str] = field(default_factory=list)
    warnings: List[str] = field(default_factory=list)


@dataclass
class ThreatAlert:
    severity: str  # "HIGH", "MED", "INFO"
    title: str
    action: str
    recommended_item_id: Optional[int] = None


@dataclass
class AdaptiveBuildGuide:
    champ_id: str
    champ_name: str
    role: str
    starter: List[int]
    recommended_boot: int
    boot_reason: str
    all_boot_options: List[int]
    core_items: List[int]
    situational_items: List[int]
    summoners: List[int]
    skill_max: str
    primary_tree: int
    secondary_tree: int
    perks: List[int]
    rune_note: str
    alerts: List[ThreatAlert] = field(default_factory=list)
    owned_item_ids: List[int] = field(default_factory=list)
    adaptive_item_ids: List[int] = field(default_factory=list)
    next_buy_id: Optional[int] = None
    next_buy_gold_needed: int = 0
    next_buy_reason: str = ""


@dataclass
class DraftHealthReport:
    damage_split: str
    ad_count: float
    ap_count: float
    has_frontline: bool
    has_engage: bool
    has_peel: bool
    has_waveclear: bool
    scaling_label: str  # "Early Snowball", "Mid Skirmish", "Late Scaling"
    warnings: List[str] = field(default_factory=list)
    summary: str = ""


@dataclass
class CoachActionPlan:
    win_condition: str
    team_identity: str
    laning_plan: str
    matchup_tip: str
    jungle_watch: str
    mid_late_plan: str
    powerspikes: str
    current_phase_title: str
    current_phase_tasks: List[str] = field(default_factory=list)
    live_pace_summary: str = ""
    lane_opponent_id: str = ""
    lane_opponent_name: str = ""
    lane_status: str = ""
    ally_carry_callout: str = ""
    enemy_threat_callout: str = ""
    recall_callout: str = ""
    objective_window_callout: str = ""
    death_discipline_callout: str = ""
    upcoming_hints: List[str] = field(default_factory=list)
    lane_diff_summary: str = ""
    enemy_combat_watches: List[str] = field(default_factory=list)
    jungle_radar: Optional["JungleRadarReport"] = None


@dataclass
class JungleRadarReport:
    jungler_id: str
    jungler_name: str
    risk_level: str  # "LOW", "MED", "HIGH"
    risk_label: str
    headline: str
    prediction: str


def _tier_grade(score: float) -> str:
    if score >= 88:
        return "S+"
    if score >= 80:
        return "S"
    if score >= 71:
        return "A"
    return "B"


def _analyze_comp(champ_ids: Sequence[str]) -> Dict[str, Any]:
    ad_cnt = 0
    ap_cnt = 0
    tank_cnt = 0
    engage_cnt = 0
    frontline_cnt = 0
    peel_cnt = 0
    dash_cnt = 0
    healer_cnt = 0
    shield_cnt = 0
    poke_cnt = 0
    immobile_cnt = 0

    for cid in champ_ids:
        if not cid:
            continue
        p = get_champion_profile(cid)
        if p.damage == "AD":
            ad_cnt += 1
        elif p.damage == "AP":
            ap_cnt += 1
        elif p.damage == "HYBRID":
            ad_cnt += 0.5
            ap_cnt += 0.5
        elif p.damage == "TANK":
            tank_cnt += 1

        if cid in TANK_ARMOR_STACKERS or "frontline" in p.tags:
            frontline_cnt += 1
        if "engage" in p.tags or "hook" in p.tags:
            engage_cnt += 1
        if "peel" in p.tags or "enchanter" in p.tags:
            peel_cnt += 1
        if cid in DASH_HEAVY_CHAMPS or "dash_heavy" in p.tags:
            dash_cnt += 1
        if cid in HEAVY_HEALERS or "healer" in p.tags:
            healer_cnt += 1
        if cid in HEAVY_SHIELDERS or "shielder" in p.tags:
            shield_cnt += 1
        if "poke" in p.tags:
            poke_cnt += 1
        if "immobile" in p.tags:
            immobile_cnt += 1

    return {
        "ad": ad_cnt,
        "ap": ap_cnt,
        "tanks": tank_cnt,
        "engage": engage_cnt,
        "frontline": frontline_cnt,
        "peel": peel_cnt,
        "dashes": dash_cnt,
        "healers": healer_cnt,
        "shielders": shield_cnt,
        "poke": poke_cnt,
        "immobile": immobile_cnt,
    }


def recommend_picks(
    ddragon: DataDragonService,
    my_role: str,
    allies: Sequence[str],
    enemies: Sequence[str],
    bans: Sequence[str],
    preferred_champs: Sequence[str] = (),
    include_hard_champs: bool = True,
    limit: int = 8,
    meta_sync: Optional[MetaSyncService] = None,
) -> List[PickRecommendation]:
    """Rank the strongest high-MMR champion picks for the given draft state."""
    lang = getattr(ddragon, "locale", "en_US")
    role = (my_role or "MID").upper()
    ally_set = {c for c in allies if c}
    enemy_set = {c for c in enemies if c}
    unavailable = ally_set | enemy_set | {c for c in bans if c}
    preferred_set = {c for c in preferred_champs if c}

    ally_comp = _analyze_comp(list(ally_set))
    enemy_comp = _analyze_comp(list(enemy_set))
    early_draft = len(enemy_set) <= 2

    recs: List[PickRecommendation] = []
    # Evaluate all known champions plus any DDragon champion
    all_ids = set(CHAMPION_PROFILES.keys()) | set(ddragon.champions_by_id.keys())

    for cid in all_ids:
        if cid in unavailable:
            continue
        prof = get_champion_profile(cid)
        if role not in prof.roles:
            continue
        if not include_hard_champs and prof.difficulty == "High":
            continue

        score = TIER_BASE_SCORE.get(prof.tier, 65.0)
        badges: List[str] = []
        reasons: List[str] = []
        warnings: List[str] = []

        # Primary role fit bonus
        if prof.roles[0] == role:
            score += 3.0

        # 1. Direct Counter vs Enemies
        beaten_enemies = [e for e in enemy_set if e in prof.counters]
        if beaten_enemies:
            score += min(16.0, 8.5 * len(beaten_enemies))
            badges.append(tr(lang, "badge_COUNTER"))
            names = ", ".join(ddragon.get_champion_name(e) for e in beaten_enemies[:3])
            reasons.append(tr_coach(lang, "rec_counter", names=names))

        # Check if any enemy counters us!
        countered_by = [
            e for e in enemy_set
            if cid in get_champion_profile(e).counters
        ]
        if countered_by:
            score -= min(18.0, 9.0 * len(countered_by))
            names = ", ".join(ddragon.get_champion_name(e) for e in countered_by[:2])
            warnings.append(tr_coach(lang, "rec_countered_by", names=names))

        # 2. Blind pick safety when enemy picks aren't revealed yet
        if early_draft and prof.blind_safe:
            score += 5.5
            badges.append(tr(lang, "badge_BLIND_SAFE"))
            reasons.append(tr_coach(lang, "rec_blind_safe"))

        # 3. Damage profile balance for our team
        if len(ally_set) >= 2:
            if ally_comp["ad"] >= 2.5 and ally_comp["ap"] < 1.0 and prof.damage == "AP":
                score += 9.5
                badges.append(tr(lang, "badge_AP_NEEDED"))
                reasons.append(tr_coach(lang, "rec_ap_needed"))
            elif ally_comp["ap"] >= 2.5 and ally_comp["ad"] < 1.0 and prof.damage == "AD":
                score += 9.0
                badges.append(tr(lang, "badge_AD_NEEDED"))
                reasons.append(tr_coach(lang, "rec_ad_needed"))

        # 4. Team Comp Structural Needs
        if len(ally_set) >= 2 and ally_comp["frontline"] == 0 and ("frontline" in prof.tags or prof.damage == "TANK"):
            score += 7.0
            badges.append(tr(lang, "badge_FRONTLINE"))
            reasons.append(tr_coach(lang, "rec_frontline"))

        if len(ally_set) >= 2 and ally_comp["engage"] == 0 and ("engage" in prof.tags or "hook" in prof.tags):
            score += 6.0
            badges.append(tr(lang, "badge_ENGAGE"))
            reasons.append(tr_coach(lang, "rec_engage"))

        # 5. Countering Enemy Comp Archetypes
        if enemy_comp["tanks"] >= 2 and ("anti_tank" in prof.tags):
            score += 7.5
            badges.append(tr(lang, "badge_ANTI_TANK"))
            reasons.append(tr_coach(lang, "rec_anti_tank"))

        if enemy_comp["dashes"] >= 2 and ("anti_dash" in prof.tags or "anti_dive" in prof.tags):
            score += 8.0
            badges.append(tr(lang, "badge_ANTI_DIVE"))
            reasons.append(tr_coach(lang, "rec_anti_dive"))

        if enemy_comp["ad"] >= 3 and enemy_comp["ap"] <= 0.5 and ("anti_ad" in prof.tags or prof.damage == "TANK"):
            score += 8.5
            badges.append(tr(lang, "badge_VS_FULL_AD"))
            reasons.append(tr_coach(lang, "rec_vs_full_ad"))

        if enemy_comp["ap"] >= 2.5 and ("anti_ap" in prof.tags):
            score += 8.0
            badges.append(tr(lang, "badge_VS_HEAVY_AP"))
            reasons.append(tr_coach(lang, "rec_vs_heavy_ap"))

        if enemy_comp["immobile"] >= 2 and ("pick" in prof.tags or "engage" in prof.tags or "dive" in prof.tags):
            score += 5.0
            reasons.append(tr_coach(lang, "lane_immobile"))

        if enemy_comp["poke"] >= 2 and ("engage" in prof.tags or "healer" in prof.tags or "anti_poke" in prof.tags):
            score += 5.0
            reasons.append(tr_coach(lang, "rec_engage"))

        # 6. Allied Synergy
        synergy_hits = [
            a for a in ally_set
            if a in prof.synergies or cid in get_champion_profile(a).synergies
        ]
        if synergy_hits:
            score += min(10.0, 5.0 * len(synergy_hits))
            badges.append(tr(lang, "badge_SYNERGY"))
            names = ", ".join(ddragon.get_champion_name(a) for a in synergy_hits[:2])
            reasons.append(tr_coach(lang, "rec_synergy", names=names))

        # Knockup synergy check for Yasuo / Samira
        if ("Yasuo" in ally_set or "Samira" in ally_set) and "knockup" in prof.tags:
            score += 4.5
            if tr(lang, "badge_SYNERGY") not in badges:
                badges.append(tr(lang, "badge_KNOCKUP"))
            reasons.append(tr_coach(lang, "rec_knockup"))

        # 7. Comfort / Preferred Champion Pool
        if cid in preferred_set:
            score += 5.5
            badges.append(tr(lang, "badge_COMFORT"))

        # 8. Live Auto-Updated Meta Patch & Challenger Telemetry
        if meta_sync is not None:
            meta_delta, patch_entry = meta_sync.get_meta_score_adjustment(cid)
            score += meta_delta
            if patch_entry:
                dir_lbl = tr(lang, f"dir_{patch_entry.direction}")
                badges.insert(0, f"{dir_lbl} {patch_entry.patch_label}")
                if patch_entry.context:
                    short_ctx = patch_entry.context
                    if len(short_ctx) > 135:
                        short_ctx = short_ctx[:132].rsplit(" ", 1)[0] + "..."
                    reasons.append(
                        tr_coach(lang, "rec_patch_ctx", patch=patch_entry.patch_label, dir=dir_lbl, ctx=short_ctx)
                    )

        if not reasons:
            if meta_sync is not None:
                reasons.append(meta_sync.get_why_meta(cid, lang=lang).splitlines()[-1])
            else:
                reasons.append(
                    tr_coach(lang, "rec_consistent_tier", tier=prof.tier, role=role.title(), ver=ddragon.version)
                )

        score = max(40.0, min(99.0, round(score, 1)))
        recs.append(
            PickRecommendation(
                champ_id=cid,
                champ_name=ddragon.get_champion_name(cid),
                score=score,
                grade=_tier_grade(score),
                tier=prof.tier,
                difficulty=prof.difficulty,
                damage_type=prof.damage,
                badges=badges[:4],
                reasons=reasons[:3],
                warnings=warnings[:2],
            )
        )

    recs.sort(key=lambda r: r.score, reverse=True)
    return recs[:limit]


def _select_mr_defense_item(prof, role: str) -> int:
    if prof.damage == "TANK":
        return 2504
    if prof.damage == "SUPPORT":
        return 3190 if prof.archetype == "engage_support" else 3222
    if prof.damage == "AP":
        return 3102
    return 3091 if role == "ADC" else 3156


def _select_armor_defense_item(prof, role: str) -> int:
    if prof.damage == "TANK":
        return 3110 if (role == "SUPPORT" or prof.archetype == "engage_support") else 3143
    if prof.damage == "SUPPORT":
        return 3109 if prof.archetype == "engage_support" else 3190
    if prof.damage == "AP":
        return 3157
    return 3026


def build_adaptive_guide(
    ddragon: DataDragonService,
    champ_id: str,
    role: str,
    allies: Sequence[str],
    enemies: Sequence[str],
    live_game: Optional[LiveGameState] = None,
) -> AdaptiveBuildGuide:
    """Create a Patch 16.22.1 build + runes + dynamic situational enemy alerts."""
    lang = getattr(ddragon, "locale", "en_US")
    tpl: BuildTemplate = get_build_template(champ_id, role=role)
    prof: ChampionProfile = get_champion_profile(champ_id)
    enemy_set = {e for e in enemies if e}
    enemy_comp = _analyze_comp(list(enemy_set))

    # Smart Boot Selection
    recommended_boot = tpl.boots[0]
    boot_reason = tr_coach(lang, "boot_default", item=ddragon.get_item_name(recommended_boot))

    if prof.damage not in ("SUPPORT",) and role != "ADC":
        if enemy_comp["ad"] >= 3.5 and 3047 in tpl.boots:
            recommended_boot = 3047
            boot_reason = tr_coach(lang, "boot_heavy_ad", item=ddragon.get_item_name(3047))
        elif (enemy_comp["ap"] >= 2.5 or len(enemy_set & HARD_CC_PICK_THREATS) >= 2) and 3111 in tpl.boots:
            recommended_boot = 3111
            boot_reason = tr_coach(lang, "boot_heavy_ap_cc", item=ddragon.get_item_name(3111))

    # Dynamic Threat Alerts & Real Build-Path Adaptation
    alerts: List[ThreatAlert] = []
    core_items = list(tpl.core)
    situational_items = list(tpl.situational)
    adaptive_item_ids: List[int] = []
    urgent_components: List[Tuple[int, int, str]] = []  # (component_id, upgraded_id, reason)
    is_enchanter = prof.damage == "SUPPORT" and prof.archetype != "engage_support"

    def _should_inject(item_id: int) -> bool:
        return (item_id in tpl.core) if is_enchanter else True

    healers_found = sorted(enemy_set & HEAVY_HEALERS)
    shielders_found = sorted(enemy_set & HEAVY_SHIELDERS)
    armor_tanks_found = sorted(enemy_set & TANK_ARMOR_STACKERS)
    cc_threats = sorted(enemy_set & HARD_CC_PICK_THREATS)

    # Tank Bami swap: Hollow Radiance (6664) <-> Sunfire Aegis (3068) vs heavy AD
    if core_items[0] == 6664 and enemy_comp["ad"] >= 3.5 and enemy_comp["ap"] < 1.5:
        core_items[0] = 3068
        adaptive_item_ids.append(3068)

    if len(healers_found) >= 2 or (len(healers_found) == 1 and healers_found[0] in ("Soraka", "DrMundo", "Aatrox", "Vladimir", "Briar")):
        names = ", ".join(ddragon.get_champion_name(x) for x in healers_found[:3])
        if prof.damage in ("AD", "HYBRID") and role in ("ADC",):
            gw_item = 3033  # Mortal Reminder
            gw_comp = 3123  # Executioner's Calling
            gw_tip = tr_coach(lang, "gw_adc_tip")
        elif prof.damage == "AD":
            gw_item = 6609  # Chempunk Chainsword
            gw_comp = 3123
            gw_tip = tr_coach(lang, "gw_ad_tip")
        elif prof.damage == "AP" or is_enchanter:
            gw_item = 3165  # Morellonomicon
            gw_comp = 3916  # Oblivion Orb
            gw_tip = tr_coach(lang, "gw_ap_tip")
        else:
            gw_item = 3075  # Thornmail
            gw_comp = 3076  # Bramble Vest
            gw_tip = tr_coach(lang, "gw_tank_tip")

        if _should_inject(gw_item):
            if gw_item == 3033:
                if 3036 in core_items:
                    core_items[core_items.index(3036)] = 3033
                elif 3033 not in core_items:
                    core_items[2] = 3033
            elif gw_item == 3075 and len(core_items) >= 3 and gw_item not in core_items and role in ("TOP", "JUNGLE", "SUPPORT"):
                core_items[2] = gw_item
            adaptive_item_ids.extend([gw_item, gw_comp])
            situational_items = [gw_item] + [x for x in situational_items if x != gw_item]
            urgent_components.append((gw_comp, gw_item, tr_coach(lang, "gw_urgent_reason", names=names)))
            alerts.append(ThreatAlert("HIGH", tr_coach(lang, "antiheal_title", names=names), gw_tip, gw_item))

    if len(shielders_found) >= 2 and prof.damage == "AD" and prof.archetype in ("ad_assassin", "bruiser_fighter", "caster_adc"):
        names = ", ".join(ddragon.get_champion_name(x) for x in shielders_found[:3])
        adaptive_item_ids.append(6695)
        if prof.archetype == "ad_assassin" and 6695 not in core_items:
            core_items[2] = 6695
        situational_items = [6695] + [x for x in situational_items if x != 6695]
        alerts.append(
            ThreatAlert(
                "MED",
                tr_coach(lang, "shields_title", names=names),
                tr_coach(lang, "shields_action"),
                6695,
            )
        )

    if len(armor_tanks_found) >= 2 or enemy_comp["tanks"] >= 2:
        names = ", ".join(ddragon.get_champion_name(x) for x in armor_tanks_found[:3]) or "Frontline"
        if prof.damage == "AP":
            pen_item = 3135 if prof.archetype in ("burst_mage", "ap_assassin") else 8010
            if pen_item not in core_items and 3137 not in core_items:
                if core_items[2] != 3089:
                    core_items[2] = pen_item
                situational_items = [pen_item] + [x for x in situational_items if x != pen_item]
            adaptive_item_ids.append(pen_item)
            alerts.append(
                ThreatAlert(
                    "MED",
                    tr_coach(lang, "tanks_title", names=names),
                    tr_coach(lang, "pen_ap_action", item=ddragon.get_item_name(pen_item)),
                    pen_item,
                )
            )
        elif prof.damage in ("AD", "HYBRID"):
            pen_item = (3033 if 3033 in core_items else 3036) if role == "ADC" else 3071
            if pen_item not in core_items and 6694 not in core_items:
                core_items[2] = pen_item
            adaptive_item_ids.append(pen_item)
            situational_items = [pen_item] + [x for x in situational_items if x != pen_item]
            alerts.append(
                ThreatAlert(
                    "MED",
                    tr_coach(lang, "pen_ad_title", names=names),
                    tr_coach(lang, "pen_ad_action", item=ddragon.get_item_name(pen_item)),
                    pen_item,
                )
            )

    if enemy_comp["ap"] >= 3.0:
        mr_item = _select_mr_defense_item(prof, role)
        if _should_inject(mr_item):
            if (prof.damage == "TANK" or (prof.damage in ("AD", "HYBRID") and role != "ADC")) and mr_item not in core_items:
                core_items[2] = mr_item
            adaptive_item_ids.append(mr_item)
            situational_items = [mr_item] + [x for x in situational_items if x != mr_item]
            alerts.append(
                ThreatAlert(
                    "HIGH",
                    tr_coach(lang, "heavy_ap_title"),
                    tr_coach(lang, "heavy_ap_action", item=ddragon.get_item_name(mr_item)),
                    mr_item,
                )
            )

    if "Malzahar" in cc_threats or "Skarner" in cc_threats or "Warwick" in cc_threats:
        if role == "ADC" and _should_inject(3139):
            adaptive_item_ids.extend([3139, 3140])
            situational_items = [3139] + [x for x in situational_items if x != 3139]
            urgent_components.append((3140, 3139, tr_coach(lang, "qss_urgent_reason")))
            alerts.append(
                ThreatAlert(
                    "HIGH",
                    tr_coach(lang, "suppression_title"),
                    tr_coach(lang, "qss_action"),
                    3139,
                )
            )
        elif prof.damage == "SUPPORT" and _should_inject(3222):
            adaptive_item_ids.append(3222)
            situational_items = [3222] + [x for x in situational_items if x != 3222]
            alerts.append(
                ThreatAlert(
                    "HIGH",
                    tr_coach(lang, "cleanse_title"),
                    tr_coach(lang, "mikael_action"),
                    3222,
                )
            )

    # Live Game Fed Enemy Detection (also adjusts situational priority!)
    owned_ids: List[int] = []
    if live_game and live_game.active:
        owned_ids = list(live_game.my_items)
        for ep in live_game.enemies:
            if ep.kills >= 4 and ep.kills >= ep.deaths + 2:
                ecid = ddragon.resolve_champion_id(ep.raw_champion_name or ep.champion_name) or ep.champion_name
                eprof = get_champion_profile(ecid)
                edisp = ddragon.get_champion_name(ecid)
                if eprof.damage == "AP":
                    fed_mr = _select_mr_defense_item(prof, role)
                    if _should_inject(fed_mr):
                        adaptive_item_ids.append(fed_mr)
                        situational_items = [fed_mr] + [x for x in situational_items if x != fed_mr]
                        alerts.insert(
                            0,
                            ThreatAlert(
                                "HIGH",
                                tr_coach(lang, "fed_threat_title", name=edisp, k=ep.kills, d=ep.deaths, a=ep.assists),
                                tr_coach(lang, "fed_ap_action", item=ddragon.get_item_name(fed_mr)),
                                fed_mr,
                            ),
                        )
                    else:
                        alerts.insert(
                            0,
                            ThreatAlert(
                                "HIGH",
                                tr_coach(lang, "fed_threat_title", name=edisp, k=ep.kills, d=ep.deaths, a=ep.assists),
                                tr_coach(lang, "threat_peel_only"),
                                None,
                            ),
                        )
                elif eprof.damage == "AD":
                    fed_ad = _select_armor_defense_item(prof, role)
                    if _should_inject(fed_ad):
                        adaptive_item_ids.append(fed_ad)
                        situational_items = [fed_ad] + [x for x in situational_items if x != fed_ad]
                        alerts.insert(
                            0,
                            ThreatAlert(
                                "HIGH",
                                tr_coach(lang, "fed_threat_title", name=edisp, k=ep.kills, d=ep.deaths, a=ep.assists),
                                tr_coach(lang, "fed_ad_action", item=ddragon.get_item_name(fed_ad)),
                                fed_ad,
                            ),
                        )
                    else:
                        alerts.insert(
                            0,
                            ThreatAlert(
                                "HIGH",
                                tr_coach(lang, "fed_threat_title", name=edisp, k=ep.kills, d=ep.deaths, a=ep.assists),
                                tr_coach(lang, "threat_peel_only"),
                                None,
                            ),
                        )

    # Deduplicate core & situational cleanly
    core_items = list(dict.fromkeys(core_items))
    situational_items = [x for x in dict.fromkeys(situational_items) if x not in core_items]

    # Detect if player already owns ANY finished boots (Tier 2 or Tier 3)
    explicit_boots = {
        3005, 3006, 3008, 3009, 3010, 3013, 3020, 3047, 3111, 3117, 3158, 3168,
        3170, 3171, 3172, 3173, 3174, 3175, 3176,
        223005, 223006, 223008, 223009, 223020, 223047, 223111, 223158,
        773006, 773009, 773020, 773047, 773111, 773117, 773158,
    }
    owned_set = set(owned_ids)
    owned_finished_boot: Optional[int] = None
    for oid in owned_ids:
        info = ddragon.items_by_id.get(str(oid), {})
        if oid in explicit_boots or (
            oid not in (1001, 2422, 771001)
            and "Boots" in info.get("tags", [])
            and int(info.get("gold", {}).get("total", 0) or 0) >= 500
        ):
            owned_finished_boot = oid
            break

    if owned_finished_boot is not None:
        recommended_boot = owned_finished_boot
        boot_reason = tr_coach(lang, "boot_already_owned", item=ddragon.get_item_name(owned_finished_boot))

    # Build real adapted planned_order: [Core #1, Boots, Urgent 800g/1300g Counter Components, Core #2, Core #3, Situational]
    planned_steps: List[Tuple[int, str]] = [(core_items[0], tr_coach(lang, "step_core1"))]
    if owned_finished_boot is None:
        planned_steps.append((recommended_boot, tr_coach(lang, "step_boots")))
    for comp_id, upg_id, comp_reason in urgent_components:
        if comp_id != 3140:  # Anti-heal 800g right after Core #1 + Boots
            if comp_id not in owned_set and upg_id not in owned_set:
                planned_steps.append((comp_id, comp_reason))
    if len(core_items) > 1:
        tag = tr_coach(lang, "step_adapt_core2" if core_items[1] in adaptive_item_ids else "step_core2")
        planned_steps.append((core_items[1], tag))
    for comp_id, upg_id, comp_reason in urgent_components:
        if comp_id == 3140:  # QSS after Core #2
            if comp_id not in owned_set and upg_id not in owned_set:
                planned_steps.append((comp_id, comp_reason))
    if len(core_items) > 2:
        tag = tr_coach(lang, "step_adapt_core3" if core_items[2] in adaptive_item_ids else "step_core3")
        planned_steps.append((core_items[2], tag))
    for sid in situational_items:
        tag = tr_coach(lang, "step_adapt_situational" if sid in adaptive_item_ids else "step_situational")
        planned_steps.append((sid, tag))

    next_buy_id: Optional[int] = None
    next_buy_reason = ""
    for pid, reason in planned_steps:
        if pid not in owned_set:
            next_buy_id = pid
            next_buy_reason = reason
            break

    gold_needed = 0
    if next_buy_id and live_game and live_game.active:
        cost = ddragon.get_item_gold(next_buy_id)
        gold_needed = max(0, cost - int(live_game.my_gold))

    loc_arch = get_localized_archetype_texts(lang, prof.archetype)
    rune_note = loc_arch[0] if loc_arch is not None else tpl.runes.note

    return AdaptiveBuildGuide(
        champ_id=champ_id,
        champ_name=ddragon.get_champion_name(champ_id),
        role=role,
        starter=list(tpl.starter),
        recommended_boot=recommended_boot,
        boot_reason=boot_reason,
        all_boot_options=list(dict.fromkeys([recommended_boot, *tpl.boots])),
        core_items=core_items,
        situational_items=situational_items,
        summoners=list(tpl.summoners),
        skill_max=tpl.skill_max,
        primary_tree=tpl.runes.primary_tree,
        secondary_tree=tpl.runes.secondary_tree,
        perks=list(tpl.runes.perks),
        rune_note=rune_note,
        alerts=alerts[:5],
        owned_item_ids=owned_ids,
        adaptive_item_ids=list(dict.fromkeys(adaptive_item_ids)),
        next_buy_id=next_buy_id,
        next_buy_gold_needed=gold_needed,
        next_buy_reason=next_buy_reason,
    )


def analyze_draft_health(
    allies: Sequence[str],
    enemies: Sequence[str],
    lang: str = "en_US",
) -> DraftHealthReport:
    """Evaluate team damage balance, frontline/engage/peel/waveclear, and scaling curve."""
    ally_list = [a for a in allies if a]
    enemy_list = [e for e in enemies if e]
    comp = _analyze_comp(ally_list)

    ad_c = comp["ad"]
    ap_c = comp["ap"]
    has_frontline = comp["frontline"] >= 1 or comp["tanks"] >= 1
    has_engage = comp["engage"] >= 1
    has_peel = comp["peel"] >= 1
    has_waveclear = any("waveclear" in get_champion_profile(a).tags for a in ally_list)

    early_score = sum(
        1 for a in ally_list
        if any(t in get_champion_profile(a).tags for t in ("early_lane", "early_gank", "assassin"))
    )
    scale_score = sum(
        1 for a in ally_list
        if any(t in get_champion_profile(a).tags for t in ("scaler", "hypercarry"))
    )
    if scale_score > early_score + 1:
        scaling_label = tr_coach(lang, "scale_late")
    elif early_score > scale_score + 1:
        scaling_label = tr_coach(lang, "scale_early")
    else:
        scaling_label = tr_coach(lang, "scale_mid")

    warnings: List[str] = []
    if len(ally_list) >= 3:
        if ap_c < 0.8:
            warnings.append(tr_coach(lang, "warn_all_ad"))
        elif ad_c < 0.8:
            warnings.append(tr_coach(lang, "warn_all_ap"))
        if not has_frontline:
            warnings.append(tr_coach(lang, "warn_no_frontline"))
        if not has_engage:
            warnings.append(tr_coach(lang, "warn_no_engage"))

    enemy_comp = _analyze_comp(enemy_list)
    if enemy_comp["tanks"] >= 2 and not any("anti_tank" in get_champion_profile(a).tags for a in ally_list):
        warnings.append(tr_coach(lang, "warn_double_tank"))

    split_txt = tr_coach(lang, "split_fmt", ad=f"{ad_c:.0f}", ap=f"{ap_c:.0f}", tank=comp["tanks"])
    summary = warnings[0] if warnings else f"{split_txt} • {scaling_label}"

    return DraftHealthReport(
        damage_split=split_txt,
        ad_count=ad_c,
        ap_count=ap_c,
        has_frontline=has_frontline,
        has_engage=has_engage,
        has_peel=has_peel,
        has_waveclear=has_waveclear,
        scaling_label=scaling_label,
        warnings=warnings[:3],
        summary=summary,
    )


def compute_live_callouts(
    ddragon: DataDragonService,
    role: str,
    live_game: Optional[LiveGameState],
    next_buy_id: Optional[int] = None,
) -> Dict[str, str]:
    """Compute real-time MMR-climbing HUD callouts from Live Client Data API (<0.2ms)."""
    lang = getattr(ddragon, "locale", "en_US")
    if not live_game or not live_game.active:
        return {
            "ally_carry": "",
            "enemy_threat": "",
            "recall": "",
            "objective_window": tr_coach(lang, "obj_default"),
            "death_discipline": "",
        }

    mins = live_game.game_time / 60.0 if live_game.game_time > 0 else 0.0

    # 1. Strongest Ally Carry to Shadow
    ally_carry = ""
    others = [p for p in live_game.allies if ddragon.resolve_champion_id(p.raw_champion_name or p.champion_name) != ddragon.resolve_champion_id(live_game.my_champion)]
    if others:
        best_ally = max(others, key=lambda p: (p.kills * 2 + p.assists + p.creep_score * 0.05 - p.deaths * 1.5))
        if best_ally.kills >= 3:
            cname = ddragon.get_champion_name(ddragon.resolve_champion_id(best_ally.raw_champion_name or best_ally.champion_name) or best_ally.champion_name)
            ally_carry = tr_coach(
                lang, "win_con_ally",
                name=cname, k=best_ally.kills, d=best_ally.deaths, a=best_ally.assists, lv=best_ally.level,
            )

    # 2. Biggest Enemy Threat
    enemy_threat = ""
    if live_game.enemies:
        top_enemy = max(live_game.enemies, key=lambda p: (p.kills * 2 + p.level + p.creep_score * 0.05 - p.deaths))
        if top_enemy.kills >= 3:
            ename = ddragon.get_champion_name(ddragon.resolve_champion_id(top_enemy.raw_champion_name or top_enemy.champion_name) or top_enemy.champion_name)
            enemy_threat = tr_coach(
                lang, "main_threat",
                name=ename, k=top_enemy.kills, d=top_enemy.deaths, a=top_enemy.assists, lv=top_enemy.level,
            )

    # 3. Recall / Tempo Gold Alert (bucketed to 50g steps so text never jitters on passive gold)
    recall = ""
    display_gold = (int(live_game.my_gold) // 50) * 50
    if next_buy_id:
        nb_cost = ddragon.get_item_gold(next_buy_id)
        nb_name = ddragon.get_item_name(next_buy_id)
        if live_game.my_gold >= nb_cost and nb_cost > 0:
            recall = tr_coach(lang, "recall_buy_now", gold=display_gold, item=nb_name)
        elif live_game.my_gold >= 1350 and mins >= 3.0:
            recall = tr_coach(lang, "recall_tempo", gold=display_gold)
    elif live_game.my_gold >= 1350 and mins >= 3.0:
        recall = tr_coach(lang, "recall_tempo", gold=display_gold)

    # 4. Man-Advantage & Exact Live Objective Window (bucketed to 10s steps for readability)
    def _bsec(raw_s: float) -> int:
        return max(5, int((max(0.0, raw_s) + 5) // 10) * 10)

    dead_enemies = sum(1 for p in live_game.enemies if p.is_dead)
    dead_allies = sum(1 for p in live_game.allies if p.is_dead)
    next_drake = (live_game.last_dragon_kill_time + 300.0) if live_game.last_dragon_kill_time > 0 else 300.0
    next_baron = (live_game.last_baron_kill_time + 360.0) if live_game.last_baron_kill_time > 0 else 1200.0

    if dead_enemies >= 2 and dead_enemies > dead_allies:
        obj_msg = tr_coach(lang, "numbers_adv", n=dead_enemies)
    elif live_game.dragons_ally == 3:
        obj_msg = tr_coach(lang, "soul_point")
    elif live_game.dragons_enemy == 3:
        obj_msg = tr_coach(lang, "deny_soul")
    elif 5.0 < (next_drake - live_game.game_time) <= 60.0:
        obj_msg = tr_coach(lang, "clock_drake", sec=_bsec(next_drake - live_game.game_time))
    elif 5.0 < (next_baron - live_game.game_time) <= 60.0 and mins >= 18.0:
        obj_msg = tr_coach(lang, "clock_baron", sec=_bsec(next_baron - live_game.game_time))
    elif mins < 5.0:
        obj_msg = tr_coach(lang, "clock_drake", sec=_bsec(300 - live_game.game_time))
    elif mins < 8.0:
        obj_msg = tr_coach(lang, "clock_grubs", sec=_bsec(480 - live_game.game_time))
    elif mins < 14.0:
        obj_msg = tr_coach(lang, "clock_plates")
    elif mins < 15.0:
        obj_msg = tr_coach(lang, "clock_herald", sec=_bsec(900 - live_game.game_time))
    elif mins < 20.0:
        obj_msg = tr_coach(lang, "clock_baron", sec=_bsec(1200 - live_game.game_time))
    else:
        obj_msg = tr_coach(lang, "clock_late", a=live_game.dragons_ally, e=live_game.dragons_enemy)

    # 5. Death Discipline
    death_msg = ""
    if mins >= 4.0:
        if live_game.my_deaths == 0:
            death_msg = tr_coach(lang, "disc_zero")
        elif live_game.my_deaths >= max(3, int(mins // 4) + 1):
            death_msg = tr_coach(lang, "disc_bleed", d=live_game.my_deaths)
        else:
            death_msg = tr_coach(lang, "disc_ok", d=live_game.my_deaths)

    return {
        "ally_carry": ally_carry,
        "enemy_threat": enemy_threat,
        "recall": recall,
        "objective_window": obj_msg,
        "death_discipline": death_msg,
    }


ULT_GANK_JUNGLERS = {
    "Nocturne", "Fiddlesticks", "Evelynn", "Karthus", "Diana", "Hecarim",
    "Rengar", "Vi", "Briar", "Skarner", "Amumu", "Malphite", "Shyvana",
}


def compute_jungle_radar(
    ddragon: DataDragonService,
    role: str,
    live_game: Optional[LiveGameState],
    start_side: str = "AUTO",
) -> Optional[JungleRadarReport]:
    """Legal zero-memory-read predictive jungle tempo & gank window tracker."""
    if not live_game or not live_game.active:
        return None
    lang = getattr(ddragon, "locale", "en_US")
    t = live_game.game_time
    side = (start_side or "AUTO").upper()
    role_u = (role or "MID").upper()

    # Locate enemy jungler cleanly by role -> Smite -> champion profile
    jg = next((p for p in live_game.enemies if p.position == "JUNGLE"), None)
    if jg is None:
        smite_words = ("smite", "golpear", "aplastar", "スマイト")
        jg = next(
            (
                p for p in live_game.enemies
                if any(w in p.spell1.lower() or w in p.spell2.lower() for w in smite_words)
            ),
            None,
        )
    if jg is None:
        jg = next(
            (
                p for p in live_game.enemies
                if "JUNGLE" in get_champion_profile(
                    ddragon.resolve_champion_id(p.raw_champion_name or p.champion_name) or ""
                ).roles
            ),
            None,
        )
    if jg is None:
        return None

    jcid = ddragon.resolve_champion_id(jg.raw_champion_name or jg.champion_name) or jg.champion_name
    jname = ddragon.get_champion_name(jcid)
    jprof = get_champion_profile(jcid)
    camps = max(0, int(jg.creep_score // 4))

    def _b5(s: float) -> int:
        return max(5, int((s + 4) // 5) * 5)

    # Prediction path note based on 1-click leash/start side toggle
    if side == "BOT":
        clear_pred = tr_coach(lang, "jg_bot_clear_pred")
        clear1_target = "Top / Mid"
        clear2_target = "Bot / Drake"
        is_my_lane_clear1 = role_u in ("TOP", "MID")
        is_my_lane_clear2 = role_u in ("ADC", "SUPPORT")
    elif side == "TOP":
        clear_pred = tr_coach(lang, "jg_top_clear_pred")
        clear1_target = "Bot / Mid"
        clear2_target = "Top / Grubs"
        is_my_lane_clear1 = role_u in ("ADC", "SUPPORT", "MID")
        is_my_lane_clear2 = role_u in ("TOP", "MID")
    else:
        clear_pred = tr_coach(lang, "jg_auto_pred", camps=camps)
        clear1_target = "Top / Mid / Bot"
        clear2_target = "Drake / Bot / Top"
        is_my_lane_clear1 = True
        is_my_lane_clear2 = True

    # Event activity age from ChampionKill / Objectives
    last_ev = live_game.player_last_event_time.get(jg.summoner_name, 0.0)
    ev_age = (t - last_ev) if (last_ev > 0 and t >= last_ev) else 999.0
    extra_notes: List[str] = [clear_pred]
    if 3.0 <= ev_age <= 45.0:
        extra_notes.insert(0, tr_coach(lang, "jg_recent_event", sec=_b5(ev_age)))

    # 1. Dead Jungler -> Safe Window
    if jg.is_dead and jg.respawn_timer > 3.0:
        return JungleRadarReport(
            jungler_id=jcid,
            jungler_name=jname,
            risk_level="LOW",
            risk_label=tr_coach(lang, "jg_risk_low"),
            headline=tr_coach(lang, "jg_dead", jg=jname, sec=_b5(jg.respawn_timer)),
            prediction=" ".join(extra_notes),
        )

    # 2. First Clear Window (Early 3-camp vs Full-clear Lv4 Scuttle)
    if t <= 245.0:
        gank_time = 175 if jprof.early_ganker else 205  # ~2:55 or ~3:25
        win_start = 150.0 if jprof.early_ganker else 185.0
        mm, ss = divmod(gank_time, 60)
        if t < win_start - 25.0:
            return JungleRadarReport(
                jungler_id=jcid, jungler_name=jname,
                risk_level="LOW", risk_label=tr_coach(lang, "jg_risk_low"),
                headline=tr_coach(lang, "jg_early_gank" if jprof.early_ganker else "jg_full_clear", jg=jname, mm=mm, ss=ss, target=clear1_target),
                prediction=" ".join(extra_notes),
            )
        if is_my_lane_clear1:
            return JungleRadarReport(
                jungler_id=jcid, jungler_name=jname,
                risk_level="HIGH", risk_label=tr_coach(lang, "jg_risk_high"),
                headline=tr_coach(lang, "jg_early_gank" if jprof.early_ganker else "jg_full_clear", jg=jname, mm=mm, ss=ss, target=clear1_target),
                prediction=" ".join(extra_notes),
            )
        return JungleRadarReport(
            jungler_id=jcid, jungler_name=jname,
            risk_level="LOW", risk_label=tr_coach(lang, "jg_risk_low"),
            headline=tr_coach(lang, "jg_opposite_safe", jg=jname),
            prediction=" ".join(extra_notes),
        )

    # 3. Second Clear Respawn Cycle (~4:10 to ~5:30)
    if 245.0 < t <= 340.0:
        if is_my_lane_clear2:
            return JungleRadarReport(
                jungler_id=jcid, jungler_name=jname,
                risk_level="HIGH", risk_label=tr_coach(lang, "jg_risk_high"),
                headline=tr_coach(lang, "jg_respawn_cycle", jg=jname, target=clear2_target),
                prediction=" ".join(extra_notes),
            )
        return JungleRadarReport(
            jungler_id=jcid, jungler_name=jname,
            risk_level="LOW", risk_label=tr_coach(lang, "jg_risk_low"),
            headline=tr_coach(lang, "jg_opposite_safe", jg=jname),
            prediction=" ".join(extra_notes),
        )

    # 4. Mid-game Level 6 Ultimate Threat or Recent Fight Reset
    if jcid in ULT_GANK_JUNGLERS and jg.level >= 6 and t <= 900.0:
        lvl_risk = "HIGH" if ev_age > 35.0 else "MED"
        return JungleRadarReport(
            jungler_id=jcid, jungler_name=jname,
            risk_level=lvl_risk,
            risk_label=tr_coach(lang, "jg_risk_high" if lvl_risk == "HIGH" else "jg_risk_med"),
            headline=tr_coach(lang, "jg_lv6_threat", jg=jname, lv=jg.level),
            prediction=" ".join(extra_notes),
        )

    med_or_low = "MED" if ev_age > 40.0 else "LOW"
    return JungleRadarReport(
        jungler_id=jcid, jungler_name=jname,
        risk_level=med_or_low,
        risk_label=tr_coach(lang, "jg_risk_med" if med_or_low == "MED" else "jg_risk_low"),
        headline=tr_coach(lang, "jg_recent_event", sec=_b5(ev_age)) if ev_age <= 60.0 else clear_pred,
        prediction=" ".join(extra_notes),
    )


def compute_upcoming_hints(
    ddragon: DataDragonService,
    role: str,
    live_game: Optional[LiveGameState],
    jg_start_side: str = "AUTO",
) -> List[str]:
    """Predict what is about to happen in the next 15-60 seconds (<0.2ms, calm bucketed timers)."""
    if not live_game or not live_game.active:
        return []
    lang = getattr(ddragon, "locale", "en_US")
    t = live_game.game_time
    hints: List[str] = []

    def _b5(s: float) -> int:
        return max(5, int((s + 4) // 5) * 5)

    # 1. Dead Enemy Respawn / Homeguard Ambush Alert (5s..20s before respawn)
    soon_respawns = [
        p for p in live_game.enemies
        if p.is_dead and 4.0 <= p.respawn_timer <= 20.0
    ]
    if soon_respawns:
        soon_respawns.sort(key=lambda p: p.respawn_timer)
        en = soon_respawns[0]
        ecid = ddragon.resolve_champion_id(en.raw_champion_name or en.champion_name) or en.champion_name
        hints.append(tr_coach(lang, "up_respawn_ambush", name=ddragon.get_champion_name(ecid), sec=_b5(en.respawn_timer)))

    # 2. Exact Dragon / Baron Respawn 55s Prep Window (from live event timestamps)
    next_drake = (live_game.last_dragon_kill_time + 300.0) if live_game.last_dragon_kill_time > 0 else 300.0
    drake_in = next_drake - t
    if 5.0 <= drake_in <= 55.0:
        hints.append(tr_coach(lang, "up_drake_respawn", sec=_b5(drake_in)))

    next_baron = (live_game.last_baron_kill_time + 360.0) if live_game.last_baron_kill_time > 0 else 1200.0
    baron_in = next_baron - t
    if t >= 1080.0 and 5.0 <= baron_in <= 60.0:
        hints.append(tr_coach(lang, "up_baron_respawn", sec=_b5(baron_in)))

    # 3. Turret Plates Falling Countdown (13:15 - 14:00)
    if 795.0 <= t < 840.0:
        hints.append(tr_coach(lang, "up_plates_fall", sec=_b5(840.0 - t)))

    # 4. Predictive Jungle Radar (Replaces generic 2:35-3:45 with role/start-side aware alerts!)
    radar = compute_jungle_radar(ddragon, role, live_game, start_side=jg_start_side)
    if radar and radar.risk_level == "HIGH":
        hints.append(radar.headline)

    # 5. Lane Opponent Level 5 -> 6 Ultimate Spike
    opp = next((p for p in live_game.enemies if p.position == role), None)
    if opp and opp.level == 5 and live_game.my_level <= 6:
        ocid = ddragon.resolve_champion_id(opp.raw_champion_name or opp.champion_name) or opp.champion_name
        hints.append(tr_coach(lang, "up_lv6_spike", name=ddragon.get_champion_name(ocid)))

    # 6. Outer Turret Fallen Rotation Cue (10:00 - 20:00)
    total_turrets = live_game.ally_turrets_lost + live_game.enemy_turrets_lost
    if total_turrets >= 1 and 600.0 <= t <= 1200.0:
        hints.append(tr_coach(lang, "up_turret_rotate", n=total_turrets))

    # 7. Next Cannon Wave Predictor (waves spawn every 30s starting at 65s)
    if 95.0 <= t <= 1200.0:
        wave_idx = int((t - 65.0) // 30.0) + 1
        period = 3 if t < 900.0 else 2
        next_cannon_idx = ((wave_idx + period - 1) // period) * period
        if next_cannon_idx == 0:
            next_cannon_idx = period
        # Canonical 1st cannon is wave index 3 (at 125s = 2:05), then +90s
        if t < 900.0:
            cannon_t = 125.0 + max(0, int((t - 125.0) // 90.0) + 1) * 90.0
        else:
            cannon_t = 905.0 + max(0, int((t - 905.0) // 60.0) + 1) * 60.0
        cannon_in = cannon_t - t
        if 5.0 <= cannon_in <= 25.0:
            hints.append(tr_coach(lang, "up_cannon_wave", sec=_b5(cannon_in)))

    return hints[:4]


def compute_lane_diff_and_scanners(
    ddragon: DataDragonService,
    role: str,
    live_game: Optional[LiveGameState],
) -> Tuple[str, List[str]]:
    """Compute live lane opponent item-gold advantage + enemy key combat items & vision check."""
    if not live_game or not live_game.active:
        return "", []
    lang = getattr(ddragon, "locale", "en_US")

    # 1. Lane Item Gold Diff (bucketed to 50g so text stays calm)
    lane_diff = ""
    opp = next((p for p in live_game.enemies if p.position == role), None)
    if opp:
        my_item_gold = sum(ddragon.get_item_gold(iid) for iid in live_game.my_items)
        opp_item_gold = sum(ddragon.get_item_gold(iid) for iid in opp.item_ids)
        raw_diff = my_item_gold - opp_item_gold
        diff_bucket = int(round(raw_diff / 50.0) * 50)
        ocid = ddragon.resolve_champion_id(opp.raw_champion_name or opp.champion_name) or opp.champion_name
        oname = ddragon.get_champion_name(ocid)
        if diff_bucket >= 450:
            lane_diff = tr_coach(lang, "diff_ahead", gold=diff_bucket, name=oname)
        elif diff_bucket <= -450:
            lane_diff = tr_coach(lang, "diff_behind", gold=abs(diff_bucket), name=oname)
        else:
            lane_diff = tr_coach(lang, "diff_even", name=oname, dg=diff_bucket)

    # 2. Enemy Key Combat Items & Vision Audit
    watches: List[str] = []
    zhonya_users, ga_users, qss_users, gw_users, shield_users = [], [], [], [], []
    ZHONYA_IDS = {3157, 2420, 2421}
    GA_IDS = {3026}
    QSS_IDS = {3139, 3140}
    GW_IDS = {3075, 3076, 3123, 3165, 3916, 3033, 6609}
    SHIELD_IDS = {3102, 3814}

    for ep in live_game.enemies:
        ecid = ddragon.resolve_champion_id(ep.raw_champion_name or ep.champion_name) or ep.champion_name
        ename = ddragon.get_champion_name(ecid)
        iset = set(ep.item_ids)
        if iset & ZHONYA_IDS:
            zhonya_users.append(ename)
        if iset & GA_IDS:
            ga_users.append(ename)
        if (iset & QSS_IDS) or ("cleanse" in ep.spell1.lower()) or ("cleanse" in ep.spell2.lower()) or ("purificar" in ep.spell1.lower()) or ("purificar" in ep.spell2.lower()):
            qss_users.append(ename)
        if iset & GW_IDS:
            gw_users.append(ename)
        if iset & SHIELD_IDS:
            shield_users.append(ename)

    if zhonya_users:
        watches.append(tr_coach(lang, "scan_zhonya", names=", ".join(zhonya_users[:3])))
    if ga_users:
        watches.append(tr_coach(lang, "scan_ga", names=", ".join(ga_users[:3])))
    if qss_users:
        watches.append(tr_coach(lang, "scan_qss", names=", ".join(qss_users[:3])))
    if gw_users:
        watches.append(tr_coach(lang, "scan_antiheal", names=", ".join(gw_users[:3])))
    if shield_users:
        watches.append(tr_coach(lang, "scan_spellshield", names=", ".join(shield_users[:3])))

    mins = live_game.game_time / 60.0 if live_game.game_time > 0 else 0.0
    if mins >= 8.0 and live_game.my_ward_score < mins * 0.45:
        watches.append(tr_coach(lang, "scan_vision_low", ws=live_game.my_ward_score, m=int(mins)))

    if not watches:
        watches.append(tr_coach(lang, "scan_clean"))

    return lane_diff, watches


def generate_coach_plan(
    ddragon: DataDragonService,
    champ_id: str,
    role: str,
    allies: Sequence[str],
    enemies: Sequence[str],
    live_game: Optional[LiveGameState] = None,
    next_buy_id: Optional[int] = None,
    jg_start_side: str = "AUTO",
) -> CoachActionPlan:
    """Generate high-MMR win condition, matchup tips, jungle tracking, and live game checklist."""
    lang = getattr(ddragon, "locale", "en_US")
    tpl = get_build_template(champ_id, role=role)
    prof = get_champion_profile(champ_id)
    ally_set = {a for a in allies if a}
    enemy_set = {e for e in enemies if e}

    ally_comp = _analyze_comp(list(ally_set | {champ_id}))

    # 1. Team Identity & Win Condition
    if ally_comp["engage"] >= 2 and ally_comp["frontline"] >= 1:
        team_id = tr_coach(lang, "team_engage")
        win_con = tr_coach(lang, "win_engage")
    elif ally_comp["poke"] >= 2:
        team_id = tr_coach(lang, "team_poke")
        win_con = tr_coach(lang, "win_poke")
    elif any("splitpush" in get_champion_profile(a).tags for a in (ally_set | {champ_id})):
        team_id = tr_coach(lang, "team_split")
        win_con = tr_coach(lang, "win_split")
    else:
        team_id = tr_coach(lang, "team_pick")
        win_con = tr_coach(lang, "win_pick")

    # 2. Matchup-specific tip vs enemy laners
    same_role_enemies = [
        e for e in enemy_set
        if role in get_champion_profile(e).roles
    ]
    matchup_target = same_role_enemies[0] if same_role_enemies else (next(iter(enemy_set), ""))
    lane_opp_name = ""
    lane_status = ""
    if matchup_target:
        t_name = ddragon.get_champion_name(matchup_target)
        lane_opp_name = t_name
        t_prof = get_champion_profile(matchup_target)
        if matchup_target in prof.counters:
            lane_status = tr_coach(lang, "lane_favored")
            matchup_tip = tr_coach(lang, "matchup_favored", name=t_name)
        elif champ_id in t_prof.counters:
            lane_status = tr_coach(lang, "lane_tough")
            matchup_tip = tr_coach(lang, "matchup_tough", name=t_name)
        elif "immobile" in t_prof.tags:
            lane_status = tr_coach(lang, "lane_immobile")
            matchup_tip = tr_coach(lang, "matchup_immobile", name=t_name)
        else:
            lane_status = tr_coach(lang, "lane_skill")
            matchup_tip = tr_coach(lang, "matchup_skill", name=t_name)
    else:
        matchup_tip = tr_coach(lang, "matchup_none")

    # 3. Enemy Jungle Tracking
    enemy_junglers = [e for e in enemy_set if "JUNGLE" in get_champion_profile(e).roles]
    if enemy_junglers:
        ej = enemy_junglers[0]
        ej_name = ddragon.get_champion_name(ej)
        ej_prof = get_champion_profile(ej)
        if ej_prof.early_ganker:
            jungle_watch = tr_coach(lang, "jungle_early", name=ej_name)
        else:
            jungle_watch = tr_coach(lang, "jungle_full", name=ej_name)
    else:
        jungle_watch = tr_coach(lang, "jungle_generic")

    # 4. Live Game Phase Checklist (Season 2026 Official Objective Timers)
    game_time = live_game.game_time if (live_game and live_game.active) else 0.0
    mins = game_time / 60.0 if game_time > 0 else 0.0
    mm, ss = int(mins), int(game_time % 60)

    if not (live_game and live_game.active) or mins < 1.5:
        phase_title = tr_coach(lang, "phase_1_title")
        tasks = [tr_coach(lang, "phase_1_t1"), tr_coach(lang, "phase_1_t2"), tr_coach(lang, "phase_1_t3")]
    elif mins < 5.0:
        phase_title = tr_coach(lang, "phase_2_title", mm=mm, ss=ss)
        tasks = [tr_coach(lang, "phase_2_t1"), tr_coach(lang, "phase_2_t2"), tr_coach(lang, "phase_2_t3")]
    elif mins < 14.0:
        phase_title = tr_coach(lang, "phase_3_title", mm=mm, ss=ss)
        tasks = [tr_coach(lang, "phase_3_t1"), tr_coach(lang, "phase_3_t2"), tr_coach(lang, "phase_3_t3")]
    elif mins < 20.0:
        phase_title = tr_coach(lang, "phase_4_title", mm=mm, ss=ss)
        tasks = [tr_coach(lang, "phase_4_t1"), tr_coach(lang, "phase_4_t2"), tr_coach(lang, "phase_4_t3")]
    else:
        phase_title = tr_coach(lang, "phase_5_title", mm=mm, ss=ss)
        tasks = [tr_coach(lang, "phase_5_t1"), tr_coach(lang, "phase_5_t2"), tr_coach(lang, "phase_5_t3")]

    pace_summary = ""
    if live_game and live_game.active and mins >= 2.0:
        cs_per_min = live_game.my_cs / mins
        target_cs = 4.0 if role == "SUPPORT" else (6.5 if role == "JUNGLE" else 8.0)
        status = tr_coach(lang, "pace_on" if cs_per_min >= target_cs - 0.8 else "pace_behind")
        pace_summary = tr_coach(
            lang,
            "pace_fmt",
            cs=live_game.my_cs,
            cspm=cs_per_min,
            target=target_cs,
            status=status,
            gold=(int(live_game.my_gold) // 50) * 50,
            k=live_game.my_kills,
            d=live_game.my_deaths,
            a=live_game.my_assists,
        )

    loc_arch = get_localized_archetype_texts(lang, prof.archetype)
    laning_plan = loc_arch[1] if loc_arch is not None else tpl.laning_plan
    mid_late_plan = loc_arch[2] if loc_arch is not None else tpl.mid_late_plan
    powerspikes = loc_arch[3] if loc_arch is not None else tpl.powerspikes

    callouts = compute_live_callouts(ddragon, role, live_game, next_buy_id=next_buy_id)
    radar = compute_jungle_radar(ddragon, role, live_game, start_side=jg_start_side)
    upcoming_hints = compute_upcoming_hints(ddragon, role, live_game, jg_start_side=jg_start_side)
    lane_diff_summary, enemy_combat_watches = compute_lane_diff_and_scanners(ddragon, role, live_game)

    return CoachActionPlan(
        win_condition=win_con,
        team_identity=team_id,
        laning_plan=laning_plan,
        matchup_tip=matchup_tip,
        jungle_watch=jungle_watch,
        mid_late_plan=mid_late_plan,
        powerspikes=powerspikes,
        current_phase_title=phase_title,
        current_phase_tasks=tasks,
        live_pace_summary=pace_summary,
        lane_opponent_id=matchup_target,
        lane_opponent_name=lane_opp_name,
        lane_status=lane_status,
        ally_carry_callout=callouts["ally_carry"],
        enemy_threat_callout=callouts["enemy_threat"],
        recall_callout=callouts["recall"],
        objective_window_callout=callouts["objective_window"],
        death_discipline_callout=callouts["death_discipline"],
        upcoming_hints=upcoming_hints,
        lane_diff_summary=lane_diff_summary,
        enemy_combat_watches=enemy_combat_watches,
        jungle_radar=radar,
    )
