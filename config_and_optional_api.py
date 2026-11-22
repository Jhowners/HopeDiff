"""User preferences persistence plus optional Riot API / LLM Coach integrations."""

from __future__ import annotations

import json
import urllib.error
import urllib.parse
import urllib.request
from collections import Counter
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Dict, List, Optional, Tuple


@dataclass
class OverlaySettings:
    preferred_role: str = "MID"
    preferred_champions: List[str] = field(default_factory=list)
    include_hard_champs: bool = True
    opacity: float = 0.93
    always_on_top: bool = True
    hotkey: str = "F8"
    language: str = "en_US"
    riot_api_key: str = ""
    riot_region: str = "na1"  # na1, euw1, kr, br1, etc.
    llm_api_key: str = ""
    llm_provider: str = "gemini"  # gemini or openai


REGION_ROUTING = {
    "na1": "americas",
    "br1": "americas",
    "la1": "americas",
    "la2": "americas",
    "oc1": "sea",
    "euw1": "europe",
    "eun1": "europe",
    "tr1": "europe",
    "ru": "europe",
    "kr": "asia",
    "jp1": "asia",
}


class SettingsManager:
    def __init__(self, path: Optional[Path] = None) -> None:
        base = Path(__file__).resolve().parent
        self.path = path or (base / "settings.json")

    def load(self) -> OverlaySettings:
        if not self.path.exists():
            return OverlaySettings()
        try:
            raw = json.loads(self.path.read_text(encoding="utf-8"))
            defaults = asdict(OverlaySettings())
            defaults.update({k: v for k, v in raw.items() if k in defaults})
            if str(defaults.get("hotkey", "")).upper() == "F9":
                defaults["hotkey"] = "F8"
            return OverlaySettings(**defaults)
        except Exception:
            return OverlaySettings()

    def save(self, settings: OverlaySettings) -> None:
        self.path.write_text(json.dumps(asdict(settings), indent=2), encoding="utf-8")


def fetch_challenger_build_sample(
    riot_api_key: str,
    region: str,
    champ_id: str,
    sample_players: int = 8,
) -> Tuple[bool, Dict[str, object]]:
    """Optional: Query Riot Official API Challenger matches for live high-MMR item frequencies."""
    key = riot_api_key.strip()
    if not key:
        return False, {"error": "No Riot API key configured."}

    platform = region.lower().strip() or "na1"
    routing = REGION_ROUTING.get(platform, "americas")
    headers = {"X-Riot-Token": key, "User-Agent": "LoLCoachOverlay/1.0"}

    try:
        league_url = (
            f"https://{platform}.api.riotgames.com/lol/league/v4/challengerleagues/by-queue/RANKED_SOLO_5x5"
        )
        req = urllib.request.Request(league_url, headers=headers)
        with urllib.request.urlopen(req, timeout=8) as resp:
            league = json.loads(resp.read().decode("utf-8"))

        entries = sorted(
            league.get("entries", []),
            key=lambda e: int(e.get("leaguePoints", 0)),
            reverse=True,
        )[:sample_players]

        item_counts: Counter[int] = Counter()
        matches_found = 0
        wins = 0
        seen_matches = set()

        for entry in entries:
            puuid = entry.get("puuid")
            if not puuid:
                continue
            mids_url = (
                f"https://{routing}.api.riotgames.com/lol/match/v5/matches/by-puuid/"
                f"{urllib.parse.quote(puuid)}/ids?queue=420&start=0&count=5"
            )
            mreq = urllib.request.Request(mids_url, headers=headers)
            with urllib.request.urlopen(mreq, timeout=8) as mresp:
                mids = json.loads(mresp.read().decode("utf-8"))

            for mid in mids[:3]:
                if mid in seen_matches:
                    continue
                seen_matches.add(mid)
                m_url = f"https://{routing}.api.riotgames.com/lol/match/v5/matches/{mid}"
                dreq = urllib.request.Request(m_url, headers=headers)
                with urllib.request.urlopen(dreq, timeout=8) as dresp:
                    mdata = json.loads(dresp.read().decode("utf-8"))
                for part in mdata.get("info", {}).get("participants", []):
                    if part.get("championName", "").lower() == champ_id.lower():
                        matches_found += 1
                        if part.get("win"):
                            wins += 1
                        for slot in range(6):
                            iid = int(part.get(f"item{slot}", 0) or 0)
                            if iid > 0:
                                item_counts[iid] += 1

        return True, {
            "matches": matches_found,
            "wins": wins,
            "top_items": item_counts.most_common(8),
        }
    except urllib.error.HTTPError as exc:
        return False, {"error": f"Riot API HTTP {exc.code} (check key expiration or rate limit)."}
    except Exception as exc:
        return False, {"error": f"Riot API error: {exc}"}


def ask_optional_ai_coach(
    provider: str,
    api_key: str,
    question: str,
    match_context: str,
) -> Tuple[bool, str]:
    """Optional: Ask Gemini or OpenAI-compatible API a matchup/macro question."""
    key = api_key.strip()
    if not key:
        return False, "No AI API key configured in Settings."

    system_prompt = (
        "You are a Challenger League of Legends coach. Give concise, actionable, high-MMR advice "
        "(lane wave management, power spikes, item pivots, and objective macro) for the exact match state."
    )
    user_prompt = f"Match Context:\n{match_context}\n\nPlayer Question: {question}"

    try:
        if provider == "gemini":
            url = (
                "https://generativelanguage.googleapis.com/v1beta/models/"
                f"gemini-2.5-flash:generateContent?key={urllib.parse.quote(key)}"
            )
            payload = {
                "contents": [
                    {"parts": [{"text": f"{system_prompt}\n\n{user_prompt}"}]}
                ]
            }
            req = urllib.request.Request(
                url,
                data=json.dumps(payload).encode("utf-8"),
                headers={"Content-Type": "application/json"},
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=15) as resp:
                data = json.loads(resp.read().decode("utf-8"))
            text = data["candidates"][0]["content"]["parts"][0]["text"]
            return True, text.strip()
        else:
            url = "https://api.openai.com/v1/chat/completions"
            payload = {
                "model": "gpt-4o-mini",
                "messages": [
                    {"role": "system", "content": system_prompt},
                    {"role": "user", "content": user_prompt},
                ],
                "temperature": 0.4,
            }
            req = urllib.request.Request(
                url,
                data=json.dumps(payload).encode("utf-8"),
                headers={
                    "Content-Type": "application/json",
                    "Authorization": f"Bearer {key}",
                },
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=15) as resp:
                data = json.loads(resp.read().decode("utf-8"))
            text = data["choices"][0]["message"]["content"]
            return True, text.strip()
    except Exception as exc:
        return False, f"AI Coach request failed: {exc}"
