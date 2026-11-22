"""Automatic self-updating Meta & Patch Notes Sync Engine."""

from __future__ import annotations

import html as html_lib
import json
import re
import time
import urllib.parse
import urllib.request
from collections import Counter, defaultdict
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

from config_and_optional_api import REGION_ROUTING
from ddragon_service import DataDragonService
from i18n import get_localized_archetype_texts, tr, tr_coach
from knowledge_base import CHAMPION_PROFILES, get_champion_profile

RIOT_WEB_LOCALE: Dict[str, str] = {
    "en_US": "en-us",
    "pt_BR": "pt-br",
    "es_ES": "es-es",
    "ja_JP": "ja-jp",
}
DEFAULT_META_TTL_SECONDS = 3 * 3600

# High-MMR structural meta explanations (combined with live patch buffs/nerfs)
HIGH_MMR_META_REASONS: Dict[str, str] = {
    "Aatrox": "Dominates top lane skirmishes with safe Q-poke, massive R drain-tanking, and blind-pick resilience in Master+.",
    "Ahri": "Top high-MMR mid because she gets instant wave prio, roams on every cannon wave, and forces picks with E/R tempo.",
    "Akali": "Punishes greedy mage/ADC picks with uncatchable W shroud flanks and guaranteed R1->E1 burst at Lv6.",
    "Alistar": "Wins bot & river fights cleanly with Flash-Q engage, R CC-cleanse diving, and reliable peel.",
    "Ambessa": "High-MMR carry bruiser who shreds tanks with passive %HP, kites melees effortlessly, and dives backlines with R.",
    "Ashe": "Meta-defining utility ADC: E Hawkshot exposes enemy jungle pathing map-wide while R starts picks from mid.",
    "AurelionSol": "Scales into an unavoidable late-game objective melter with massive E/R zone control.",
    "Aurora": "Excels in Master+ skirmishes thanks to reset mobility, safe poke, and game-winning R teamfight cages.",
    "Azir": "Provides unmatched late-game magic DPS, wave control, and self-peel once he hits Nashor's Tooth.",
    "Bard": "The #1 high-MMR roaming support: collects chimes for permanent mid/jungle 2v1 pressure and turns picks with R.",
    "Braum": "S+ counter to engage/projectile comps; Passive stuns + Unbreakable shut down Leona, Nautilus, and Miss Fortune.",
    "Caitlyn": "Bullies bot lane from 650 range, takes early turret plates, and locks down objective chokes with W traps.",
    "Camille": "Master+ side-lane queen who isolates immobile carries from fog with Hookshot + Hextech Ultimatum.",
    "Cassiopeia": "Hard-shuts down dash-heavy mids/tops with W Grounded while melting frontline tanks.",
    "Darius": "Punishes melee lanes from level 1; Ghost + Stridebreaker turns one misstep into a 5-stack teamfight wipe.",
    "Diana": "Fast jungle clear into game-changing AoE Moonfall engages—especially lethal paired with Yasuo/MF.",
    "Draven": "Highest early-lane snowball ceiling in Solo Queue; forces junglers to play around bot or lose all plates.",
    "Ekko": "Threatens constant fog-of-war flanks and tower dives with R safety net.",
    "Elise": "Sets the pace in high-MMR jungle with 3-camp turret dives and Cocoon pick setups.",
    "Ezreal": "Blind-safe bot lane stabilizer who frees his support to roam while poking hard at 2 items.",
    "Fiora": "Unbeatable 1v1 side-lane threat vs tanky tops; forces 2+ enemies to answer split pushes.",
    "Galio": "Shuts down AP assassins and turns every side-lane skirmish into a 3v2 with global Hero's Entrance.",
    "Gnar": "Safe blind top pick whose Mega Gnar engage swings Baron/Dragon fights.",
    "Gragas": "Ultimate flex blind-pick: Body Slam cancels almost every dash in League while Passive sustains through any lane.",
    "Graves": "Controls jungle tempo via fast invades, E armor stacking vs AD comps, and Smoke Screen fight disruption.",
    "Gwen": "Best AP tank-buster in top/jungle; W immunity lets her shred frontlines safely in 5v5s.",
    "Hecarim": "Turns Phase Rush + Ghost tempo into relentless mid-game picks and fast camp cycling.",
    "Hwei": "Controls lane waves and objective choke points with versatile poke, zone denial, and AoE passive detonations.",
    "Janna": "Highest-winrate disengage support in Master+: Q interrupts dashes on reaction and W/Swifties enable fast roams.",
    "JarvanIV": "Premier early-gank jungler whose E-Q + R locks down immobile carries and sets up wombo comps.",
    "Jax": "Scales into an unstoppable side-lane duelist while Counter Strike shuts down auto-attack carries.",
    "Jhin": "Always relevant in high MMR thanks to long-range W root follow-up and R pick setup.",
    "Jinx": "Best 5v5 reset hypercarry; one passive takedown snowballs objective fights instantly.",
    "KSante": "Blind-safe frontline tank who peels carries cleanly and abducts fed threats away from their team.",
    "Kaisa": "High-MMR staple ADC: bursts isolated targets, evolves spells rapidly, and survives dive with R + Zhonya.",
    "Karma": "Wins lane priority from level 1 with Mantra-Q and shifts to 5-man Mantra-E shields in teamfights.",
    "Karthus": "Fastest full-clear AP jungler; global R turns every low-HP skirmish across the map.",
    "Kennen": "Punishes melee tops in lane and decides Dragon/Baron fights with Flash-R stun.",
    "Khazix": "Punishes uncoordinated solo-queue rotations with lethal isolation burst around objective vision.",
    "Kindred": "High-MMR skirmish jungler whose range scaling and R save deny assassin dive comps.",
    "Leblanc": "Dominates mid 2v2 skirmishes with point-and-click gank setup (W->E) and fog one-shots.",
    "LeeSin": "High-skill tempo jungler who wins early river fights and creates game-winning Insec picks.",
    "Leona": "Most reliable solo-queue engage support; durable with Aftershock + W and threatens dives from Lv2.",
    "Lillia": "Thrives in high-MMR against bruiser/tank comps with fast clears, kiting speed, and multi-man R sleeps.",
    "Lissandra": "Hard-counters mobile assassins and turns every gank into a guaranteed kill with point-and-click R.",
    "Lulu": "Best hypercarry multiplier in League; Polymorph ruins assassins while R+E saves carries from burst.",
    "Malphite": "Auto-wins drafts vs heavy-AD comps; unstoppable R engage forces carries to burn Flash on cooldown.",
    "Malzahar": "Reliable anti-carry shutdown: R neutralizes fed hyper-mobile threats regardless of gold lead.",
    "Maokai": "Elite point-and-click engage, sapling vision control around Baron/Dragon, and strong frontline sustain.",
    "Mel": "Long-range spell threat with game-changing W projectile reflect that punishes key CC/ultimates.",
    "Milio": "Extends ADC attack range and cleanses teamfight CC with R—massive multiplier for Jinx/Lucian/Caitlyn.",
    "MissFortune": "Top solo-queue ADC due to fast Strut rotations, lane Q-poke, and teamfight-winning Bullet Time.",
    "Mordekaiser": "Neutralizes enemy junglers or fed carries in Death Realm during crucial Dragon/Baron fights.",
    "Morgana": "Hard-counter to hook/CC supports via Black Shield (E) and 3-second Q pick lockdown.",
    "Nami": "Wins 2v2 trades cleanly with E-slow setup + Imperial Mandate burst and strong sustain.",
    "Nautilus": "Point-and-click R guarantees lockdown on hyper-mobile carries; elite Lv2 lane kill threat.",
    "Nocturne": "Punishes side-lane overextensions anywhere on the map on every R cooldown.",
    "Orianna": "Gold-standard control mage: wins mid lane priority and combos cleanly with diving junglers.",
    "Ornn": "Blind-safe scaling tank who prints free gold via Masterwork upgrades and starts fights from range.",
    "Poppy": "Premier anti-dash counterpick across Top, Jungle, and Support; W grounds mobile carries/divers.",
    "Rakan": "Fastest long-range engage support with safe E escape back to carries.",
    "Rell": "Breaks enemy shields with Q and locks down entire teams with Flash-W-R wombo engage.",
    "Renekton": "Early-game top lane bully who guarantees 2v2 river prio and breaks shields with Empowered W.",
    "Rumble": "Dominates melee tops and controls Dragon/Baron chokes with Equalizer.",
    "Sejuani": "Reliable frontline engage jungler who chains instant CC alongside melee solo laners.",
    "Senna": "Scales endlessly with Soul range and heals/shields across the whole map.",
    "Sett": "Wins early melee trades and uses enemy tanks as missiles with R into full-Grit W true damage.",
    "Shen": "Turns every bot/jungle fight into a numbers advantage with global Stand United (R).",
    "Skarner": "Top-tier frontline tank jungler with terrain ganks and devastating R suppression picks.",
    "Smolder": "Scales into an AoE true-damage execute machine if allowed to farm cleanly past 225 stacks.",
    "Sylas": "Thrives in skirmish-heavy metas by stealing high-impact ultimates (Malphite, Alistar, Swain, Kennen).",
    "Syndra": "Bullies mid lanes with Q spacing, interrupts dashes with E, and executes carries at 120 Splinters.",
    "Taliyah": "Controls mid/jungle tempo with fast roams, wall-block R, and E anti-dash punishment.",
    "Thresh": "Always top-tier in high MMR: Lantern rescues overextended carries while Flay interrupts dashes.",
    "Vayne": "Premier anti-tank marksman who shreds HP/Armor stackers with W true damage.",
    "Vex": "Dedicated anti-dash mid counter who punishes mobility comps and snowballs side lanes with R.",
    "Vi": "Consistent Master+ pick jungler: unstoppable R guarantees lockdown on the enemy's primary carry.",
    "Viego": "Snowballs teamfights through Possession resets once his frontline creates one opening.",
    "Viktor": "Waveclear anchor who zones objectives with W/R and scales into massive burst + DPS.",
    "XinZhao": "Dominates early river skirmishes and invades while R blocks ranged backline poke.",
    "Yasuo": "High-ceiling melee carry who blocks key projectiles with W and chains off ally knockups.",
    "Yone": "Strong side-lane threat and backline diver with safe E2 snap-back trades.",
    "Yunara": "High-MMR crit hypercarry who dominates clustered 5v5 objective fights with Runaan's spread DPS.",
    "Zaahen": "Strong skirmishing fighter with sticky side-lane duel power and 2-item teamfight threat.",
    "Zac": "Unpredictable long-range fog ganks and massive healing sustain in extended skirmishes.",
    "Zed": "High-MMR solo-queue pick threat who snowballs off isolated side-laners and vision control.",
    "Zeri": "Extreme late-game kiting & teamfight mobility when paired with enchanter speed/shields.",
}


