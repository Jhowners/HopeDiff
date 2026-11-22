"""Data Dragon service for patch-accurate champions, items, runes, spells, and cached icons."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import json
import os
import threading
import urllib.request
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional

from PIL import Image

DDRAGON_VERSIONS_URL = "https://ddragon.leagueoflegends.com/api/versions.json"
DEFAULT_PATCH = "16.22.1"


class DataDragonService:
    """Fetches, caches, and serves Riot Data Dragon static game data and icons."""

    def __init__(self, cache_dir: Optional[Path] = None) -> None:
        base_dir = Path(__file__).resolve().parent
        self.cache_dir = cache_dir or (base_dir / "data_cache")
        self.icons_dir = self.cache_dir / "icons"
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.icons_dir.mkdir(parents=True, exist_ok=True)

        self.version: str = DEFAULT_PATCH
        self.locale: str = "en_US"
        self.champions_by_id: Dict[str, Dict[str, Any]] = {}
        self.champions_by_key: Dict[int, Dict[str, Any]] = {}
        self.champions_by_name_lower: Dict[str, Dict[str, Any]] = {}
        self.items_by_id: Dict[str, Dict[str, Any]] = {}
        self.runes_trees: List[Dict[str, Any]] = []
        self.runes_by_id: Dict[int, Dict[str, Any]] = {}
        self.summoners_by_key: Dict[int, Dict[str, Any]] = {}
        self._lock = threading.Lock()
        self._loaded = False
        self._failed_icons: set[str] = set()

    def load(self, force_refresh: bool = False, locale: Optional[str] = None) -> str:
        """Load latest patch data from Data Dragon or local cache. Returns active patch."""
        with self._lock:
            loc = locale or self.locale or "en_US"
            self.locale = loc
            version = self._resolve_version(force_refresh=force_refresh)
            self.version = version
            suffix = "" if loc == "en_US" else f"_{loc}"

            champ_data = self._load_json_asset(
                f"champion_{version}{suffix}.json",
                f"https://ddragon.leagueoflegends.com/cdn/{version}/data/{loc}/champion.json",
                force_refresh=force_refresh,
            )
            item_data = self._load_json_asset(
                f"item_{version}{suffix}.json",
                f"https://ddragon.leagueoflegends.com/cdn/{version}/data/{loc}/item.json",
                force_refresh=force_refresh,
            )
            rune_data = self._load_json_asset(
                f"runes_{version}{suffix}.json",
                f"https://ddragon.leagueoflegends.com/cdn/{version}/data/{loc}/runesReforged.json",
                force_refresh=force_refresh,
            )
            summ_data = self._load_json_asset(
                f"summoner_{version}{suffix}.json",
                f"https://ddragon.leagueoflegends.com/cdn/{version}/data/{loc}/summoner.json",
                force_refresh=force_refresh,
            )

            self._index_champions(champ_data.get("data", {}))
            self.items_by_id = item_data.get("data", {})
            self._index_runes(rune_data if isinstance(rune_data, list) else [])
            self._index_summoners(summ_data.get("data", {}))
            self._loaded = True
            return self.version

    def _resolve_version(self, force_refresh: bool = False) -> str:
        meta_path = self.cache_dir / "latest_version.txt"
        try:
            req = urllib.request.Request(
                DDRAGON_VERSIONS_URL,
                headers={"User-Agent": "LoLCoachOverlay/1.0"},
            )
            with urllib.request.urlopen(req, timeout=5) as resp:
                versions = json.loads(resp.read().decode("utf-8"))
            if versions:
                latest = str(versions[0])
                meta_path.write_text(latest, encoding="utf-8")
                return latest
        except Exception:
            if meta_path.exists():
                cached = meta_path.read_text(encoding="utf-8").strip()
                if cached:
                    return cached
        return DEFAULT_PATCH

    def _load_json_asset(
        self,
        filename: str,
        url: str,
        force_refresh: bool = False,
    ) -> Any:
        path = self.cache_dir / filename
        if not force_refresh and path.exists():
            try:
                return json.loads(path.read_text(encoding="utf-8"))
            except Exception:
                pass

        try:
            req = urllib.request.Request(url, headers={"User-Agent": "LoLCoachOverlay/1.0"})
            with urllib.request.urlopen(req, timeout=10) as resp:
                raw = resp.read().decode("utf-8")
            parsed = json.loads(raw)
            path.write_text(raw, encoding="utf-8")
            return parsed
        except Exception:
            # Fallback to any cached file for this prefix if network is unavailable
            if path.exists():
                return json.loads(path.read_text(encoding="utf-8"))
            prefix = filename.split("_")[0] + "_"
            candidates = sorted(self.cache_dir.glob(f"{prefix}*.json"), reverse=True)
            for cand in candidates:
                try:
                    return json.loads(cand.read_text(encoding="utf-8"))
                except Exception:
                    continue
            raise

    def _index_champions(self, data: Dict[str, Dict[str, Any]]) -> None:
        self.champions_by_id.clear()
        self.champions_by_key.clear()
        self.champions_by_name_lower.clear()

        for cid, info in data.items():
            self.champions_by_id[cid] = info
            try:
                self.champions_by_key[int(info["key"])] = info
            except (KeyError, ValueError, TypeError):
                pass
            self.champions_by_name_lower[cid.lower()] = info
            self.champions_by_name_lower[info["name"].lower()] = info
            clean = "".join(ch for ch in info["name"].lower() if ch.isalnum())
            self.champions_by_name_lower[clean] = info

    def _index_runes(self, trees: List[Dict[str, Any]]) -> None:
        self.runes_trees = trees
        self.runes_by_id.clear()
        for tree in trees:
            self.runes_by_id[int(tree["id"])] = tree
            for slot in tree.get("slots", []):
                for rune in slot.get("runes", []):
                    self.runes_by_id[int(rune["id"])] = rune

    def _index_summoners(self, data: Dict[str, Dict[str, Any]]) -> None:
        self.summoners_by_key.clear()
        for _, info in data.items():
            try:
                self.summoners_by_key[int(info["key"])] = info
            except (KeyError, ValueError, TypeError):
                pass

    def resolve_champion_id(self, query: Any) -> Optional[str]:
        """Resolve numeric key, rawChampionName, display name, or DDragon ID into canonical DDragon champion ID."""
        if query is None or query == "" or query == 0 or query == -1:
            return None
        if isinstance(query, int) or (isinstance(query, str) and query.isdigit()):
            info = self.champions_by_key.get(int(query))
            return info["id"] if info else None
        q = str(query).strip()
        ql = q.lower()
        if ql.startswith("game_character_displayname_"):
            q = q[len("game_character_displayname_"):].strip()
        elif ql.startswith("character_") and ql.endswith("_name"):
            q = q[len("character_"):-len("_name")].strip()
        elif ql.startswith("game_character_skin_displayname_"):
            q = q[len("game_character_skin_displayname_"):].strip()

        if q in self.champions_by_id:
            return q
        low = q.lower()
        if low in self.champions_by_name_lower:
            return self.champions_by_name_lower[low]["id"]
        clean = "".join(ch for ch in low if ch.isalnum())
        if clean in self.champions_by_name_lower:
            return self.champions_by_name_lower[clean]["id"]
        # Common Live Client API & localized aliases
        aliases = {
            "wukong": "MonkeyKing",
            "nunuwillump": "Nunu",
            "nunuewillump": "Nunu",
            "nunuywillump": "Nunu",
            "renataglasc": "Renata",
            "bardo": "Bard",
            "mestreyi": "MasterYi",
            "maestroyi": "MasterYi",
            "drmundo": "DrMundo",
            "fiddlesticks": "Fiddlesticks",
        }
        if clean in aliases:
            return aliases[clean]
        # Token fallback for any Riot raw strings like Character_<ID>_... or skin_displayname_<ID>_1
        if "_" in q:
            for part in q.split("_"):
                pl = part.strip().lower()
                if pl in self.champions_by_name_lower:
                    return self.champions_by_name_lower[pl]["id"]
        return None

    def get_champion_name(self, champ_id: str) -> str:
        info = self.champions_by_id.get(champ_id)
        return info["name"] if info else champ_id

    def get_all_champion_ids(self) -> List[str]:
        return sorted(
            self.champions_by_id.keys(),
            key=lambda cid: self.champions_by_id[cid]["name"],
        )

    def get_item_name(self, item_id: int | str) -> str:
        info = self.items_by_id.get(str(item_id))
        return info["name"] if info else f"Item {item_id}"

    def get_item_gold(self, item_id: int | str) -> int:
        info = self.items_by_id.get(str(item_id))
        return int(info.get("gold", {}).get("total", 0)) if info else 0

    def get_rune_name(self, rune_id: int) -> str:
        info = self.runes_by_id.get(int(rune_id))
        return info["name"] if info else str(rune_id)

    def get_summoner_name(self, summ_key: int) -> str:
        info = self.summoners_by_key.get(int(summ_key))
        return info["name"] if info else str(summ_key)

    def _icon_spec(self, kind: str, identifier: Any) -> Optional[tuple[Path, str]]:
        if kind == "champion":
            cid = str(identifier)
            if cid not in self.champions_by_id:
                return None
            img_name = self.champions_by_id[cid]["image"]["full"]
            return (
                self.icons_dir / "champions" / self.version / img_name,
                f"https://ddragon.leagueoflegends.com/cdn/{self.version}/img/champion/{img_name}",
            )
        if kind == "item":
            sid = str(identifier)
            if sid not in self.items_by_id:
                return None
            img_name = self.items_by_id[sid]["image"]["full"]
            return (
                self.icons_dir / "items" / self.version / img_name,
                f"https://ddragon.leagueoflegends.com/cdn/{self.version}/img/item/{img_name}",
            )
        if kind == "rune":
            info = self.runes_by_id.get(int(identifier))
            if not info or "icon" not in info:
                return None
            rel = info["icon"]
            return (
                self.icons_dir / "runes" / f"{int(identifier)}.png",
                f"https://ddragon.leagueoflegends.com/cdn/img/{rel}",
            )
        return None

    def get_champion_icon_path(self, champ_id: str, allow_download: bool = True) -> Optional[Path]:
        spec = self._icon_spec("champion", champ_id)
        if not spec:
            return None
        return self._ensure_icon(spec[0], spec[1], allow_download=allow_download)

    def get_item_icon_path(self, item_id: int | str, allow_download: bool = True) -> Optional[Path]:
        spec = self._icon_spec("item", item_id)
        if not spec:
            return None
        return self._ensure_icon(spec[0], spec[1], allow_download=allow_download)

    def get_rune_icon_path(self, rune_id: int, allow_download: bool = True) -> Optional[Path]:
        spec = self._icon_spec("rune", rune_id)
        if not spec:
            return None
        return self._ensure_icon(spec[0], spec[1], allow_download=allow_download)

    def _ensure_icon(self, dest: Path, url: str, allow_download: bool = True) -> Optional[Path]:
        if dest.exists() and dest.stat().st_size > 0:
            return dest
        if not allow_download:
            return None
        dest.parent.mkdir(parents=True, exist_ok=True)
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "LoLCoachOverlay/1.0"})
            with urllib.request.urlopen(req, timeout=5) as resp:
                data = resp.read()
            dest.write_bytes(data)
            return dest
        except Exception:
            return None

    def load_pil_icon(
        self,
        kind: str,
        identifier: Any,
        size: tuple[int, int] = (32, 32),
        allow_download: bool = False,
    ) -> Optional[Image.Image]:
        spec = self._icon_spec(kind, identifier)
        if not spec:
            return None
        path = self._ensure_icon(spec[0], spec[1], allow_download=allow_download)
        if path and path.exists():
            try:
                with Image.open(path) as img:
                    return img.convert("RGBA").resize(size, Image.Resampling.BILINEAR)
            except Exception:
                return None
        return None

    def prefetch_icons_async(
        self,
        champion_ids: List[str],
        item_ids: List[int | str],
        rune_ids: Optional[List[int]] = None,
        on_done: Optional[Callable[[], None]] = None,
    ) -> None:
        tasks: List[tuple[Path, str]] = []
        seen_urls: set[str] = set()
        for cid in champion_ids:
            spec = self._icon_spec("champion", cid)
            if spec and spec[1] not in seen_urls and spec[1] not in self._failed_icons and not (spec[0].exists() and spec[0].stat().st_size > 0):
                tasks.append(spec)
                seen_urls.add(spec[1])
        for iid in item_ids:
            spec = self._icon_spec("item", iid)
            if spec and spec[1] not in seen_urls and spec[1] not in self._failed_icons and not (spec[0].exists() and spec[0].stat().st_size > 0):
                tasks.append(spec)
                seen_urls.add(spec[1])
        for rid in (rune_ids or []):
            spec = self._icon_spec("rune", rid)
            if spec and spec[1] not in seen_urls and spec[1] not in self._failed_icons and not (spec[0].exists() and spec[0].stat().st_size > 0):
                tasks.append(spec)
                seen_urls.add(spec[1])

        if not tasks:
            return

        def _fetch_one(spec_item: tuple[Path, str]) -> Optional[Path]:
            res = self._ensure_icon(spec_item[0], spec_item[1], True)
            if res is None:
                self._failed_icons.add(spec_item[1])
            return res

        def _worker() -> None:
            with ThreadPoolExecutor(max_workers=8) as pool:
                results = list(pool.map(_fetch_one, tasks))
            downloaded = sum(1 for r in results if r is not None)
            if downloaded > 0 and on_done:
                on_done()

        threading.Thread(target=_worker, daemon=True).start()
