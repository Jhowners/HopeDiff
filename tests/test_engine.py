"""Comprehensive tests validating Data Dragon IDs, all 173 champions, draft advisor, and live coach."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from ddragon_service import DataDragonService
from draft_advisor import (
    analyze_draft_health,
    build_adaptive_guide,
    compute_live_callouts,
    generate_coach_plan,
    recommend_picks,
)
from worker_service import CoachComputeWorker, ComputeRequest
from knowledge_base import (
    ARCHETYPE_TEMPLATES,
    CHAMPION_OVERRIDES,
    CHAMPION_PROFILES,
    get_build_template,
    get_champion_profile,
)
from lcu_live_service import LiveGameState, LivePlayerInfo
from meta_sync_service import MetaSyncService

VALID_SHARD_IDS = {5001, 5005, 5007, 5008, 5010, 5011, 5013}


class TestOverlayEngine(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.dd = DataDragonService()
        cls.dd.load(force_refresh=False)

    def test_all_ddragon_champions_covered(self) -> None:
        dd_champs = set(self.dd.champions_by_id.keys())
        self.assertGreaterEqual(len(dd_champs), 170)
        missing = dd_champs - set(CHAMPION_PROFILES.keys())
        self.assertEqual(missing, set(), f"Missing champions in CHAMPION_PROFILES: {missing}")

        # Also check every profile key is a real DDragon champion
        extra = set(CHAMPION_PROFILES.keys()) - dd_champs
        self.assertEqual(extra, set(), f"Unknown champions in CHAMPION_PROFILES: {extra}")

    def test_all_template_item_rune_summoner_ids_valid(self) -> None:
        all_templates = list(ARCHETYPE_TEMPLATES.items()) + [
            (f"override:{k}", v) for k, v in CHAMPION_OVERRIDES.items()
        ]
        for label, tpl in all_templates:
            for iid in (*tpl.starter, *tpl.boots, *tpl.core, *tpl.situational):
                self.assertIn(
                    str(iid),
                    self.dd.items_by_id,
                    f"Invalid item ID {iid} in {label}",
                )
            for sid in tpl.summoners:
                self.assertIn(
                    int(sid),
                    self.dd.summoners_by_key,
                    f"Invalid summoner key {sid} in {label}",
                )
            self.assertIn(tpl.runes.primary_tree, self.dd.runes_by_id, f"Invalid primary tree in {label}")
            self.assertIn(tpl.runes.secondary_tree, self.dd.runes_by_id, f"Invalid secondary tree in {label}")
            for idx, pid in enumerate(tpl.runes.perks):
                if idx < 6:
                    self.assertIn(pid, self.dd.runes_by_id, f"Invalid rune ID {pid} in {label}")
                else:
                    self.assertIn(pid, VALID_SHARD_IDS, f"Invalid shard ID {pid} in {label}")

    def test_every_champion_produces_guide_and_plan(self) -> None:
        for cid in self.dd.get_all_champion_ids():
            prof = get_champion_profile(cid)
            role = prof.roles[0]
            tpl = get_build_template(cid, role=role)
            self.assertTrue(len(tpl.core) == 3)
            guide = build_adaptive_guide(self.dd, cid, role, [], [])
            self.assertEqual(guide.champ_id, cid)
            plan = generate_coach_plan(self.dd, cid, role, [], [])
            self.assertTrue(bool(plan.win_condition))

    def test_draft_recommender_ap_needed_and_counters(self) -> None:
        # Heavy AD allied draft -> should boost AP Mid picks
        recs = recommend_picks(
            self.dd,
            my_role="MID",
            allies=["Darius", "LeeSin", "Jinx", "Nautilus"],
            enemies=["Yasuo", "Irelia"],
            bans=["Ahri"],
            limit=6,
        )
        self.assertTrue(len(recs) == 6)
        self.assertNotIn("Ahri", [r.champ_id for r in recs])
        top_ids = [r.champ_id for r in recs]
        # Anti-dash AP mids like Lissandra / Vex / Malzahar / Taliyah should rank high
        self.assertTrue(
            any(c in top_ids for c in ("Vex", "Lissandra", "Malzahar", "Taliyah")),
            f"Expected anti-dash AP counter in top picks, got {top_ids}",
        )
        self.assertTrue(any("AP NEEDED" in r.badges for r in recs))

    def test_adaptive_build_alerts_and_live_game(self) -> None:
        live = LiveGameState(
            active=True,
            game_time=900.0,  # 15:00
            my_champion="Jinx",
            my_role="ADC",
            my_level=10,
            my_gold=1450.0,
            my_cs=125,
            my_kills=3,
            my_deaths=1,
            my_assists=4,
            my_items=[3032, 3006],  # Yun Tal + Berserker's already owned
            enemies=[
                LivePlayerInfo("E1", "Aatrox", "CHAOS", "TOP", 11, 6, 1, 2, 130, 10.0),
                LivePlayerInfo("E2", "Soraka", "CHAOS", "SUPPORT", 9, 0, 2, 9, 20, 30.0),
                LivePlayerInfo("E3", "Malzahar", "CHAOS", "MID", 11, 2, 2, 3, 120, 12.0),
            ],
        )
        guide = build_adaptive_guide(
            self.dd,
            champ_id="Jinx",
            role="ADC",
            allies=["Ornn", "Vi", "Orianna", "Lulu"],
            enemies=["Aatrox", "Soraka", "Malzahar", "Viego", "Lucian"],
            live_game=live,
        )
        alert_titles = " | ".join(a.title for a in guide.alerts)
        self.assertIn("Anti-Heal Required", alert_titles)
        self.assertIn("Suppression", alert_titles)
        self.assertIn("LIVE THREAT: Fed Aatrox", alert_titles)
        # Since 3032 and 3006 are owned vs Aatrox+Soraka, Executioner's Calling (3123, 800g) is queued next & Mortal Reminder (3033) in Core!
        self.assertEqual(guide.next_buy_id, 3123)
        self.assertEqual(guide.next_buy_gold_needed, 0)
        self.assertIn(3033, guide.core_items)
        self.assertIn(3139, guide.situational_items)

        plan = generate_coach_plan(
            self.dd,
            champ_id="Jinx",
            role="ADC",
            allies=["Ornn", "Vi", "Orianna", "Lulu"],
            enemies=["Aatrox", "Soraka", "Malzahar", "Viego", "Lucian"],
            live_game=live,
        )
        self.assertIn("125 CS", plan.live_pace_summary)
        self.assertIn("15:00", plan.current_phase_title)

    def test_live_meta_sync_and_why_meta(self) -> None:
        ms = MetaSyncService()
        snap = ms.sync_live_meta(self.dd, force=True)
        self.assertTrue(bool(snap.patch_label))
        self.assertGreater(len(snap.champion_changes), 5)

        heroes = ms.get_meta_tier_list(self.dd, role="ALL", only_changed=True)
        self.assertGreater(len(heroes), 5)
        for h in heroes:
            self.assertTrue(bool(h.why_meta))
            self.assertTrue(bool(h.patch_badge))

        recs = recommend_picks(
            self.dd,
            my_role="MID",
            allies=[],
            enemies=[],
            bans=[],
            meta_sync=ms,
            limit=12,
        )
        self.assertEqual(len(recs), 12)

    def test_raw_and_localized_champion_resolution(self) -> None:
        self.assertEqual(self.dd.resolve_champion_id("game_character_displayname_MonkeyKing"), "MonkeyKing")
        self.assertEqual(self.dd.resolve_champion_id("game_character_displayname_KSante"), "KSante")
        self.assertEqual(self.dd.resolve_champion_id("Character_Aatrox_Name"), "Aatrox")
        self.assertEqual(self.dd.resolve_champion_id("Character_Mordekaiser_Name"), "Mordekaiser")
        self.assertEqual(self.dd.resolve_champion_id("game_character_skin_displayname_DrMundo_1"), "DrMundo")
        self.assertEqual(self.dd.resolve_champion_id("Bardo"), "Bard")
        self.assertEqual(self.dd.resolve_champion_id("Nunu e Willump"), "Nunu")
        self.assertEqual(self.dd.resolve_champion_id("Mestre Yi"), "MasterYi")

    def test_draft_health_live_callouts_and_worker(self) -> None:
        import threading

        health = analyze_draft_health(["Darius", "LeeSin", "Zed", "Jinx"], ["Ornn", "Sejuani"])
        self.assertTrue(any("All-AD Risk" in w for w in health.warnings))

        live = LiveGameState(
            active=True,
            game_time=450.0,
            my_champion="Ahri",
            my_role="MID",
            my_gold=1650.0,
            my_cs=60,
            my_kills=1,
            my_deaths=0,
            my_assists=2,
            allies=[
                LivePlayerInfo("Me", "Ahri", "ORDER", "MID", 7, 1, 0, 2, 60, 5.0),
                LivePlayerInfo("A1", "Jinx", "ORDER", "ADC", 7, 5, 1, 2, 70, 4.0),
            ],
            enemies=[
                LivePlayerInfo("E1", "Zed", "CHAOS", "MID", 7, 4, 1, 0, 55, 4.0, is_dead=True),
                LivePlayerInfo("E2", "Vi", "CHAOS", "JUNGLE", 7, 1, 3, 1, 45, 4.0, is_dead=True),
            ],
        )
        callouts = compute_live_callouts(self.dd, "MID", live, next_buy_id=6655)
        self.assertIn("TEMPO RESET", callouts["recall"])
        self.assertIn("NUMBERS ADVANTAGE", callouts["objective_window"])
        self.assertIn("Jinx", callouts["ally_carry"])
        self.assertIn("Zed", callouts["enemy_threat"])

        plan = generate_coach_plan(self.dd, "Ahri", "MID", ["Jinx"], ["Zed", "Vi"], live_game=live)
        self.assertEqual(plan.lane_opponent_id, "Zed")
        self.assertTrue(bool(plan.lane_status))

        # Test off-UI-thread CoachComputeWorker
        done = threading.Event()
        holder = []
        ms = MetaSyncService()
        worker = CoachComputeWorker(self.dd, ms, on_result=lambda r: (holder.append(r), done.set()))
        worker.start()
        worker.submit(
            ComputeRequest(
                request_id=1,
                my_role="MID",
                my_champ="Ahri",
                allies=("Jinx",),
                enemies=("Zed", "Vi"),
                bans=(),
                preferred_champs=(),
                include_hard_champs=True,
                live_game=live,
                meta_role_filter="ALL",
                meta_changed_only=False,
                compute_picks=True,
                compute_meta=True,
                compute_guide=True,
                compute_coach=True,
            )
        )
        self.assertTrue(done.wait(timeout=5.0))
        worker.stop()
        res = holder[0]
        self.assertTrue(len(res.recs or []) > 0)
        self.assertIsNotNone(res.draft_health)
        self.assertIsNotNone(res.guide)
        self.assertIsNotNone(res.plan)
        self.assertTrue(len(res.meta_list or []) > 0)

    def test_already_owns_different_boots_skips_second_boots(self) -> None:
        # Leona builds Locket (3190) + Plated Steelcaps (3047) instead of default Boots of Swiftness (3009)
        live = LiveGameState(
            active=True,
            game_time=900.0,
            my_champion="Leona",
            my_role="SUPPORT",
            my_gold=600.0,
            my_items=[3865, 3190, 3047],
        )
        guide = build_adaptive_guide(
            self.dd,
            champ_id="Leona",
            role="SUPPORT",
            allies=[],
            enemies=["Jinx", "Thresh"],
            live_game=live,
        )
        self.assertEqual(guide.recommended_boot, 3047)
        self.assertEqual(guide.next_buy_id, 3109)  # Knight's Vow, NOT 3009 Swifties!

    def test_threat_alerts_adapt_build_path_and_next_buy(self) -> None:
        # 1. Leona vs Aatrox + Soraka -> Bramble Vest (3076) queued next & Thornmail (3075) promoted into Core!
        live = LiveGameState(
            active=True,
            game_time=800.0,
            my_champion="Leona",
            my_role="SUPPORT",
            my_gold=850.0,
            my_items=[3865, 3190, 3047],
        )
        guide = build_adaptive_guide(
            self.dd, "Leona", "SUPPORT", [], ["Aatrox", "Soraka", "Jinx", "Vi", "Ahri"], live_game=live
        )
        self.assertEqual(guide.next_buy_id, 3076)  # Bramble Vest
        self.assertIn(3075, guide.core_items)      # Thornmail promoted to Core
        self.assertIn("anti-heal", guide.next_buy_reason.lower())

        # 2. Leona vs 4 AP (Vladimir, Ahri, Brand, Diana) -> Kaenic Rookern (2504) promoted to Core!
        guide_ap = build_adaptive_guide(
            self.dd, "Leona", "SUPPORT", [], ["Vladimir", "Ahri", "Brand", "Diana", "Ezreal"], live_game=live
        )
        self.assertIn(2504, guide_ap.core_items)   # Kaenic Rookern promoted into Core!

    def test_pt_br_localization_and_ddragon(self) -> None:
        from i18n import SUPPORTED_LANGUAGES, tr, tr_coach
        from ddragon_service import DataDragonService

        self.assertEqual(SUPPORTED_LANGUAGES["pt_BR"], "Português (BR)")
        self.assertEqual(tr("pt_BR", "tab_picks"), "Melhores Picks")
        self.assertEqual(tr("es_ES", "tab_picks"), "Mejores Picks")
        self.assertEqual(tr("ja_JP", "tab_picks"), "おすすめ")
        self.assertIn("MATCHUP FAVORÁVEL", tr_coach("pt_BR", "lane_favored"))

        dd_pt = DataDragonService()
        dd_pt.load(force_refresh=False, locale="pt_BR")
        self.assertEqual(dd_pt.locale, "pt_BR")
        steelcaps_pt = dd_pt.get_item_name(3047)
        self.assertNotEqual(steelcaps_pt, "Plated Steelcaps")
        self.assertTrue(len(steelcaps_pt) > 0)

        health_pt = analyze_draft_health(["Darius", "LeeSin", "Zed", "Jinx"], ["Ornn", "Sejuani"], lang="pt_BR")
        self.assertTrue(len(health_pt.scaling_label) > 0)
        self.assertTrue(any("Risco Full AD" in w for w in health_pt.warnings))

        live = LiveGameState(
            active=True,
            game_time=800.0,
            my_champion="Leona",
            my_role="SUPPORT",
            my_gold=2300.0,
            my_cs=22,
            my_kills=1,
            my_deaths=0,
            my_assists=5,
            my_items=[3865, 3047],
        )
        callouts_pt = compute_live_callouts(dd_pt, "SUPPORT", live, next_buy_id=3190)
        self.assertIn("BASE AGORA", callouts_pt["recall"])
        self.assertIn("Medalhão", callouts_pt["recall"])
        self.assertIn("disciplina", callouts_pt["death_discipline"])

        recs_pt = recommend_picks(dd_pt, "SUPPORT", ["Darius", "LeeSin", "Zed", "Jinx"], ["Aatrox", "Soraka"], [])
        self.assertTrue(len(recs_pt) > 0)
        all_rec_txt = " ".join(" ".join(r.reasons + r.warnings + r.badges) for r in recs_pt)
        self.assertNotIn("High-MMR counter", all_rec_txt)
        self.assertNotIn("Fixes heavy-AD", all_rec_txt)

        guide_pt = build_adaptive_guide(dd_pt, "Leona", "SUPPORT", ["Jinx"], ["Aatrox", "Soraka"], live_game=live)
        self.assertEqual(guide_pt.next_buy_reason, "Pico do 1º Item Core")
        self.assertIn("comprada", guide_pt.boot_reason)
        self.assertIn("Hexflash", guide_pt.rune_note)
        self.assertTrue(any("Corta-Cura" in a.title for a in guide_pt.alerts))

        live_with_core1 = LiveGameState(
            active=True, game_time=800.0, my_champion="Leona", my_role="SUPPORT",
            my_gold=850.0, my_items=[3865, 3190, 3047],
        )
        guide_pt_gw = build_adaptive_guide(dd_pt, "Leona", "SUPPORT", ["Jinx"], ["Aatrox", "Soraka"], live_game=live_with_core1)
        self.assertIn("Corta-cura", guide_pt_gw.next_buy_reason)

        plan_pt = generate_coach_plan(dd_pt, "Leona", "SUPPORT", ["Jinx"], ["Thresh"], live_game=live)
        self.assertIn(plan_pt.lane_status, ("MATCHUP FAVORÁVEL", "LANE DIFÍCIL — JOGUE SEGURO", "PUNA SEM MOBILIDADE", "MATCHUP DE HABILIDADE"))
        self.assertTrue("Ouro:" in plan_pt.live_pace_summary and "Live Pace" not in plan_pt.live_pace_summary)
        self.assertIn("nível 2", plan_pt.laning_plan)
        self.assertNotIn("Dragão nasc", plan_pt.team_identity)  # sanity valid Portuguese team_identity
        self.assertIn("Comp", plan_pt.team_identity)

        ms = MetaSyncService()
        meta_pt = ms.get_meta_tier_list(dd_pt, role="SUPPORT", lang="pt_BR")
        self.assertTrue(len(meta_pt) > 0)
        self.assertNotIn("Valued in high-MMR", meta_pt[0].why_meta)

    def test_upcoming_hints_lane_diff_and_enemy_scanners(self) -> None:
        from draft_advisor import compute_lane_diff_and_scanners, compute_upcoming_hints

        live = LiveGameState(
            active=True,
            game_time=660.0,  # 11:00 -> 40s before drake (last_dragon_kill_time=400 + 300 = 700s)
            my_champion="Ahri",
            my_role="MID",
            my_level=9,
            my_gold=1400.0,
            my_items=[6655, 3020, 4645],
            my_ward_score=2.0,
            last_dragon_kill_time=400.0,
            enemies=[
                LivePlayerInfo(
                    "E1", "Zed", "CHAOS", "MID", 9, 2, 3, 1, 75, 4.0,
                    item_ids=[3142], is_dead=True, respawn_timer=12.0,
                ),
                LivePlayerInfo(
                    "E2", "Jinx", "CHAOS", "ADC", 9, 3, 1, 2, 95, 5.0,
                    item_ids=[3032, 3140], spell2="Cleanse",
                ),
                LivePlayerInfo(
                    "E3", "Lux", "CHAOS", "SUPPORT", 8, 1, 2, 4, 20, 12.0,
                    item_ids=[3157],
                ),
            ],
        )
        hints_en = compute_upcoming_hints(self.dd, "MID", live)
        joined = " | ".join(hints_en)
        self.assertIn("RESPAWNS IN", joined)
        self.assertIn("DRAKE IN", joined)

        diff_en, scans_en = compute_lane_diff_and_scanners(self.dd, "MID", live)
        self.assertIn("AHEAD vs Zed", diff_en)
        scans_txt = " | ".join(scans_en)
        self.assertIn("Zhonya", scans_txt)
        self.assertIn("QSS/Cleanse", scans_txt)
        self.assertIn("LOW VISION", scans_txt)

        # Verify Portuguese outputs too
        dd_pt = DataDragonService()
        dd_pt.load(force_refresh=False, locale="pt_BR")
        plan_pt = generate_coach_plan(dd_pt, "Ahri", "MID", [], ["Zed", "Jinx", "Lux"], live_game=live)
        self.assertTrue(any("DRAGÃO EM" in h or "NASCE EM" in h for h in plan_pt.upcoming_hints))
        self.assertIn("À FRENTE", plan_pt.lane_diff_summary)
        self.assertTrue(any("Zhonya" in s or "VISÃO BAIXA" in s for s in plan_pt.enemy_combat_watches))

    def test_predictive_jungle_radar(self) -> None:
        from draft_advisor import compute_jungle_radar

        # 1. Lee Sin started BOT, at 2:50 (170s) clearing UP -> HIGH risk for TOP, LOW risk for ADC
        live1 = LiveGameState(
            active=True,
            game_time=170.0,
            my_champion="Darius",
            my_role="TOP",
            enemies=[LivePlayerInfo("JG", "LeeSin", "CHAOS", "JUNGLE", 3, 0, 0, 0, 12, 0.0)],
        )
        r_top = compute_jungle_radar(self.dd, "TOP", live1, start_side="BOT")
        r_bot = compute_jungle_radar(self.dd, "ADC", live1, start_side="BOT")
        self.assertIsNotNone(r_top)
        self.assertEqual(r_top.risk_level, "HIGH")
        self.assertEqual(r_bot.risk_level, "LOW")

        # 2. At 4:35 (275s), Bot camps respawn -> HIGH risk flips to ADC!
        live2 = LiveGameState(
            active=True,
            game_time=275.0,
            my_champion="Jinx",
            my_role="ADC",
            enemies=[LivePlayerInfo("JG", "LeeSin", "CHAOS", "JUNGLE", 4, 0, 0, 0, 24, 0.0)],
        )
        r_bot_c2 = compute_jungle_radar(self.dd, "ADC", live2, start_side="BOT")
        self.assertEqual(r_bot_c2.risk_level, "HIGH")

        # 3. Nocturne hits Level 6 -> HIGH ultimate threat warning
        live_noc = LiveGameState(
            active=True,
            game_time=480.0,
            my_champion="Ahri",
            my_role="MID",
            enemies=[LivePlayerInfo("JG", "Nocturne", "CHAOS", "JUNGLE", 6, 1, 0, 1, 44, 2.0)],
        )
        r_noc = compute_jungle_radar(self.dd, "MID", live_noc, start_side="AUTO")
        self.assertEqual(r_noc.risk_level, "HIGH")
        self.assertIn("Lv6", r_noc.headline)

    def test_enchanter_support_never_builds_ad_items(self) -> None:
        # Janna facing fed AP + fed AD + heavy healers must keep pure enchanter core/next-buy (Redemption/Dawncore),
        # NEVER Maw (3156), GA (3026), Thornmail (3075), nor force Locket (3190) / Mikael's (3222) into core!
        live = LiveGameState(
            active=True,
            game_time=1020.0,
            my_champion="Janna",
            my_role="SUPPORT",
            my_gold=1100.0,
            my_items=[3865, 3009, 6617],
            enemies=[
                LivePlayerInfo("E1", "Zed", "CHAOS", "MID", 7, 1, 1, 2, 130, 0.0),
                LivePlayerInfo("E2", "Syndra", "CHAOS", "BOT", 6, 2, 1, 3, 120, 0.0),
                LivePlayerInfo("E3", "Soraka", "CHAOS", "SUPPORT", 3, 0, 1, 9, 20, 0.0),
            ],
        )
        guide = build_adaptive_guide(
            self.dd, "Janna", "SUPPORT", ["Jinx"], ["Zed", "Syndra", "Soraka", "Ahri", "Diana"], live_game=live
        )
        all_suggested = set(guide.core_items + guide.adaptive_item_ids)
        self.assertNotIn(3156, all_suggested)  # No Maw of Malmortius
        self.assertNotIn(3026, all_suggested)  # No Guardian Angel
        self.assertNotIn(3075, all_suggested)  # No Thornmail
        self.assertNotIn(3222, guide.adaptive_item_ids)  # No forced Mikael's injection
        self.assertNotIn(3190, guide.adaptive_item_ids)  # No forced Locket injection
        self.assertEqual(guide.next_buy_id, 3107)         # Redemption next!


if __name__ == "__main__":
    unittest.main(verbosity=2)