@dataclass
class PatchChangeEntry:
    name: str
    champ_id: Optional[str]
    kind: str  # "CHAMPION" or "ITEM"
    direction: str  # "BUFFED", "NERFED", "ADJUSTED"
    patch_label: str  # e.g. "26.22"
    context: str
    changes: List[str] = field(default_factory=list)


@dataclass
class ChallengerChampStat:
    champ_id: str
    games: int = 0
    wins: int = 0
    top_items: List[int] = field(default_factory=list)

    @property
    def win_rate(self) -> float:
        return (self.wins / self.games * 100.0) if self.games > 0 else 50.0


@dataclass
class MetaHeroEntry:
    champ_id: str
    champ_name: str
    roles: Tuple[str, ...]
    meta_tier: str  # S+, S, A, B
    meta_score: float
    damage_type: str
    why_meta: str
    patch_badge: str = ""  # e.g. "BUFFED 26.22"
    patch_direction: str = ""
    challenger_wr: Optional[float] = None
    challenger_games: int = 0


@dataclass
class MetaSnapshot:
    patch_label: str = "26.22"
    ddragon_version: str = "16.22.1"
    synced_at: float = 0.0
    source_summary: str = "Local High-MMR Baseline"
    locale: str = "en_US"
    champion_changes: Dict[str, PatchChangeEntry] = field(default_factory=dict)
    item_changes: List[PatchChangeEntry] = field(default_factory=list)
    challenger_stats: Dict[str, ChallengerChampStat] = field(default_factory=dict)


