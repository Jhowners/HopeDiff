"""Local Riot LCU and Live Client Data API connectors (read-only match telemetry + optional rune import)."""

from __future__ import annotations

import base64
import json
import ssl
import urllib.error
import urllib.request
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

LCU_ROLE_MAP = {
    "top": "TOP",
    "jungle": "JUNGLE",
    "middle": "MID",
    "mid": "MID",
    "bottom": "ADC",
    "utility": "SUPPORT",
    "support": "SUPPORT",
    "": "",
}


@dataclass
class ChampSelectState:
    active: bool = False
    phase: str = ""
    my_role: str = ""
    my_champ_key: int = 0
    my_hover_key: int = 0
    allies: List[Dict[str, Any]] = field(default_factory=list)
    enemies: List[Dict[str, Any]] = field(default_factory=list)
    bans: List[int] = field(default_factory=list)


@dataclass
class LivePlayerInfo:
    summoner_name: str
    champion_name: str
    team: str
    position: str
    level: int
    kills: int
    deaths: int
    assists: int
    creep_score: int
    ward_score: float
    item_ids: List[int] = field(default_factory=list)
    is_dead: bool = False
    respawn_timer: float = 0.0
    raw_champion_name: str = ""
    spell1: str = ""
    spell2: str = ""
    keystone: str = ""


@dataclass
class LiveGameState:
    active: bool = False
    game_time: float = 0.0
    game_mode: str = ""
    my_champion: str = ""
    my_role: str = ""
    my_team: str = "ORDER"
    my_level: int = 1
    my_gold: float = 0.0
    my_cs: int = 0
    my_kills: int = 0
    my_deaths: int = 0
    my_assists: int = 0
    my_items: List[int] = field(default_factory=list)
    allies: List[LivePlayerInfo] = field(default_factory=list)
    enemies: List[LivePlayerInfo] = field(default_factory=list)
    dragons_ally: int = 0
    dragons_enemy: int = 0
    barons_ally: int = 0
    barons_enemy: int = 0
    last_dragon_kill_time: float = 0.0
    last_baron_kill_time: float = 0.0
    herald_killed: bool = False
    ally_turrets_lost: int = 0
    enemy_turrets_lost: int = 0
    my_ward_score: float = 0.0
    my_hp_pct: float = 1.0
    player_last_event_time: Dict[str, float] = field(default_factory=dict)


