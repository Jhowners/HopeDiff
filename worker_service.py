"""Dedicated persistent background threads for Riot local polling and off-UI-thread coaching compute."""

from __future__ import annotations

import threading
import time
from dataclasses import dataclass
from typing import Callable, List, Optional, Sequence, Tuple

from ddragon_service import DataDragonService
from draft_advisor import (
    AdaptiveBuildGuide,
    CoachActionPlan,
    DraftHealthReport,
    PickRecommendation,
    analyze_draft_health,
    build_adaptive_guide,
    generate_coach_plan,
    recommend_picks,
)
from lcu_live_service import ChampSelectState, LiveGameState, RiotLocalService
from meta_sync_service import MetaHeroEntry, MetaSyncService


@dataclass
class ComputeRequest:
    request_id: int
    my_role: str
    my_champ: Optional[str]
    allies: Tuple[str, ...]
    enemies: Tuple[str, ...]
    bans: Tuple[str, ...]
    preferred_champs: Tuple[str, ...]
    include_hard_champs: bool
    live_game: LiveGameState
    meta_role_filter: str
    meta_changed_only: bool
    compute_picks: bool
    compute_meta: bool
    compute_guide: bool
    compute_coach: bool
    jg_start_side: str = "AUTO"


@dataclass
class ComputeResult:
    request_id: int
    recs: Optional[List[PickRecommendation]] = None
    draft_health: Optional[DraftHealthReport] = None
    guide: Optional[AdaptiveBuildGuide] = None
    plan: Optional[CoachActionPlan] = None
    meta_list: Optional[List[MetaHeroEntry]] = None


class LocalPollerWorker:
    """Single persistent daemon thread polling LCU Champ Select and Live Client Data."""

    def __init__(
        self,
        riot_local: RiotLocalService,
        on_poll: Callable[[LiveGameState, ChampSelectState, bool], None],
        interval_sec: float = 2.5,
    ) -> None:
        self.riot_local = riot_local
        self.on_poll = on_poll
        self.interval_sec = interval_sec
        self._stop_event = threading.Event()
        self._thread: Optional[threading.Thread] = None

    def start(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._stop_event.clear()
        self._thread = threading.Thread(target=self._run, name="ApexLocalPoller", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop_event.set()

    def _run(self) -> None:
        while not self._stop_event.is_set():
            try:
                live = self.riot_local.get_live_game_state()
                cs = ChampSelectState(active=False)
                lcu_ok = False
                if not live.active:
                    cs = self.riot_local.get_champ_select_state()
                    if cs.active:
                        lcu_ok = True
                    else:
                        lcu_ok = self.riot_local.is_lcu_connected()
                if not self._stop_event.is_set():
                    self.on_poll(live, cs, lcu_ok)
            except Exception:
                pass
            self._stop_event.wait(self.interval_sec)


class CoachComputeWorker:
    """Single persistent daemon thread that runs all draft, meta, build, and coach calculations off the UI thread."""

    def __init__(
        self,
        ddragon: DataDragonService,
        meta_sync: MetaSyncService,
        on_result: Callable[[ComputeResult], None],
    ) -> None:
        self.ddragon = ddragon
        self.meta_sync = meta_sync
        self.on_result = on_result
        self._cond = threading.Condition()
        self._pending: Optional[ComputeRequest] = None
        self._stop = False
        self._thread: Optional[threading.Thread] = None

    def start(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._stop = False
        self._thread = threading.Thread(target=self._run, name="ApexComputeWorker", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        with self._cond:
            self._stop = True
            self._cond.notify_all()

    def submit(self, req: ComputeRequest) -> None:
        """Queue the latest request, coalescing any older unstarted request."""
        with self._cond:
            self._pending = req
            self._cond.notify()

    def _run(self) -> None:
        while True:
            with self._cond:
                while self._pending is None and not self._stop:
                    self._cond.wait()
                if self._stop:
                    return
                req = self._pending
                self._pending = None

            if req is None:
                continue

            try:
                res = self._process(req)
                with self._cond:
                    stopped = self._stop
                    superseded = self._pending is not None
                if not stopped and not superseded:
                    self.on_result(res)
            except Exception:
                pass

    def _process(self, req: ComputeRequest) -> ComputeResult:
        recs: Optional[List[PickRecommendation]] = None
        health: Optional[DraftHealthReport] = None
        if req.compute_picks:
            recs = recommend_picks(
                self.ddragon,
                my_role=req.my_role,
                allies=req.allies,
                enemies=req.enemies,
                bans=req.bans,
                preferred_champs=req.preferred_champs,
                include_hard_champs=req.include_hard_champs,
                limit=6,
                meta_sync=self.meta_sync,
            )
            full_allies = list(req.allies)
            if req.my_champ and req.my_champ not in full_allies:
                full_allies.append(req.my_champ)
            health = analyze_draft_health(full_allies, req.enemies, lang=self.ddragon.locale)

        target_champ = req.my_champ or (recs[0].champ_id if recs else "Ahri")

        guide: Optional[AdaptiveBuildGuide] = None
        if req.compute_guide:
            guide = build_adaptive_guide(
                self.ddragon,
                champ_id=target_champ,
                role=req.my_role,
                allies=req.allies,
                enemies=req.enemies,
                live_game=req.live_game,
            )

        plan: Optional[CoachActionPlan] = None
        if req.compute_coach:
            nb_id = guide.next_buy_id if guide else None
            plan = generate_coach_plan(
                self.ddragon,
                champ_id=target_champ,
                role=req.my_role,
                allies=req.allies,
                enemies=req.enemies,
                live_game=req.live_game,
                next_buy_id=nb_id,
                jg_start_side=req.jg_start_side,
            )

        meta_list: Optional[List[MetaHeroEntry]] = None
        if req.compute_meta:
            meta_list = self.meta_sync.get_meta_tier_list(
                self.ddragon,
                role=req.meta_role_filter,
                only_changed=req.meta_changed_only,
                lang=self.ddragon.locale,
            )[:15]

        return ComputeResult(
            request_id=req.request_id,
            recs=recs,
            draft_health=health,
            guide=guide,
            plan=plan,
            meta_list=meta_list,
        )