def _strip_html(raw: str) -> str:
    txt = re.sub(r"<[^>]+>", " ", raw)
    txt = html_lib.unescape(txt)
    return re.sub(r"\s+", " ", txt).strip()


def _infer_direction(context: str, bullets: List[str]) -> str:
    text = (context + " " + " ".join(bullets)).lower()

    # Explicit Riot context phrasing (EN + PT + ES + JA)
    buff_cues = (
        "buff", "giving her a", "giving him a", "giving them a", "small bump",
        "more space to be better", "fallen out", "pushed too far out", "landed a bit softer",
        "make his early", "help out", "stronger", "empower", "compensate with more",
        "fortalec", "ajud", "melhor", "pequeno aumento", "mais força",
        "mejora", "fortalec", "ayudar", "potenciar", "バフ", "強化", "上方修正",
    )
    nerf_cues = (
        "nerf", "too strong", "remained at the very top", "pulling back",
        "toning down", "trimming", "reducing", "dominant", "overperforming",
        "needed a nerf", "bring down",
        "enfraquec", "forte demais", "reduz", "diminu", "dominante",
        "debilit", "demasiado fuerte", "reduciendo", "ナーフ", "弱体化", "下方修正",
    )
    if any(k in text for k in ("midscope", "rework", "adjustment", "ajuste", "reajuste", "調整")):
        return "ADJUSTED"

    buff_score = sum(1 for k in buff_cues if k in text)
    nerf_score = sum(1 for k in nerf_cues if k in text)

    # Numeric arrow comparison (e.g. "90 ⇒ 100" or "12s ⇒ 10s")
    for b in bullets:
        if "⇒" not in b:
            continue
        left, right = b.split("⇒", 1)
        l_nums = re.findall(r"(\d+(?:\.\d+)?)", left)
        r_nums = re.findall(r"(\d+(?:\.\d+)?)", right)
        if l_nums and r_nums:
            lv, rv = float(l_nums[0]), float(r_nums[0])
            is_cost_or_cd = any(
                w in left.lower()
                for w in (
                    "cooldown", "mana", "cost", "recharge",
                    "tempo de recarga", "custo", "recarga",
                    "enfriamiento", "coste", "クールダウン", "コスト", "マナ",
                )
            )
            if is_cost_or_cd:
                if rv < lv:
                    buff_score += 1
                elif rv > lv:
                    nerf_score += 1
            else:
                if rv > lv:
                    buff_score += 1
                elif rv < lv:
                    nerf_score += 1

    if buff_score > nerf_score:
        return "BUFFED"
    if nerf_score > buff_score:
        return "NERFED"
    return "ADJUSTED"