class RiotLocalService:
    """Connects to Riot's official local LCU API and Live Client Data API."""

    def __init__(self, league_dir: Optional[Path] = None) -> None:
        # LoLCoachOverlay sits inside the League of Legends directory by default
        default_league_dir = Path(__file__).resolve().parent.parent
        self.league_dir = league_dir or default_league_dir
        self._ssl_ctx = ssl._create_unverified_context()
        self._lock_cache: Optional[Tuple[int, str, str]] = None  # (port, auth_header, protocol)

    def _find_lockfile(self) -> Optional[Path]:
        candidates = [
            self.league_dir / "lockfile",
            Path(r"D:\Riot Games\League of Legends\lockfile"),
            Path(r"C:\Riot Games\League of Legends\lockfile"),
        ]
        for path in candidates:
            if path.exists():
                return path
        return None

    def _read_lockfile(self) -> Optional[Tuple[int, str, str]]:
        lf = self._find_lockfile()
        if not lf:
            self._lock_cache = None
            return None
        try:
            content = lf.read_text(encoding="utf-8", errors="ignore").strip()
            parts = content.split(":")
            if len(parts) < 5:
                return None
            port = int(parts[2])
            password = parts[3]
            protocol = parts[4]
            token = base64.b64encode(f"riot:{password}".encode("utf-8")).decode("ascii")
            self._lock_cache = (port, f"Basic {token}", protocol)
            return self._lock_cache
        except Exception:
            self._lock_cache = None
            return None

    def _lcu_request(
        self,
        method: str,
        endpoint: str,
        payload: Optional[Dict[str, Any]] = None,
        timeout: float = 1.5,
    ) -> Tuple[int, Any]:
        creds = self._read_lockfile()
        if not creds:
            return 0, None
        port, auth_header, protocol = creds
        url = f"{protocol}://127.0.0.1:{port}{endpoint}"
        data = json.dumps(payload).encode("utf-8") if payload is not None else None
        headers = {
            "Authorization": auth_header,
            "Accept": "application/json",
        }
        if data is not None:
            headers["Content-Type"] = "application/json"

        req = urllib.request.Request(url, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, context=self._ssl_ctx, timeout=timeout) as resp:
                raw = resp.read().decode("utf-8")
                return resp.status, json.loads(raw) if raw else None
        except urllib.error.HTTPError as exc:
            return exc.code, None
        except Exception:
            return 0, None

    def is_lcu_connected(self) -> bool:
        status, _ = self._lcu_request("GET", "/lol-summoner/v1/current-summoner", timeout=1.0)
        return status == 200

    def get_champ_select_state(self) -> ChampSelectState:
        status, data = self._lcu_request("GET", "/lol-champ-select/v1/session", timeout=1.2)
        if status != 200 or not isinstance(data, dict):
            return ChampSelectState(active=False)

        local_cell = data.get("localPlayerCellId", -1)
        timer = data.get("timer", {})
        phase = str(timer.get("phase", ""))

        my_role = ""
        my_champ = 0
        my_hover = 0
        allies: List[Dict[str, Any]] = []
        enemies: List[Dict[str, Any]] = []

        for member in data.get("myTeam", []):
            role = LCU_ROLE_MAP.get(str(member.get("assignedPosition", "")).lower(), "")
            cid = int(member.get("championId", 0) or 0)
            hover = int(member.get("championPickIntent", 0) or 0)
            cell_id = member.get("cellId", -1)
            entry = {"cellId": cell_id, "role": role, "champKey": cid, "hoverKey": hover}
            allies.append(entry)
            if cell_id == local_cell:
                my_role = role
                my_champ = cid
                my_hover = hover

        for member in data.get("theirTeam", []):
            role = LCU_ROLE_MAP.get(str(member.get("assignedPosition", "")).lower(), "")
            cid = int(member.get("championId", 0) or 0)
            hover = int(member.get("championPickIntent", 0) or 0)
            enemies.append(
                {
                    "cellId": member.get("cellId", -1),
                    "role": role,
                    "champKey": cid,
                    "hoverKey": hover,
                }
            )

        bans: List[int] = []
        bans_obj = data.get("bans", {})
        for key in ("myTeamBans", "theirTeamBans"):
            for bid in bans_obj.get(key, []) or []:
                if bid and int(bid) > 0:
                    bans.append(int(bid))
        # Also collect completed ban actions in case bans dict isn't populated yet
        for group in data.get("actions", []) or []:
            if not isinstance(group, list):
                continue
            for act in group:
                if act.get("type") == "ban" and act.get("completed"):
                    cid = int(act.get("championId", 0) or 0)
                    if cid > 0 and cid not in bans:
                        bans.append(cid)

        return ChampSelectState(
            active=True,
            phase=phase,
            my_role=my_role,
            my_champ_key=my_champ,
            my_hover_key=my_hover,
            allies=allies,
            enemies=enemies,
            bans=bans,
        )

    def push_rune_page(
        self,
        page_name: str,
        primary_style_id: int,
        sub_style_id: int,
        selected_perk_ids: List[int],
    ) -> Tuple[bool, str]:
        """Import a rune page into the user's League Client (user-triggered)."""
        status, pages = self._lcu_request("GET", "/lol-perks/v1/pages", timeout=2.0)
        if status != 200 or not isinstance(pages, list):
            return False, "League Client not connected or rune pages unavailable."

        # Reuse existing Apex Coach page if present, or delete oldest editable page if full
        existing_coach = next(
            (p for p in pages if p.get("isEditable") and str(p.get("name", "")).startswith("ApexCoach")),
            None,
        )
        if existing_coach:
            self._lcu_request("DELETE", f"/lol-perks/v1/pages/{existing_coach['id']}", timeout=2.0)
        else:
            editable = [p for p in pages if p.get("isEditable")]
            # Check inventory / current page limit safely
            status_inv, count_info = self._lcu_request("GET", "/lol-perks/v1/inventory", timeout=1.5)
            max_pages = 2
            if status_inv == 200 and isinstance(count_info, dict):
                max_pages = int(count_info.get("ownedPageCount", 2) or 2)
            if len(editable) >= max_pages and editable:
                # Delete the current or last editable page to make room
                target = next((p for p in editable if p.get("current")), editable[-1])
                self._lcu_request("DELETE", f"/lol-perks/v1/pages/{target['id']}", timeout=2.0)

        payload = {
            "name": page_name[:25],
            "primaryStyleId": int(primary_style_id),
            "subStyleId": int(sub_style_id),
            "selectedPerkIds": [int(x) for x in selected_perk_ids],
            "current": True,
        }
        post_status, resp = self._lcu_request("POST", "/lol-perks/v1/pages", payload=payload, timeout=2.5)
        if post_status in (200, 201):
            return True, f"Imported '{page_name}' into League Client!"
        return False, f"Failed to import rune page (HTTP {post_status})."

    def get_live_game_state(self) -> LiveGameState:
        """Read official Live Client Data API (127.0.0.1:2999) when in an active match."""
        url = "https://127.0.0.1:2999/liveclientdata/allgamedata"
        req = urllib.request.Request(url, headers={"Accept": "application/json"})
        try:
            with urllib.request.urlopen(req, context=self._ssl_ctx, timeout=1.2) as resp:
                data = json.loads(resp.read().decode("utf-8"))
        except Exception:
            return LiveGameState(active=False)

        active_player = data.get("activePlayer", {}) or {}
        game_data = data.get("gameData", {}) or {}
        all_players = data.get("allPlayers", []) or []
        events = (data.get("events", {}) or {}).get("Events", []) or []

        if not all_players:
            return LiveGameState(active=False)

        active_ids = {
            str(active_player.get(k, "")).strip().lower()
            for k in ("summonerName", "riotId", "riotIdGameName")
            if active_player.get(k)
        }

        my_team = "ORDER"
        my_champ = ""
        my_role = ""
        my_cs = 0
        my_k, my_d, my_a = 0, 0, 0
        my_items: List[int] = []
        my_ward_score = 0.0
        matched_active = False

        parsed_players: List[LivePlayerInfo] = []
        for p in all_players:
            scores = p.get("scores", {}) or {}
            items = [int(it.get("itemID", 0)) for it in (p.get("items", []) or []) if it.get("itemID")]
            pos_raw = str(p.get("position", "")).lower()
            role = LCU_ROLE_MAP.get(pos_raw, pos_raw.upper())
            sname = str(p.get("summonerName", ""))
            riot_id = str(p.get("riotId", ""))
            riot_game_name = str(p.get("riotIdGameName", ""))
            raw_champ = str(p.get("rawChampionName", ""))
            disp_champ = str(p.get("championName", ""))
            summs = p.get("summonerSpells", {}) or {}
            sp1 = str((summs.get("summonerSpellOne") or {}).get("displayName", ""))
            sp2 = str((summs.get("summonerSpellTwo") or {}).get("displayName", ""))
            runes_obj = p.get("runes", {}) or {}
            keystone = str((runes_obj.get("keystone") or {}).get("displayName", ""))
            info = LivePlayerInfo(
                summoner_name=sname or riot_id or riot_game_name,
                champion_name=raw_champ or disp_champ,
                team=str(p.get("team", "ORDER")),
                position=role,
                level=int(p.get("level", 1) or 1),
                kills=int(scores.get("kills", 0) or 0),
                deaths=int(scores.get("deaths", 0) or 0),
                assists=int(scores.get("assists", 0) or 0),
                creep_score=int(scores.get("creepScore", 0) or 0),
                ward_score=float(scores.get("wardScore", 0.0) or 0.0),
                item_ids=items,
                is_dead=bool(p.get("isDead", False)),
                respawn_timer=float(p.get("respawnTimer", 0.0) or 0.0),
                raw_champion_name=raw_champ,
                spell1=sp1,
                spell2=sp2,
                keystone=keystone,
            )
            parsed_players.append(info)

            p_ids = {
                x.strip().lower()
                for x in (sname, riot_id, riot_game_name)
                if x and x.strip()
            }
            if active_ids and (active_ids & p_ids):
                matched_active = True
                my_team = info.team
                my_champ = raw_champ or disp_champ
                my_role = info.position
                my_cs = info.creep_score
                my_k, my_d, my_a = info.kills, info.deaths, info.assists
                my_items = info.item_ids
                my_ward_score = info.ward_score

        if not matched_active and len(parsed_players) == 1:
            # Practice Tool fallback
            only = parsed_players[0]
            my_team = only.team
            my_champ = only.raw_champion_name or only.champion_name
            my_role = only.position
            my_cs = only.creep_score
            my_k, my_d, my_a = only.kills, only.deaths, only.assists
            my_items = only.item_ids
            my_ward_score = only.ward_score

        allies = [p for p in parsed_players if p.team == my_team]
        enemies = [p for p in parsed_players if p.team != my_team]

        ally_names = {p.summoner_name for p in allies}
        dragons_ally = 0
        dragons_enemy = 0
        barons_ally = 0
        barons_enemy = 0
        last_dragon_kill_time = 0.0
        last_baron_kill_time = 0.0
        herald_killed = False
        ally_turrets_lost = 0
        enemy_turrets_lost = 0
        player_last_event_time: Dict[str, float] = {}
        for ev in events:
            ename = ev.get("EventName", "")
            ev_time = float(ev.get("EventTime", 0.0) or 0.0)
            killer = str(ev.get("KillerName", ""))
            victim = str(ev.get("VictimName", ""))
            assisters = [str(a) for a in (ev.get("Assisters", []) or [])]
            for pname in (killer, victim, *assisters):
                if pname:
                    player_last_event_time[pname] = max(player_last_event_time.get(pname, 0.0), ev_time)
            if ename == "DragonKill":
                last_dragon_kill_time = max(last_dragon_kill_time, ev_time)
                if killer in ally_names:
                    dragons_ally += 1
                else:
                    dragons_enemy += 1
            elif ename == "BaronKill":
                last_baron_kill_time = max(last_baron_kill_time, ev_time)
                if killer in ally_names:
                    barons_ally += 1
                else:
                    barons_enemy += 1
            elif ename == "HeraldKill":
                herald_killed = True
            elif ename == "TurretKilled":
                turret_name = str(ev.get("TurretKilled", ""))
                # Turrets_T1 = ORDER (Blue), Turrets_T2 = CHAOS (Red)
                if ("T1" in turret_name and my_team == "ORDER") or ("T2" in turret_name and my_team == "CHAOS"):
                    ally_turrets_lost += 1
                else:
                    enemy_turrets_lost += 1

        cstats = active_player.get("championStats", {}) or {}
        cur_hp = float(cstats.get("currentHealth", 0.0) or 0.0)
        max_hp = float(cstats.get("maxHealth", 0.0) or 0.0)
        hp_pct = (cur_hp / max_hp) if max_hp > 0 else 1.0

        return LiveGameState(
            active=True,
            game_time=float(game_data.get("gameTime", 0.0) or 0.0),
            game_mode=str(game_data.get("gameMode", "CLASSIC")),
            my_champion=my_champ,
            my_role=my_role,
            my_team=my_team,
            my_level=int(active_player.get("level", 1) or 1),
            my_gold=float(active_player.get("currentGold", 0.0) or 0.0),
            my_cs=my_cs,
            my_kills=my_k,
            my_deaths=my_d,
            my_assists=my_a,
            my_items=my_items,
            allies=allies,
            enemies=enemies,
            dragons_ally=dragons_ally,
            dragons_enemy=dragons_enemy,
            barons_ally=barons_ally,
            barons_enemy=barons_enemy,
            last_dragon_kill_time=last_dragon_kill_time,
            last_baron_kill_time=last_baron_kill_time,
            herald_killed=herald_killed,
            ally_turrets_lost=ally_turrets_lost,
            enemy_turrets_lost=enemy_turrets_lost,
            my_ward_score=my_ward_score,
            my_hp_pct=hp_pct,
            player_last_event_time=player_last_event_time,
        )