class MetaSyncService:
    """Automatically syncs official Riot Patch Notes + optional Challenger telemetry."""

    def __init__(self, cache_dir: Optional[Path] = None) -> None:
        base_dir = Path(__file__).resolve().parent
        self.cache_dir = cache_dir or (base_dir / "data_cache")
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.cache_file = self.cache_dir / "meta_snapshot.json"
        self.snapshot: MetaSnapshot = self._load_cached_snapshot("en_US")

    def _cache_path_for(self, locale: str) -> Path:
        if locale == "en_US":
            return self.cache_file
        return self.cache_dir / f"meta_snapshot_{locale}.json"

    def _load_cached_snapshot(self, locale: str = "en_US") -> MetaSnapshot:
        cfile = self._cache_path_for(locale)
        if not cfile.exists():
            return MetaSnapshot(locale=locale, source_summary=tr(locale, "meta_baseline"))
        try:
            raw = json.loads(cfile.read_text(encoding="utf-8"))
            c_changes = {
                k: PatchChangeEntry(**v)
                for k, v in raw.get("champion_changes", {}).items()
            }
            i_changes = [PatchChangeEntry(**v) for v in raw.get("item_changes", [])]
            chal = {
                k: ChallengerChampStat(**v)
                for k, v in raw.get("challenger_stats", {}).items()
            }
            return MetaSnapshot(
                patch_label=raw.get("patch_label", "26.22"),
                ddragon_version=raw.get("ddragon_version", "16.22.1"),
                synced_at=float(raw.get("synced_at", 0.0)),
                source_summary=raw.get("source_summary", tr(locale, "meta_baseline")),
                locale=raw.get("locale", locale),
                champion_changes=c_changes,
                item_changes=i_changes,
                challenger_stats=chal,
            )
        except Exception:
            return MetaSnapshot(locale=locale, source_summary=tr(locale, "meta_baseline"))

    def ensure_locale(self, locale: str) -> MetaSnapshot:
        """Load cached snapshot for the requested locale if different from current."""
        if self.snapshot.locale != locale:
            self.snapshot = self._load_cached_snapshot(locale)
        return self.snapshot

    def _save_snapshot(self, snap: MetaSnapshot) -> None:
        payload = {
            "patch_label": snap.patch_label,
            "ddragon_version": snap.ddragon_version,
            "synced_at": snap.synced_at,
            "source_summary": snap.source_summary,
            "locale": snap.locale,
            "champion_changes": {k: asdict(v) for k, v in snap.champion_changes.items()},
            "item_changes": [asdict(v) for v in snap.item_changes],
            "challenger_stats": {k: asdict(v) for k, v in snap.challenger_stats.items()},
        }
        self._cache_path_for(snap.locale).write_text(json.dumps(payload, indent=2), encoding="utf-8")

    def sync_live_meta(
        self,
        ddragon: DataDragonService,
        riot_api_key: str = "",
        riot_region: str = "na1",
        force: bool = False,
    ) -> MetaSnapshot:
        """Auto-sync latest official Riot patch notes + optional Challenger match telemetry."""
        locale = getattr(ddragon, "locale", "en_US")
        self.ensure_locale(locale)

        now = time.time()
        fresh_cache = (
            not force
            and self.snapshot.synced_at > 0
            and (now - self.snapshot.synced_at) < DEFAULT_META_TTL_SECONDS
            and self.snapshot.ddragon_version == ddragon.version
            and self.snapshot.locale == locale
            and len(self.snapshot.champion_changes) > 0
        )
        if fresh_cache and (not riot_api_key.strip() or len(self.snapshot.challenger_stats) > 0):
            return self.snapshot

        champ_changes: Dict[str, PatchChangeEntry] = dict(self.snapshot.champion_changes)
        item_changes: List[PatchChangeEntry] = list(self.snapshot.item_changes)
        patch_label = self.snapshot.patch_label
        sources: List[str] = []

        # 1. Fetch official Riot Patch Notes (latest 2 patches in user's locale)
        try:
            parsed_label, parsed_champs, parsed_items = self._fetch_recent_patch_notes(ddragon)
            if parsed_label:
                patch_label = parsed_label
            if parsed_champs:
                champ_changes = parsed_champs
            if parsed_items:
                item_changes = parsed_items
            sources.append(tr(locale, "meta_riot_src", patch=patch_label))
        except Exception:
            if champ_changes:
                sources.append(tr(locale, "meta_cached_src", patch=patch_label))

        # 2. Optional live Challenger Match-V5 aggregation when Riot key is configured
        chal_stats = dict(self.snapshot.challenger_stats)
        if riot_api_key.strip() and (force or (now - self.snapshot.synced_at) >= DEFAULT_META_TTL_SECONDS or not chal_stats):
            fetched_chal = self._fetch_challenger_meta(ddragon, riot_api_key.strip(), riot_region)
            if fetched_chal:
                chal_stats = fetched_chal
                sources.append(tr(locale, "meta_chal_src", reg=riot_region.upper()))

        if not sources:
            sources.append(tr(locale, "meta_baseline"))

        snap = MetaSnapshot(
            patch_label=patch_label,
            ddragon_version=ddragon.version,
            synced_at=now,
            source_summary=" + ".join(sources),
            locale=locale,
            champion_changes=champ_changes,
            item_changes=item_changes,
            challenger_stats=chal_stats,
        )
        self.snapshot = snap
        self._save_snapshot(snap)
        return snap

    def _fetch_recent_patch_notes(
        self, ddragon: DataDragonService
    ) -> Tuple[str, Dict[str, PatchChangeEntry], List[PatchChangeEntry]]:
        locale = getattr(ddragon, "locale", "en_US")
        web_loc = RIOT_WEB_LOCALE.get(locale, "en-us")
        index_url = f"https://www.leagueoflegends.com/{web_loc}/news/tags/patch-notes/"
        req = urllib.request.Request(
            index_url,
            headers={"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) LoLCoachOverlay/1.0"},
        )
        with urllib.request.urlopen(req, timeout=8) as resp:
            index_html = resp.read().decode("utf-8", errors="ignore")

        links = re.findall(
            rf"/{re.escape(web_loc)}/news/game-updates/league-of-legends-patch-([0-9]+-[0-9]+)-notes/?",
            index_html,
        )
        seen_patches: List[str] = []
        for p in links:
            if p not in seen_patches:
                seen_patches.append(p)

        if not seen_patches:
            return "", {}, []

        latest_label = seen_patches[0].replace("-", ".")
        champ_changes: Dict[str, PatchChangeEntry] = {}
        item_changes: List[PatchChangeEntry] = []

        # Parse latest patch first, then previous patch (keeping latest if champion changed twice)
        for p_slug in seen_patches[:2]:
            p_label = p_slug.replace("-", ".")
            p_url = f"https://www.leagueoflegends.com/{web_loc}/news/game-updates/league-of-legends-patch-{p_slug}-notes"
            preq = urllib.request.Request(
                p_url,
                headers={"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) LoLCoachOverlay/1.0"},
            )
            with urllib.request.urlopen(preq, timeout=10) as presp:
                p_html = presp.read().decode("utf-8", errors="ignore")

            m = re.search(
                r'<script id="__NEXT_DATA__" type="application/json">(.*?)</script>',
                p_html,
                re.S,
            )
            if not m:
                continue
            nd = json.loads(m.group(1))
            blades = nd.get("props", {}).get("pageProps", {}).get("page", {}).get("blades", [])
            body = ""
            for b in blades:
                if b.get("type") == "patchNotesRichText":
                    body = b.get("richText", {}).get("body", "")
                    break
            if not body:
                continue

            blocks = re.findall(
                r'<div class="patch-change-block[^>]*>(.*?)</div></div></div>',
                body,
                re.S,
            )
            for block in blocks:
                t_m = re.search(r'<h3 class="change-title"[^>]*>(.*?)</h3>', block, re.S)
                if not t_m:
                    continue
                title = _strip_html(t_m.group(1))
                c_m = re.search(r'<blockquote class="blockquote context"[^>]*>(.*?)</blockquote>', block, re.S)
                context = _strip_html(c_m.group(1)) if c_m else ""
                bullets = [_strip_html(li) for li in re.findall(r"<li>(.*?)</li>", block, re.S)]
                direction = _infer_direction(context, bullets)

                cid = ddragon.resolve_champion_id(title)
                if cid:
                    if cid not in champ_changes:
                        champ_changes[cid] = PatchChangeEntry(
                            name=ddragon.get_champion_name(cid),
                            champ_id=cid,
                            kind="CHAMPION",
                            direction=direction,
                            patch_label=p_label,
                            context=context,
                            changes=bullets[:3],
                        )
                elif p_label == latest_label:
                    item_changes.append(
                        PatchChangeEntry(
                            name=title,
                            champ_id=None,
                            kind="ITEM",
                            direction=direction,
                            patch_label=p_label,
                            context=context,
                            changes=bullets[:2],
                        )
                    )

        return latest_label, champ_changes, item_changes

    def _fetch_challenger_meta(
        self, ddragon: DataDragonService, api_key: str, region: str
    ) -> Dict[str, ChallengerChampStat]:
        platform = region.lower().strip() or "na1"
        routing = REGION_ROUTING.get(platform, "americas")
        headers = {"X-Riot-Token": api_key, "User-Agent": "LoLCoachOverlay/1.0"}
        try:
            league_url = (
                f"https://{platform}.api.riotgames.com/lol/league/v4/challengerleagues/by-queue/RANKED_SOLO_5x5"
            )
            with urllib.request.urlopen(urllib.request.Request(league_url, headers=headers), timeout=8) as resp:
                league = json.loads(resp.read().decode("utf-8"))
            entries = sorted(
                league.get("entries", []),
                key=lambda e: int(e.get("leaguePoints", 0)),
                reverse=True,
            )[:10]

            seen_matches = set()
            games_by_champ: Counter[str] = Counter()
            wins_by_champ: Counter[str] = Counter()
            items_by_champ: Dict[str, Counter[int]] = defaultdict(Counter)

            for entry in entries:
                puuid = entry.get("puuid")
                if not puuid:
                    continue
                mids_url = (
                    f"https://{routing}.api.riotgames.com/lol/match/v5/matches/by-puuid/"
                    f"{urllib.parse.quote(puuid)}/ids?queue=420&start=0&count=3"
                )
                with urllib.request.urlopen(urllib.request.Request(mids_url, headers=headers), timeout=8) as mresp:
                    mids = json.loads(mresp.read().decode("utf-8"))
                for mid in mids[:2]:
                    if mid in seen_matches:
                        continue
                    seen_matches.add(mid)
                    m_url = f"https://{routing}.api.riotgames.com/lol/match/v5/matches/{mid}"
                    with urllib.request.urlopen(urllib.request.Request(m_url, headers=headers), timeout=8) as dresp:
                        mdata = json.loads(dresp.read().decode("utf-8"))
                    for part in mdata.get("info", {}).get("participants", []):
                        cid = ddragon.resolve_champion_id(part.get("championName", ""))
                        if not cid:
                            continue
                        games_by_champ[cid] += 1
                        if part.get("win"):
                            wins_by_champ[cid] += 1
                        for slot in range(6):
                            iid = int(part.get(f"item{slot}", 0) or 0)
                            if iid > 0 and ddragon.get_item_gold(iid) >= 2000:
                                items_by_champ[cid][iid] += 1

            result: Dict[str, ChallengerChampStat] = {}
            for cid, g in games_by_champ.items():
                result[cid] = ChallengerChampStat(
                    champ_id=cid,
                    games=g,
                    wins=wins_by_champ[cid],
                    top_items=[iid for iid, _ in items_by_champ[cid].most_common(4)],
                )
            return result
        except Exception:
            return {}

    def get_meta_score_adjustment(
        self, champ_id: str
    ) -> Tuple[float, Optional[PatchChangeEntry]]:
        """Return live score delta + patch entry for a champion based on latest patches & Challenger WR."""
        delta = 0.0
        entry = self.snapshot.champion_changes.get(champ_id)
        if entry:
            is_latest = entry.patch_label == self.snapshot.patch_label
            weight = 1.0 if is_latest else 0.55
            if entry.direction == "BUFFED":
                delta += 4.5 * weight
            elif entry.direction == "NERFED":
                delta -= 3.5 * weight
            elif entry.direction == "ADJUSTED":
                delta += 1.0 * weight

        chal = self.snapshot.challenger_stats.get(champ_id)
        if chal and chal.games >= 3:
            wr_diff = chal.win_rate - 50.0
            delta += max(-6.0, min(8.0, wr_diff * 0.4))

        return round(delta, 1), entry

    def get_why_meta(self, champ_id: str, lang: str = "en_US") -> str:
        """Return clear localized explanation of why this champion is (or shifted into) high-MMR meta."""
        prof = get_champion_profile(champ_id)
        loc_pack = get_localized_archetype_texts(lang, prof.archetype)
        if loc_pack is not None:
            base_why = loc_pack[4]
        else:
            base_why = HIGH_MMR_META_REASONS.get(champ_id)
            if not base_why:
                tags_str = ", ".join(t.replace("_", " ") for t in prof.tags[:3]) or prof.archetype.replace("_", " ")
                base_why = tr_coach(
                    lang,
                    "meta_why_fallback",
                    roles=", ".join(prof.roles),
                    tags=tags_str,
                    dmg=prof.damage,
                )

        entry = self.snapshot.champion_changes.get(champ_id)
        if entry:
            dir_lbl = tr(lang, f"dir_{entry.direction}")
            ctx = entry.context
            if len(ctx) > 190:
                ctx = ctx[:187].rsplit(" ", 1)[0] + "..."
            patch_note = f"[Patch {entry.patch_label} {dir_lbl}] {ctx}" if ctx else f"[Patch {entry.patch_label} {dir_lbl}]"
            return f"{patch_note}\n{base_why}"
        return base_why

    def get_meta_tier_list(
        self,
        ddragon: DataDragonService,
        role: str = "ALL",
        only_changed: bool = False,
        lang: Optional[str] = None,
    ) -> List[MetaHeroEntry]:
        """Return ranked Meta Heroes with live patch tiers and 'Why On Meta' explanations."""
        active_lang = lang or getattr(ddragon, "locale", "en_US")
        self.ensure_locale(active_lang)
        base_tier_scores = {"S+": 92.0, "S": 84.0, "A": 75.0, "B": 66.0}
        role_u = role.upper()
        entries: List[MetaHeroEntry] = []

        all_ids = set(CHAMPION_PROFILES.keys()) | set(ddragon.champions_by_id.keys())
        for cid in all_ids:
            prof = get_champion_profile(cid)
            if role_u != "ALL" and role_u not in prof.roles:
                continue

            delta, patch_entry = self.get_meta_score_adjustment(cid)
            if only_changed and patch_entry is None:
                continue

            score = base_tier_scores.get(prof.tier, 72.0) + delta
            if score >= 90.0:
                tier = "S+"
            elif score >= 82.0:
                tier = "S"
            elif score >= 73.0:
                tier = "A"
            else:
                tier = "B"

            patch_badge = ""
            patch_dir = ""
            if patch_entry:
                dir_lbl = tr(active_lang, f"dir_{patch_entry.direction}")
                patch_badge = f"{dir_lbl} {patch_entry.patch_label}"
                patch_dir = patch_entry.direction

            chal = self.snapshot.challenger_stats.get(cid)
            entries.append(
                MetaHeroEntry(
                    champ_id=cid,
                    champ_name=ddragon.get_champion_name(cid),
                    roles=prof.roles,
                    meta_tier=tier,
                    meta_score=round(score, 1),
                    damage_type=prof.damage,
                    why_meta=self.get_why_meta(cid, lang=active_lang),
                    patch_badge=patch_badge,
                    patch_direction=patch_dir,
                    challenger_wr=round(chal.win_rate, 1) if (chal and chal.games > 0) else None,
                    challenger_games=chal.games if chal else 0,
                )
            )

        entries.sort(key=lambda e: (e.meta_score, e.patch_direction == "BUFFED"), reverse=True)
        return entries
