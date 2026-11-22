"""Frameless always-on-top High-MMR League of Legends Coach Overlay (CustomTkinter)."""

from __future__ import annotations

import threading
import tkinter as tk
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional

import customtkinter as ctk
from PIL import Image

from config_and_optional_api import (
    OverlaySettings,
    SettingsManager,
    ask_optional_ai_coach,
    fetch_challenger_build_sample,
)
from ddragon_service import DataDragonService
from draft_advisor import (
    AdaptiveBuildGuide,
    CoachActionPlan,
    DraftHealthReport,
    PickRecommendation,
    compute_jungle_radar,
    compute_lane_diff_and_scanners,
    compute_live_callouts,
    compute_upcoming_hints,
)
from i18n import LANGUAGE_CODES_BY_LABEL, SUPPORTED_LANGUAGES, tr, tr_coach
from knowledge_base import get_champion_profile
from lcu_live_service import ChampSelectState, LiveGameState, RiotLocalService
from meta_sync_service import MetaHeroEntry, MetaSyncService
from win32_overlay import (
    AVAILABLE_HOTKEYS,
    HotkeyPoller,
    apply_overlay_styles,
    enforce_topmost,
    ensure_topmost_if_needed,
    set_below_normal_priority,
)
from worker_service import (
    CoachComputeWorker,
    ComputeRequest,
    ComputeResult,
    LocalPollerWorker,
)

# Luminous Hextech Esports Palette (High Contrast)
BG_DARK = "#060910"
BG_PANEL = "#0C121E"
BG_CARD = "#121C2E"
BG_CARD_ALT = "#1A2942"
BORDER_SUBTLE = "#223452"
GOLD = "#D4A438"
GOLD_BRIGHT = "#F5CE6B"
CYAN = "#00E5D1"
TEXT_PRIMARY = "#F5EFE6"
TEXT_MUTED = "#94A3B8"
GREEN = "#2EE58A"
RED = "#FF5A67"
AMBER = "#FFB020"

ROLES = ["TOP", "JUNGLE", "MID", "ADC", "SUPPORT"]


class ChampionPickerDialog(ctk.CTkToplevel):
    """Fast searchable champion selector modal."""

    def __init__(
        self,
        parent: tk.Misc,
        ddragon: DataDragonService,
        title_text: str,
        on_select: Callable[[Optional[str]], None],
        allow_clear: bool = True,
        lang: str = "en_US",
    ) -> None:
        super().__init__(parent)
        self.ddragon = ddragon
        self.on_select = on_select
        self.title(title_text)
        self.geometry("390x470")
        self.configure(fg_color=BG_DARK)
        self.attributes("-topmost", True)
        self.transient(parent)
        self.grab_set()

        header = ctk.CTkFrame(self, fg_color=BG_PANEL, corner_radius=0)
        header.pack(fill="x", padx=0, pady=0)
        ctk.CTkLabel(
            header, text=title_text, font=("Segoe UI", 14, "bold"), text_color=GOLD_BRIGHT
        ).pack(side="left", padx=12, pady=10)
        if allow_clear:
            ctk.CTkButton(
                header,
                text=tr(lang, "clear_slot"),
                width=84,
                height=26,
                fg_color="#334155",
                hover_color="#475569",
                command=self._clear,
            ).pack(side="right", padx=10, pady=8)

        self.search_var = tk.StringVar()
        self.search_var.trace_add("write", lambda *_: self._render_list())
        self.entry = ctk.CTkEntry(
            self,
            textvariable=self.search_var,
            placeholder_text=tr(lang, "search_champ"),
            fg_color=BG_CARD,
            border_color=GOLD,
            text_color=TEXT_PRIMARY,
            height=34,
        )
        self.entry.pack(fill="x", padx=12, pady=(10, 8))
        self.entry.focus_set()

        self.scroll = ctk.CTkScrollableFrame(self, fg_color=BG_PANEL)
        self.scroll.pack(fill="both", expand=True, padx=12, pady=(0, 12))

        self._picker_icons: List[ctk.CTkImage] = []
        self._render_list()

    def _clear(self) -> None:
        self.on_select(None)
        self.destroy()

    def _pick(self, cid: str) -> None:
        self.on_select(cid)
        self.destroy()

    def _render_list(self) -> None:
        for w in self.scroll.winfo_children():
            w.destroy()
        self._picker_icons.clear()
        q = self.search_var.get().strip().lower()
        all_ids = self.ddragon.get_all_champion_ids()
        matches = []
        for cid in all_ids:
            name = self.ddragon.get_champion_name(cid)
            if not q or q in name.lower() or q in cid.lower():
                matches.append((cid, name))

        for cid, name in matches[:45]:
            prof = get_champion_profile(cid)
            pil = self.ddragon.load_pil_icon("champion", cid, size=(24, 24), allow_download=False)
            cimg = ctk.CTkImage(light_image=pil, dark_image=pil, size=(24, 24)) if pil else None
            if cimg:
                self._picker_icons.append(cimg)
            tier_tag = "★ S+" if prof.tier == "S+" else prof.tier
            row = ctk.CTkButton(
                self.scroll,
                image=cimg,
                compound="left",
                text=f" {name}   [{', '.join(prof.roles)} • {tier_tag}]",
                anchor="w",
                height=34,
                fg_color=BG_CARD,
                hover_color=BG_CARD_ALT,
                border_width=1,
                border_color=GOLD if prof.tier == "S+" else BORDER_SUBTLE,
                text_color=GOLD_BRIGHT if prof.tier == "S+" else TEXT_PRIMARY,
                font=("Segoe UI", 12, "bold" if prof.tier in ("S+", "S") else "normal"),
                command=lambda c=cid: self._pick(c),
            )
            row.pack(fill="x", pady=2)


class LoLCoachOverlayApp(ctk.CTk):
    """Main overlay application window."""

    def __init__(self) -> None:
        super().__init__()
        ctk.set_appearance_mode("dark")

        self.settings_mgr = SettingsManager()
        self.settings: OverlaySettings = self.settings_mgr.load()
        self.ddragon = DataDragonService()
        self.riot_local = RiotLocalService()
        self.meta_sync = MetaSyncService()
        self._meta_role_filter = "ALL"
        self._meta_changed_only = False

        # Draft / Match State
        self.auto_sync = True
        self.my_role: str = self.settings.preferred_role or "MID"
        self.my_champ: Optional[str] = None
        self.allies: List[Optional[str]] = [None, None, None, None]
        self.enemies: List[Optional[str]] = [None, None, None, None, None]
        self.bans: List[str] = []

        self.champ_select_state = ChampSelectState()
        self.live_game_state = LiveGameState()
        self.sync_mode_text = "MANUAL DRAFT"
        self._last_sync_signature = ""

        # UI State
        self.is_compact = False
        self.is_hidden = False
        self.is_click_through = False
        self.hotkey_poller = HotkeyPoller()
        self._normal_geometry = "540x760+40+40"
        self._drag_x = 0
        self._drag_y = 0
        self._tk_images: Dict[str, ctk.CTkImage] = {}
        self._current_guide: Optional[AdaptiveBuildGuide] = None
        self._current_plan: Optional[CoachActionPlan] = None
        self._cached_recs: List[PickRecommendation] = []
        self._draft_health: Optional[DraftHealthReport] = None
        self._cached_meta_list: List[MetaHeroEntry] = []
        self._active_tab = "Picks"
        self._dirty_tabs: Dict[str, bool] = {"Picks": True, "Meta": True, "Build": True, "Coach": True}
        self._tab_sigs: Dict[str, str] = {"Picks": "", "Meta": "", "Build": "", "Coach": ""}
        self._next_buy_lbl: Optional[ctk.CTkLabel] = None
        self._next_buy_bar: Optional[ctk.CTkProgressBar] = None
        self._next_buy_card: Optional[ctk.CTkFrame] = None
        self._coach_pace_lbl: Optional[ctk.CTkLabel] = None
        self._coach_pace_bar: Optional[ctk.CTkProgressBar] = None
        self._coach_obj_lbl: Optional[ctk.CTkLabel] = None
        self._coach_recall_lbl: Optional[ctk.CTkLabel] = None
        self._coach_carry_lbl: Optional[ctk.CTkLabel] = None
        self._coach_threat_lbl: Optional[ctk.CTkLabel] = None
        self._coach_disc_lbl: Optional[ctk.CTkLabel] = None
        self._coach_upcoming_lbl: Optional[ctk.CTkLabel] = None
        self._coach_diff_lbl: Optional[ctk.CTkLabel] = None
        self._coach_scan_lbl: Optional[ctk.CTkLabel] = None
        self._coach_jg_risk_lbl: Optional[ctk.CTkLabel] = None
        self._coach_jg_head_lbl: Optional[ctk.CTkLabel] = None
        self._coach_jg_pred_lbl: Optional[ctk.CTkLabel] = None
        self._jg_start_side = "AUTO"
        self._icon_refresh_scheduled = False
        self._compute_req_id = 0
        self._is_hovered = False
        self._pending_rebuild_on_leave = False
        self._label_cache: Dict[int, str] = {}
        self._last_hint_text = ""

        # Background Worker Threads (off-UI-thread compute + single persistent local poller)
        self._compute_worker = CoachComputeWorker(
            self.ddragon,
            self.meta_sync,
            on_result=lambda res: self.after(0, lambda r=res: self._on_compute_result(r)),
        )
        self._poller_worker = LocalPollerWorker(
            self.riot_local,
            on_poll=lambda live, cs, ok: self.after(0, lambda l=live, c=cs, o=ok: self._apply_local_poll(l, c, o)),
            interval_sec=3.0,
        )

        # Configure frameless always-on-top window
        set_below_normal_priority()
        self.title("Apex Coach — High-MMR LoL Overlay")
        self.geometry(self._normal_geometry)
        self.minsize(420, 42)
        self.configure(fg_color=BG_DARK)
        self.overrideredirect(True)
        self.attributes("-topmost", self.settings.always_on_top)
        self.attributes("-alpha", self.settings.opacity)

        self._build_ui()
        self.after(100, self._init_win32_overlay)
        self._register_hotkey()
        self._start_background_init()

    def _t(self, key: str, **kwargs: object) -> str:
        return tr(self.settings.language, key, **kwargs)

    # ------------------------------------------------------------------
    # UI Construction
    # ------------------------------------------------------------------
    def _build_ui(self) -> None:
        # Outer border frame
        self.root_frame = ctk.CTkFrame(
            self, fg_color=BG_DARK, border_width=1, border_color=GOLD, corner_radius=10
        )
        self.root_frame.pack(fill="both", expand=True)

        # 1. Draggable Title Bar
        self.title_bar = ctk.CTkFrame(
            self.root_frame, fg_color=BG_PANEL, height=38, corner_radius=8
        )
        self.title_bar.pack(fill="x", padx=4, pady=(4, 2))
        self.title_bar.pack_propagate(False)

        self.title_bar.bind("<Button-1>", self._start_drag)
        self.title_bar.bind("<B1-Motion>", self._on_drag)

        self.title_lbl = ctk.CTkLabel(
            self.title_bar,
            text=self._t("app_title"),
            font=("Segoe UI", 12, "bold"),
            text_color=GOLD_BRIGHT,
        )
        self.title_lbl.pack(side="left", padx=(10, 6))
        self.title_lbl.bind("<Button-1>", self._start_drag)
        self.title_lbl.bind("<B1-Motion>", self._on_drag)

        self.status_pill = ctk.CTkLabel(
            self.title_bar,
            text=self._t("loading_data"),
            font=("Segoe UI", 10, "bold"),
            fg_color="#172235",
            text_color=CYAN,
            corner_radius=6,
            width=126,
            padx=6,
            pady=2,
        )
        self.status_pill.pack(side="left", padx=4)

        # Window Controls
        ctk.CTkButton(
            self.title_bar,
            text="✕",
            width=26,
            height=24,
            fg_color="transparent",
            hover_color="#7F1D1D",
            text_color=TEXT_MUTED,
            command=self._quit_app,
        ).pack(side="right", padx=(2, 6))

        self.compact_btn = ctk.CTkButton(
            self.title_bar,
            text="—",
            width=26,
            height=24,
            fg_color="#1E293B",
            hover_color="#334155",
            text_color=TEXT_PRIMARY,
            command=self._toggle_compact,
        )
        self.compact_btn.pack(side="right", padx=2)

        self.pin_btn = ctk.CTkButton(
            self.title_bar,
            text=self._t("pin") if self.settings.always_on_top else self._t("unpin"),
            width=44,
            height=24,
            font=("Segoe UI", 10, "bold"),
            fg_color="#1E3A5F" if self.settings.always_on_top else "#1E293B",
            hover_color="#2563EB",
            command=self._toggle_topmost,
        )
        self.pin_btn.pack(side="right", padx=2)

        self.lang_pill_btn = ctk.CTkButton(
            self.title_bar,
            text=self.settings.language.split("_")[0].upper(),
            width=32,
            height=24,
            font=("Segoe UI", 10, "bold"),
            fg_color="#1B2840",
            hover_color="#2A3E63",
            text_color=GOLD_BRIGHT,
            command=self._cycle_language,
        )
        self.lang_pill_btn.pack(side="right", padx=2)

        self.hotkey_hint = ctk.CTkLabel(
            self.title_bar,
            text=self._t("hide_hint", hk=self.settings.hotkey),
            font=("Segoe UI", 9),
            text_color=TEXT_MUTED,
        )
        self.hotkey_hint.pack(side="right", padx=4)

        # Compact summary label (shown only in compact mode)
        self.compact_bar = ctk.CTkFrame(self.root_frame, fg_color=BG_PANEL, corner_radius=6)
        self.compact_lbl = ctk.CTkLabel(
            self.compact_bar,
            text=self._t("ready"),
            font=("Segoe UI", 11),
            text_color=TEXT_PRIMARY,
            anchor="w",
        )
        self.compact_lbl.pack(fill="x", padx=10, pady=4)

        # Main Body Container (hidden during compact mode)
        self.body_frame = ctk.CTkFrame(self.root_frame, fg_color="transparent")
        self.body_frame.pack(fill="both", expand=True, padx=6, pady=(2, 6))

        # Hover-to-Pause reading lock so text never jumps under the user's cursor
        self.root_frame.bind("<Enter>", self._on_hover_enter)
        self.root_frame.bind("<Leave>", self._on_hover_leave)

        # 2. Draft & Match Strip
        self._build_draft_strip()

        # 2b. Always-Visible Calm Live Predictive Hint Banner
        self.live_hint_bar = ctk.CTkFrame(
            self.body_frame, fg_color="#0D192B", border_width=1, border_color=BORDER_SUBTLE, corner_radius=6
        )
        self.live_hint_bar.pack(fill="x", pady=(4, 0))
        self.live_hint_lbl = ctk.CTkLabel(
            self.live_hint_bar,
            text=self._t("live_hint_idle"),
            font=("Segoe UI", 10, "bold"),
            text_color=CYAN,
            anchor="w",
            wraplength=490,
            justify="left",
        )
        self.live_hint_lbl.pack(fill="x", padx=8, pady=4)

        # 3. Navigation Tabs
        nav_frame = ctk.CTkFrame(self.body_frame, fg_color=BG_PANEL, corner_radius=8)
        nav_frame.pack(fill="x", pady=(6, 4))

        self.tab_buttons: Dict[str, ctk.CTkButton] = {}
        tabs = [
            ("Picks", self._t("tab_picks")),
            ("Meta", self._t("tab_meta")),
            ("Build", self._t("tab_build")),
            ("Coach", self._t("tab_coach")),
            ("Settings", self._t("tab_settings")),
        ]
        for key, label in tabs:
            btn = ctk.CTkButton(
                nav_frame,
                text=label,
                height=30,
                font=("Segoe UI", 11, "bold"),
                corner_radius=6,
                command=lambda k=key: self._switch_tab(k),
            )
            btn.pack(side="left", fill="x", expand=True, padx=3, pady=3)
            self.tab_buttons[key] = btn

        # 4. Tab Content Host
        self.content_host = ctk.CTkFrame(self.body_frame, fg_color="transparent")
        self.content_host.pack(fill="both", expand=True)

        self.tab_frames: Dict[str, ctk.CTkFrame] = {}
        for key in ("Picks", "Meta", "Build", "Coach", "Settings"):
            f = ctk.CTkFrame(self.content_host, fg_color="transparent")
            self.tab_frames[key] = f

        self._build_picks_tab(self.tab_frames["Picks"])
        self._build_meta_tab(self.tab_frames["Meta"])
        self._build_build_tab(self.tab_frames["Build"])
        self._build_coach_tab(self.tab_frames["Coach"])
        self._build_settings_tab(self.tab_frames["Settings"])

        # Resize Grip in bottom right
        grip = ctk.CTkLabel(
            self.root_frame, text="◢", font=("Segoe UI", 10), text_color=GOLD, cursor="size_nw_se"
        )
        grip.place(relx=1.0, rely=1.0, anchor="se", x=-3, y=-1)
        grip.bind("<Button-1>", self._start_resize)
        grip.bind("<B1-Motion>", self._on_resize)

        self._switch_tab("Picks")

    def _build_draft_strip(self) -> None:
        strip = ctk.CTkFrame(
            self.body_frame, fg_color=BG_PANEL, border_width=1, border_color=BORDER_SUBTLE, corner_radius=8
        )
        strip.pack(fill="x", pady=(2, 0))

        # Top row: Role selector + Auto-Sync + Clear
        top_row = ctk.CTkFrame(strip, fg_color="transparent")
        top_row.pack(fill="x", padx=8, pady=(6, 4))

        self.role_seg = ctk.CTkSegmentedButton(
            top_row,
            values=ROLES,
            selected_color=GOLD,
            selected_hover_color=GOLD_BRIGHT,
            unselected_color=BG_CARD,
            text_color=TEXT_PRIMARY,
            font=("Segoe UI", 10, "bold"),
            height=26,
            command=self._on_role_change,
        )
        self.role_seg.set(self.my_role)
        self.role_seg.pack(side="left", fill="x", expand=True)

        self.auto_sync_var = tk.BooleanVar(value=True)
        self.auto_sync_chk = ctk.CTkCheckBox(
            top_row,
            text=self._t("autosync"),
            variable=self.auto_sync_var,
            font=("Segoe UI", 10),
            text_color=CYAN,
            checkbox_width=16,
            checkbox_height=16,
            command=self._on_autosync_toggle,
        )
        self.auto_sync_chk.pack(side="left", padx=(8, 4))

        self.reset_btn = ctk.CTkButton(
            top_row,
            text=self._t("reset"),
            width=54,
            height=24,
            font=("Segoe UI", 10),
            fg_color="#334155",
            hover_color="#475569",
            command=self._reset_manual_draft,
        )
        self.reset_btn.pack(side="right")

        # Bottom row: My Champ + 4 Allies vs 5 Enemies
        slots_row = ctk.CTkFrame(strip, fg_color="transparent")
        slots_row.pack(fill="x", padx=8, pady=(0, 7))

        # My Pick
        my_box = ctk.CTkFrame(slots_row, fg_color="transparent")
        my_box.pack(side="left", padx=(0, 6))
        self.you_lbl = ctk.CTkLabel(my_box, text=self._t("you"), font=("Segoe UI", 9, "bold"), text_color=GOLD_BRIGHT)
        self.you_lbl.pack()
        self.my_pick_btn = ctk.CTkButton(
            my_box,
            text=self._t("pick_btn"),
            width=46,
            height=38,
            font=("Segoe UI", 10, "bold"),
            fg_color=BG_CARD_ALT,
            border_width=1,
            border_color=GOLD,
            command=self._pick_my_champ,
        )
        self.my_pick_btn.pack()

        # Allies (4)
        ally_box = ctk.CTkFrame(slots_row, fg_color="transparent")
        ally_box.pack(side="left", padx=4)
        self.allies_lbl = ctk.CTkLabel(ally_box, text=self._t("allies"), font=("Segoe UI", 9, "bold"), text_color=CYAN)
        self.allies_lbl.pack(anchor="w")
        ally_btns_row = ctk.CTkFrame(ally_box, fg_color="transparent")
        ally_btns_row.pack()
        self.ally_btns: List[ctk.CTkButton] = []
        for idx in range(4):
            b = ctk.CTkButton(
                ally_btns_row,
                text="+",
                width=36,
                height=38,
                font=("Segoe UI", 11, "bold"),
                fg_color=BG_CARD,
                border_width=1,
                border_color=CYAN,
                command=lambda i=idx: self._pick_ally(i),
            )
            b.pack(side="left", padx=2)
            self.ally_btns.append(b)

        ctk.CTkLabel(slots_row, text="VS", font=("Segoe UI", 10, "bold"), text_color=RED).pack(
            side="left", padx=4, pady=(14, 0)
        )

        # Enemies (5)
        enemy_box = ctk.CTkFrame(slots_row, fg_color="transparent")
        enemy_box.pack(side="left", padx=4)
        self.enemies_lbl = ctk.CTkLabel(enemy_box, text=self._t("enemies"), font=("Segoe UI", 9, "bold"), text_color=RED)
        self.enemies_lbl.pack(anchor="w")
        enemy_btns_row = ctk.CTkFrame(enemy_box, fg_color="transparent")
        enemy_btns_row.pack()
        self.enemy_btns: List[ctk.CTkButton] = []
        for idx in range(5):
            b = ctk.CTkButton(
                enemy_btns_row,
                text="+",
                width=36,
                height=38,
                font=("Segoe UI", 11, "bold"),
                fg_color=BG_CARD,
                border_width=1,
                border_color=RED,
                command=lambda i=idx: self._pick_enemy(i),
            )
            b.pack(side="left", padx=2)
            self.enemy_btns.append(b)

    def _build_picks_tab(self, parent: ctk.CTkFrame) -> None:
        hdr = ctk.CTkFrame(parent, fg_color="transparent")
        hdr.pack(fill="x", pady=(2, 4))
        self.picks_summary_lbl = ctk.CTkLabel(
            hdr,
            text=self._t("picks_default_hdr"),
            font=("Segoe UI", 11, "bold"),
            text_color=TEXT_PRIMARY,
            anchor="w",
        )
        self.picks_summary_lbl.pack(side="left", padx=4)

        self.picks_scroll = ctk.CTkScrollableFrame(parent, fg_color=BG_PANEL, corner_radius=8)
        self.picks_scroll.pack(fill="both", expand=True)

    def _build_meta_tab(self, parent: ctk.CTkFrame) -> None:
        hdr = ctk.CTkFrame(parent, fg_color=BG_PANEL, corner_radius=8)
        hdr.pack(fill="x", pady=(2, 4))

        top_line = ctk.CTkFrame(hdr, fg_color="transparent")
        top_line.pack(fill="x", padx=8, pady=(6, 2))
        self.meta_sync_lbl = ctk.CTkLabel(
            top_line,
            text=self._t("meta_syncing"),
            font=("Segoe UI", 11, "bold"),
            text_color=CYAN,
            anchor="w",
        )
        self.meta_sync_lbl.pack(side="left", fill="x", expand=True)

        self.meta_sync_btn = ctk.CTkButton(
            top_line,
            text=self._t("sync_now"),
            width=78,
            height=24,
            font=("Segoe UI", 10, "bold"),
            fg_color="#1E3A5F",
            hover_color="#2563EB",
            command=lambda: self._sync_meta_async(force=True),
        )
        self.meta_sync_btn.pack(side="right")

        filter_line = ctk.CTkFrame(hdr, fg_color="transparent")
        filter_line.pack(fill="x", padx=8, pady=(2, 6))
        self.meta_role_seg = ctk.CTkSegmentedButton(
            filter_line,
            values=["ALL", *ROLES],
            selected_color=GOLD,
            selected_hover_color=GOLD_BRIGHT,
            unselected_color=BG_CARD,
            text_color=TEXT_PRIMARY,
            font=("Segoe UI", 10, "bold"),
            height=24,
            command=self._on_meta_filter_change,
        )
        self.meta_role_seg.set("ALL")
        self.meta_role_seg.pack(side="left", fill="x", expand=True)

        self.meta_changed_var = tk.BooleanVar(value=False)
        self.meta_changed_chk = ctk.CTkCheckBox(
            filter_line,
            text=self._t("patch_shifts_chk"),
            variable=self.meta_changed_var,
            font=("Segoe UI", 10),
            text_color=GOLD_BRIGHT,
            checkbox_width=16,
            checkbox_height=16,
            command=self._on_meta_changed_toggle,
        )
        self.meta_changed_chk.pack(side="right", padx=(8, 0))

        self.meta_scroll = ctk.CTkScrollableFrame(parent, fg_color=BG_PANEL, corner_radius=8)
        self.meta_scroll.pack(fill="both", expand=True)

    def _build_build_tab(self, parent: ctk.CTkFrame) -> None:
        self.build_scroll = ctk.CTkScrollableFrame(parent, fg_color=BG_PANEL, corner_radius=8)
        self.build_scroll.pack(fill="both", expand=True)

    def _build_coach_tab(self, parent: ctk.CTkFrame) -> None:
        self.coach_scroll = ctk.CTkScrollableFrame(parent, fg_color=BG_PANEL, corner_radius=8)
        self.coach_scroll.pack(fill="both", expand=True)

    def _build_settings_tab(self, parent: ctk.CTkFrame) -> None:
        scroll = ctk.CTkScrollableFrame(parent, fg_color=BG_PANEL, corner_radius=8)
        scroll.pack(fill="both", expand=True)

        # Patch, Language & Sync Card
        c1 = ctk.CTkFrame(scroll, fg_color=BG_CARD, corner_radius=8)
        c1.pack(fill="x", padx=8, pady=6)
        self.settings_data_hdr = ctk.CTkLabel(
            c1, text=self._t("settings_data"), font=("Segoe UI", 13, "bold"), text_color=GOLD_BRIGHT
        )
        self.settings_data_hdr.pack(anchor="w", padx=10, pady=(8, 4))

        lang_row = ctk.CTkFrame(c1, fg_color="transparent")
        lang_row.pack(fill="x", padx=10, pady=4)
        self.lang_lbl = ctk.CTkLabel(lang_row, text=self._t("language_lbl"), font=("Segoe UI", 11))
        self.lang_lbl.pack(side="left")
        self.lang_menu = ctk.CTkOptionMenu(
            lang_row,
            values=list(SUPPORTED_LANGUAGES.values()),
            width=155,
            height=26,
            command=self._on_language_menu_change,
        )
        self.lang_menu.set(SUPPORTED_LANGUAGES.get(self.settings.language, "English"))
        self.lang_menu.pack(side="right")

        self.patch_info_lbl = ctk.CTkLabel(
            c1, text=f"Patch: {self.ddragon.version}", font=("Segoe UI", 11), text_color=TEXT_PRIMARY
        )
        self.patch_info_lbl.pack(anchor="w", padx=10, pady=2)
        self.refresh_patch_btn = ctk.CTkButton(
            c1,
            text=self._t("refresh_patch"),
            height=30,
            fg_color="#1E3A5F",
            hover_color="#2563EB",
            command=self._force_refresh_ddragon,
        )
        self.refresh_patch_btn.pack(anchor="w", padx=10, pady=(4, 10))

        # Overlay Appearance & Gameplay Filters
        c2 = ctk.CTkFrame(scroll, fg_color=BG_CARD, corner_radius=8)
        c2.pack(fill="x", padx=8, pady=6)
        self.settings_ov_hdr = ctk.CTkLabel(
            c2, text=self._t("settings_overlay"), font=("Segoe UI", 13, "bold"), text_color=GOLD_BRIGHT
        )
        self.settings_ov_hdr.pack(anchor="w", padx=10, pady=(8, 4))

        op_row = ctk.CTkFrame(c2, fg_color="transparent")
        op_row.pack(fill="x", padx=10, pady=4)
        self.opacity_lbl = ctk.CTkLabel(op_row, text=self._t("opacity_lbl"), font=("Segoe UI", 11))
        self.opacity_lbl.pack(side="left")
        self.opacity_slider = ctk.CTkSlider(
            op_row, from_=0.55, to=1.0, number_of_steps=18, command=self._on_opacity_change
        )
        self.opacity_slider.set(self.settings.opacity)
        self.opacity_slider.pack(side="right", fill="x", expand=True, padx=(10, 0))

        hk_row = ctk.CTkFrame(c2, fg_color="transparent")
        hk_row.pack(fill="x", padx=10, pady=4)
        self.hotkey_lbl = ctk.CTkLabel(hk_row, text=self._t("hotkey_lbl"), font=("Segoe UI", 11))
        self.hotkey_lbl.pack(side="left")
        self.hotkey_menu = ctk.CTkOptionMenu(
            hk_row,
            values=AVAILABLE_HOTKEYS,
            width=130,
            height=26,
            command=self._on_hotkey_change,
        )
        if self.settings.hotkey in AVAILABLE_HOTKEYS:
            self.hotkey_menu.set(self.settings.hotkey)
        else:
            self.hotkey_menu.set("F8")
        self.hotkey_menu.pack(side="right")

        self.hard_champs_var = tk.BooleanVar(value=self.settings.include_hard_champs)
        self.hard_champs_chk = ctk.CTkCheckBox(
            c2,
            text=self._t("hard_champs_chk"),
            variable=self.hard_champs_var,
            font=("Segoe UI", 11),
            command=self._save_preferences,
        )
        self.hard_champs_chk.pack(anchor="w", padx=10, pady=6)

        pref_row = ctk.CTkFrame(c2, fg_color="transparent")
        pref_row.pack(fill="x", padx=10, pady=(2, 10))
        pool_txt = ", ".join(self.settings.preferred_champions) or self._t("none_set")
        self.pref_champs_lbl = ctk.CTkLabel(
            pref_row,
            text=self._t("comfort_lbl", list=pool_txt),
            font=("Segoe UI", 11),
            text_color=TEXT_MUTED,
            wraplength=340,
            justify="left",
        )
        self.pref_champs_lbl.pack(side="left", fill="x", expand=True)
        self.add_comfort_btn = ctk.CTkButton(
            pref_row, text=self._t("add_btn"), width=64, height=26, command=self._add_comfort_champ
        )
        self.add_comfort_btn.pack(side="right", padx=4)
        self.clear_comfort_btn = ctk.CTkButton(
            pref_row, text=self._t("clear_btn"), width=58, height=26, fg_color="#334155", command=self._clear_comfort_champs
        )
        self.clear_comfort_btn.pack(side="right")

        # Optional Riot API & AI Coach Keys
        c3 = ctk.CTkFrame(scroll, fg_color=BG_CARD, corner_radius=8)
        c3.pack(fill="x", padx=8, pady=6)
        self.settings_api_hdr = ctk.CTkLabel(
            c3, text=self._t("settings_apis"), font=("Segoe UI", 13, "bold"), text_color=GOLD_BRIGHT
        )
        self.settings_api_hdr.pack(anchor="w", padx=10, pady=(8, 4))
        self.api_sub_lbl = ctk.CTkLabel(
            c3,
            text=self._t("api_sub"),
            font=("Segoe UI", 10),
            text_color=TEXT_MUTED,
            wraplength=440,
            justify="left",
        )
        self.api_sub_lbl.pack(anchor="w", padx=10, pady=(0, 6))

        self.riot_key_entry = ctk.CTkEntry(
            c3, placeholder_text=self._t("riot_key_ph"), show="*", height=30
        )
        if self.settings.riot_api_key:
            self.riot_key_entry.insert(0, self.settings.riot_api_key)
        self.riot_key_entry.pack(fill="x", padx=10, pady=3)

        reg_row = ctk.CTkFrame(c3, fg_color="transparent")
        reg_row.pack(fill="x", padx=10, pady=3)
        self.region_lbl = ctk.CTkLabel(reg_row, text=self._t("riot_region_lbl"), font=("Segoe UI", 11))
        self.region_lbl.pack(side="left")
        self.region_menu = ctk.CTkOptionMenu(
            reg_row,
            values=["na1", "euw1", "eun1", "kr", "br1", "la1", "la2", "oc1", "jp1"],
            width=110,
            height=28,
        )
        self.region_menu.set(self.settings.riot_region)
        self.region_menu.pack(side="left", padx=8)

        self.llm_provider_menu = ctk.CTkOptionMenu(
            reg_row, values=["gemini", "openai"], width=110, height=28
        )
        self.llm_provider_menu.set(self.settings.llm_provider)
        self.llm_provider_menu.pack(side="right")
        self.ai_prov_lbl = ctk.CTkLabel(reg_row, text=self._t("ai_provider_lbl"), font=("Segoe UI", 11))
        self.ai_prov_lbl.pack(side="right", padx=6)

        self.llm_key_entry = ctk.CTkEntry(
            c3, placeholder_text=self._t("ai_key_ph"), show="*", height=30
        )
        if self.settings.llm_api_key:
            self.llm_key_entry.insert(0, self.settings.llm_api_key)
        self.llm_key_entry.pack(fill="x", padx=10, pady=3)

        self.save_api_btn = ctk.CTkButton(
            c3,
            text=self._t("save_btn"),
            height=30,
            fg_color=GOLD,
            text_color="#090D16",
            font=("Segoe UI", 11, "bold"),
            command=self._save_preferences,
        )
        self.save_api_btn.pack(anchor="e", padx=10, pady=(6, 10))

    # ------------------------------------------------------------------
    # Window Drag / Resize / Hotkey / Compact
    # ------------------------------------------------------------------
    def _start_drag(self, event: tk.Event) -> None:
        self._drag_x = event.x_root - self.winfo_x()
        self._drag_y = event.y_root - self.winfo_y()

    def _on_drag(self, event: tk.Event) -> None:
        x = event.x_root - self._drag_x
        y = event.y_root - self._drag_y
        self.geometry(f"+{x}+{y}")

    def _start_resize(self, event: tk.Event) -> None:
        self._resize_start_x = event.x_root
        self._resize_start_y = event.y_root
        self._resize_w = self.winfo_width()
        self._resize_h = self.winfo_height()

    def _on_resize(self, event: tk.Event) -> None:
        if self.is_compact:
            return
        nw = max(460, self._resize_w + (event.x_root - self._resize_start_x))
        nh = max(520, self._resize_h + (event.y_root - self._resize_start_y))
        self.geometry(f"{nw}x{nh}")

    def _toggle_compact(self) -> None:
        self.is_compact = not self.is_compact
        if self.is_compact:
            self._normal_geometry = self.geometry()
            self.body_frame.pack_forget()
            self.compact_bar.pack(fill="x", padx=6, pady=(2, 6))
            self.compact_btn.configure(text="+")
            self.geometry(f"440x82+{self.winfo_x()}+{self.winfo_y()}")
        else:
            self.compact_bar.pack_forget()
            self.body_frame.pack(fill="both", expand=True, padx=6, pady=(2, 6))
            self.compact_btn.configure(text="—")
            self.geometry(self._normal_geometry)

    def _init_win32_overlay(self) -> None:
        try:
            apply_overlay_styles(
                self,
                topmost=self.settings.always_on_top,
                click_through=self.is_click_through,
            )
        except Exception:
            pass
        self._enforce_topmost_loop()

    def _enforce_topmost_loop(self) -> None:
        if self.settings.always_on_top and not self.is_hidden:
            try:
                ensure_topmost_if_needed(self)
            except Exception:
                pass
        self.after(2500, self._enforce_topmost_loop)

    def _toggle_topmost(self) -> None:
        self.settings.always_on_top = not self.settings.always_on_top
        self.attributes("-topmost", self.settings.always_on_top)
        try:
            enforce_topmost(self, topmost=self.settings.always_on_top, show=False)
        except Exception:
            pass
        self.pin_btn.configure(
            text=self._t("pin") if self.settings.always_on_top else self._t("unpin"),
            fg_color="#1E3A5F" if self.settings.always_on_top else "#1E293B",
        )
        self.settings_mgr.save(self.settings)

    def _register_hotkey(self) -> None:
        # Poll Windows GetAsyncKeyState every 100ms (reliable over Borderless games without hooks)
        self.after(100, self._poll_hotkeys)

    def _poll_hotkeys(self) -> None:
        try:
            if self.hotkey_poller.check_triggered(self.settings.hotkey):
                self._toggle_visibility()
            if self.hotkey_poller.check_triggered("F7"):
                self._toggle_click_through()
        except Exception:
            pass
        self.after(100, self._poll_hotkeys)

    def _toggle_click_through(self) -> None:
        self.is_click_through = not self.is_click_through
        try:
            apply_overlay_styles(
                self,
                topmost=self.settings.always_on_top,
                click_through=self.is_click_through,
            )
        except Exception:
            pass
        if self.is_click_through:
            self.hotkey_hint.configure(
                text=self._t("ghost_on"), text_color=AMBER
            )
        else:
            self.hotkey_hint.configure(
                text=self._t("hide_hint", hk=self.settings.hotkey),
                text_color=TEXT_MUTED,
            )

    def _on_hotkey_change(self, val: str) -> None:
        self.settings.hotkey = val
        self.settings_mgr.save(self.settings)
        if not self.is_click_through:
            self.hotkey_hint.configure(
                text=self._t("hide_hint", hk=self.settings.hotkey)
            )

    def _toggle_visibility(self) -> None:
        if self.is_hidden:
            self.deiconify()
            self.attributes("-topmost", self.settings.always_on_top)
            try:
                apply_overlay_styles(
                    self,
                    topmost=self.settings.always_on_top,
                    click_through=self.is_click_through,
                )
                enforce_topmost(self, topmost=self.settings.always_on_top, show=True)
            except Exception:
                pass
            self.is_hidden = False
        else:
            self.withdraw()
            self.is_hidden = True

    def _quit_app(self) -> None:
        try:
            self._poller_worker.stop()
            self._compute_worker.stop()
        except Exception:
            pass
        self.destroy()

    def _switch_tab(self, tab_key: str) -> None:
        self._active_tab = tab_key
        for k, frame in self.tab_frames.items():
            if k == tab_key:
                frame.pack(fill="both", expand=True)
                self.tab_buttons[k].configure(fg_color=GOLD, text_color="#090D16", hover_color=GOLD_BRIGHT)
            else:
                frame.pack_forget()
                self.tab_buttons[k].configure(fg_color="transparent", text_color=TEXT_MUTED, hover_color=BG_CARD)
        self._render_active_tab_if_dirty()

    def _cycle_language(self) -> None:
        order = list(SUPPORTED_LANGUAGES.keys())
        cur = self.settings.language if self.settings.language in order else "en_US"
        nxt = order[(order.index(cur) + 1) % len(order)]
        self._set_language(nxt)

    def _on_language_menu_change(self, label: str) -> None:
        code = LANGUAGE_CODES_BY_LABEL.get(label, "en_US")
        self._set_language(code)

    def _set_language(self, lang_code: str) -> None:
        if lang_code not in SUPPORTED_LANGUAGES:
            lang_code = "en_US"
        self.settings.language = lang_code
        self.settings_mgr.save(self.settings)
        self.lang_pill_btn.configure(text=lang_code.split("_")[0].upper())
        self.lang_menu.set(SUPPORTED_LANGUAGES[lang_code])
        self._apply_static_translations()
        self.status_pill.configure(text=self._t("loading_data"), text_color=AMBER)

        def _reload_locale() -> None:
            try:
                self.ddragon.load(force_refresh=False, locale=lang_code)
                self.after(0, self._on_locale_reloaded)
            except Exception:
                self.after(0, self._on_locale_reloaded)

        threading.Thread(target=_reload_locale, daemon=True).start()

    def _on_locale_reloaded(self) -> None:
        self.meta_sync.ensure_locale(self.settings.language)
        snap = self.meta_sync.snapshot
        self.status_pill.configure(text=self._t("patch_ready", ver=self.ddragon.version), text_color=CYAN)
        self.patch_info_lbl.configure(
            text=self._t("active_patch_lbl", ver=self.ddragon.version, patch=snap.patch_label)
        )
        # Invalidate all tab signatures so localized names and texts re-compute cleanly
        self._last_slots_sig = None
        self._tab_sigs = {k: "" for k in self._tab_sigs}
        self._dirty_tabs = {k: True for k in self._dirty_tabs}
        self._refresh_all_views()
        self._sync_meta_async(force=False)

    def _apply_static_translations(self) -> None:
        self.title_lbl.configure(text=self._t("app_title"))
        self.pin_btn.configure(text=self._t("pin") if self.settings.always_on_top else self._t("unpin"))
        if self.is_click_through:
            self.hotkey_hint.configure(text=self._t("ghost_on"))
        else:
            self.hotkey_hint.configure(text=self._t("hide_hint", hk=self.settings.hotkey))
        tab_keys = [
            ("Picks", "tab_picks"),
            ("Meta", "tab_meta"),
            ("Build", "tab_build"),
            ("Coach", "tab_coach"),
            ("Settings", "tab_settings"),
        ]
        for k, tk_key in tab_keys:
            if k in self.tab_buttons:
                self.tab_buttons[k].configure(text=self._t(tk_key))
        self.auto_sync_chk.configure(text=self._t("autosync"))
        self.reset_btn.configure(text=self._t("reset"))
        self.you_lbl.configure(text=self._t("you"))
        self.allies_lbl.configure(text=self._t("allies"))
        self.enemies_lbl.configure(text=self._t("enemies"))
        if not self.my_champ:
            self.my_pick_btn.configure(text=self._t("pick_btn"))
        self.meta_sync_btn.configure(text=self._t("sync_now"))
        self.meta_changed_chk.configure(text=self._t("patch_shifts_chk"))
        self.settings_data_hdr.configure(text=self._t("settings_data"))
        self.lang_lbl.configure(text=self._t("language_lbl"))
        self.refresh_patch_btn.configure(text=self._t("refresh_patch"))
        self.settings_ov_hdr.configure(text=self._t("settings_overlay"))
        self.opacity_lbl.configure(text=self._t("opacity_lbl"))
        self.hotkey_lbl.configure(text=self._t("hotkey_lbl"))
        self.hard_champs_chk.configure(text=self._t("hard_champs_chk"))
        pool_txt = ", ".join(self.settings.preferred_champions) or self._t("none_set")
        self.pref_champs_lbl.configure(text=self._t("comfort_lbl", list=pool_txt))
        self.add_comfort_btn.configure(text=self._t("add_btn"))
        self.clear_comfort_btn.configure(text=self._t("clear_btn"))
        self.settings_api_hdr.configure(text=self._t("settings_apis"))
        self.api_sub_lbl.configure(text=self._t("api_sub"))
        self.region_lbl.configure(text=self._t("riot_region_lbl"))
        self.ai_prov_lbl.configure(text=self._t("ai_provider_lbl"))
        self.riot_key_entry.configure(placeholder_text=self._t("riot_key_ph"))
        self.llm_key_entry.configure(placeholder_text=self._t("ai_key_ph"))
        self.save_api_btn.configure(text=self._t("save_btn"))
        self.meta_sync_lbl.configure(text=self._t("meta_syncing"))
        if not self.live_game_state.active:
            self._set_label_if_changed(self.live_hint_lbl, self._t("live_hint_idle"), text_color=CYAN)

    def _on_hover_enter(self, _event: tk.Event) -> None:
        if not self._is_hovered:
            self._is_hovered = True
            self.root_frame.configure(border_color=CYAN)

    def _on_hover_leave(self, _event: tk.Event) -> None:
        try:
            rx, ry = self.root_frame.winfo_rootx(), self.root_frame.winfo_rooty()
            rw, rh = self.root_frame.winfo_width(), self.root_frame.winfo_height()
            px, py = self.winfo_pointerx(), self.winfo_pointery()
            if rx <= px <= rx + rw and ry <= py <= ry + rh:
                return
        except Exception:
            pass
        self._is_hovered = False
        self.root_frame.configure(border_color=GOLD)
        if self._pending_rebuild_on_leave:
            self._pending_rebuild_on_leave = False
            self._render_active_tab_if_dirty()

    def _set_label_if_changed(self, lbl: Optional[ctk.CTkLabel], text: str, text_color: Optional[str] = None) -> None:
        if lbl is None:
            return
        try:
            if not lbl.winfo_exists():
                return
        except Exception:
            return
        cache_val = f"{text}||{text_color or ''}"
        if getattr(lbl, "_apex_txt_cache", None) == cache_val:
            return
        setattr(lbl, "_apex_txt_cache", cache_val)
        if text_color is not None:
            lbl.configure(text=text, text_color=text_color)
        else:
            lbl.configure(text=text)

    def _set_progress_if_changed(self, bar: Optional[ctk.CTkProgressBar], value: float, color: Optional[str] = None) -> None:
        if bar is None:
            return
        try:
            if not bar.winfo_exists():
                return
        except Exception:
            return
        clamped = round(max(0.0, min(1.0, float(value))), 2)
        cache_val = f"{clamped:.2f}||{color or ''}"
        if getattr(bar, "_apex_prog_cache", None) == cache_val:
            return
        setattr(bar, "_apex_prog_cache", cache_val)
        bar.set(clamped)
        if color is not None:
            bar.configure(progress_color=color)

    # ------------------------------------------------------------------
    # Background Initialization & Live Polling
    # ------------------------------------------------------------------
    def _start_background_init(self) -> None:
        def _init() -> None:
            try:
                ver = self.ddragon.load(force_refresh=False, locale=self.settings.language)
                self.after(0, lambda: self._on_ddragon_ready(ver))
            except Exception as exc:
                self.after(0, lambda e=exc: self.status_pill.configure(text=self._t("data_err", exc=e), text_color=RED))

        threading.Thread(target=_init, daemon=True).start()

    def _on_ddragon_ready(self, version: str) -> None:
        snap = self.meta_sync.snapshot
        self.patch_info_lbl.configure(text=self._t("active_patch_lbl", ver=version, patch=snap.patch_label))
        self.status_pill.configure(text=self._t("patch_ready", ver=version), text_color=CYAN)
        self._compute_worker.start()
        self._poller_worker.start()
        self._refresh_all_views()
        self._sync_meta_async(force=False)
        self.after(3 * 3600 * 1000, self._periodic_auto_update)

    def _periodic_auto_update(self) -> None:
        """Silently check for new patches and meta shifts every 3 hours."""
        def _work() -> None:
            try:
                ver = self.ddragon.load(force_refresh=True, locale=self.settings.language)
                self.meta_sync.sync_live_meta(
                    self.ddragon,
                    riot_api_key=self.settings.riot_api_key,
                    riot_region=self.settings.riot_region,
                    force=True,
                )
                self.after(0, lambda: self._on_meta_synced(ver))
            except Exception:
                pass

        threading.Thread(target=_work, daemon=True).start()
        self.after(3 * 3600 * 1000, self._periodic_auto_update)

    def _sync_meta_async(self, force: bool = False) -> None:
        self.meta_sync_lbl.configure(text=self._t("meta_syncing"), text_color=AMBER)
        prev_synced = self.meta_sync.snapshot.synced_at

        def _work() -> None:
            try:
                snap = self.meta_sync.sync_live_meta(
                    self.ddragon,
                    riot_api_key=self.settings.riot_api_key,
                    riot_region=self.settings.riot_region,
                    force=force,
                )
                self.after(0, lambda: self._on_meta_synced(self.ddragon.version, changed=(snap.synced_at != prev_synced)))
            except Exception as exc:
                self.after(
                    0,
                    lambda e=exc: self.meta_sync_lbl.configure(
                        text=self._t("cached_meta", exc=e), text_color=TEXT_MUTED
                    ),
                )

        threading.Thread(target=_work, daemon=True).start()

    def _on_meta_synced(self, version: str, changed: bool = True) -> None:
        snap = self.meta_sync.snapshot
        self.patch_info_lbl.configure(text=self._t("active_patch_lbl", ver=version, patch=snap.patch_label))
        self.meta_sync_lbl.configure(
            text=self._t("meta_updated", src=snap.source_summary, n=len(snap.champion_changes)),
            text_color=CYAN,
        )
        if changed:
            self._refresh_all_views()

    def _on_meta_filter_change(self, val: str) -> None:
        self._meta_role_filter = val
        self._refresh_all_views()

    def _on_meta_changed_toggle(self) -> None:
        self._meta_changed_only = bool(self.meta_changed_var.get())
        self._refresh_all_views()

    def _force_refresh_ddragon(self) -> None:
        self.patch_info_lbl.configure(text=self._t("loading_data"))

        def _work() -> None:
            try:
                ver = self.ddragon.load(force_refresh=True, locale=self.settings.language)
                self.after(0, lambda: self._on_ddragon_ready(ver))
            except Exception as exc:
                self.after(0, lambda e=exc: self.patch_info_lbl.configure(text=self._t("refresh_failed", exc=e)))

        threading.Thread(target=_work, daemon=True).start()

    def _apply_local_poll(
        self,
        live: LiveGameState,
        cs: ChampSelectState,
        lcu_ok: bool,
    ) -> None:
        self.live_game_state = live
        self.champ_select_state = cs

        if live.active:
            mins = int(live.game_time // 60)
            secs = (int(live.game_time % 60) // 5) * 5
            pill_txt = self._t("reading_paused") if self._is_hovered else self._t("live_status", mm=mins, ss=secs)
            pill_col = CYAN if self._is_hovered else GREEN
            self._set_label_if_changed(self.status_pill, pill_txt, text_color=pill_col)
            if self.auto_sync:
                self._sync_from_live_game(live)
        elif cs.active:
            self._set_label_if_changed(self.status_pill, self._t("cs_status", phase=cs.phase), text_color=GOLD_BRIGHT)
            if self.auto_sync:
                self._sync_from_champ_select(cs)
        elif lcu_ok:
            self._set_label_if_changed(self.status_pill, self._t("client_connected"), text_color=CYAN)
        else:
            self._set_label_if_changed(self.status_pill, self._t("manual_draft"), text_color=TEXT_MUTED)

    def _sync_from_champ_select(self, cs: ChampSelectState) -> None:
        ally_keys = tuple((m.get("champKey") or 0, m.get("hoverKey") or 0) for m in cs.allies)
        enemy_keys = tuple((m.get("champKey") or 0, m.get("hoverKey") or 0) for m in cs.enemies)
        sig = f"CS:{cs.my_role}:{cs.my_champ_key}:{cs.my_hover_key}:{ally_keys}:{enemy_keys}:{tuple(cs.bans)}"
        if sig == self._last_sync_signature:
            return
        self._last_sync_signature = sig

        if cs.my_role in ROLES and cs.my_role != self.my_role:
            self.my_role = cs.my_role
            self.role_seg.set(self.my_role)

        my_key = cs.my_champ_key or cs.my_hover_key
        my_cid = self.ddragon.resolve_champion_id(my_key)
        if my_cid:
            self.my_champ = my_cid

        ally_list: List[Optional[str]] = []
        for m in cs.allies:
            ck = m.get("champKey") or m.get("hoverKey") or 0
            cid = self.ddragon.resolve_champion_id(ck)
            if cid and cid != self.my_champ:
                ally_list.append(cid)
        while len(ally_list) < 4:
            ally_list.append(None)
        if any(ally_list):
            self.allies = ally_list[:4]

        enemy_list: List[Optional[str]] = []
        for m in cs.enemies:
            ck = m.get("champKey") or m.get("hoverKey") or 0
            cid = self.ddragon.resolve_champion_id(ck)
            if cid:
                enemy_list.append(cid)
        while len(enemy_list) < 5:
            enemy_list.append(None)
        if any(enemy_list):
            self.enemies = enemy_list[:5]

        self.bans = [
            b for b in (self.ddragon.resolve_champion_id(bk) for bk in cs.bans) if b
        ]
        self._refresh_all_views()

    def _live_phase_bucket(self, game_time: float) -> int:
        mins = game_time / 60.0
        if mins < 1.5:
            return 0
        if mins < 5.5:
            return 1
        if mins < 14.0:
            return 2
        if mins < 24.0:
            return 3
        return 4

    def _sync_from_live_game(self, live: LiveGameState) -> None:
        # Ignore potions, wards, and slot swaps so UI never refreshes unnecessarily during combat
        consumables_and_wards = {2003, 2010, 2031, 2033, 2055, 3340, 3363, 3364}
        major_items = tuple(
            sorted(
                iid
                for iid in live.my_items
                if iid not in consumables_and_wards and self.ddragon.get_item_gold(iid) >= 350
            )
        )
        fed_flags = tuple(
            (p.raw_champion_name or p.champion_name, p.kills >= 4 and p.kills >= p.deaths + 2)
            for p in live.enemies
        )
        phase_bucket = self._live_phase_bucket(live.game_time)
        roster_sig = (
            live.my_champion,
            tuple(p.raw_champion_name or p.champion_name for p in live.allies),
            tuple(p.raw_champion_name or p.champion_name for p in live.enemies),
        )
        struct_sig = f"LIVE:{roster_sig}:{live.my_role}:{major_items}:{fed_flags}:{phase_bucket}"

        if struct_sig != self._last_sync_signature:
            self._last_sync_signature = struct_sig
            if live.my_role in ROLES and live.my_role != self.my_role:
                self.my_role = live.my_role
                self.role_seg.set(self.my_role)

            my_cid = self.ddragon.resolve_champion_id(live.my_champion)
            if my_cid:
                self.my_champ = my_cid

            ally_cids: List[Optional[str]] = []
            for p in live.allies:
                cid = self.ddragon.resolve_champion_id(p.raw_champion_name or p.champion_name)
                if cid and cid != self.my_champ:
                    ally_cids.append(cid)
            if ally_cids:
                while len(ally_cids) < 4:
                    ally_cids.append(None)
                self.allies = ally_cids[:4]

            enemy_cids: List[Optional[str]] = []
            for p in live.enemies:
                cid = self.ddragon.resolve_champion_id(p.raw_champion_name or p.champion_name)
                if cid:
                    enemy_cids.append(cid)
            if enemy_cids:
                while len(enemy_cids) < 5:
                    enemy_cids.append(None)
                self.enemies = enemy_cids[:5]

            self._refresh_all_views()
            return

        # Fast path (<1ms): update live clock, gold needed, and CS/min in-place without rebuilding any cards!
        self._update_live_labels_in_place()

    # ------------------------------------------------------------------
    # Draft Slot Interactions
    # ------------------------------------------------------------------
    def _on_role_change(self, val: str) -> None:
        self.my_role = val
        self.settings.preferred_role = val
        self.settings_mgr.save(self.settings)
        self._refresh_all_views()

    def _on_autosync_toggle(self) -> None:
        self.auto_sync = bool(self.auto_sync_var.get())
        self._last_sync_signature = ""

    def _reset_manual_draft(self) -> None:
        self.auto_sync = False
        self.auto_sync_var.set(False)
        self.my_champ = None
        self.allies = [None, None, None, None]
        self.enemies = [None, None, None, None, None]
        self.bans = []
        self._jg_start_side = "AUTO"
        self._refresh_all_views()

    def _set_jg_start_side(self, side: str) -> None:
        self._jg_start_side = side
        self._tab_sigs["Coach"] = ""
        self._refresh_all_views()

    def _pick_my_champ(self) -> None:
        def _done(cid: Optional[str]) -> None:
            self.my_champ = cid
            self._refresh_all_views()
            if cid and self._active_tab == "Picks":
                self._switch_tab("Build")

        ChampionPickerDialog(self, self.ddragon, self._t("select_you"), _done, lang=self.settings.language)

    def _pick_ally(self, idx: int) -> None:
        def _done(cid: Optional[str]) -> None:
            self.allies[idx] = cid
            self._refresh_all_views()

        ChampionPickerDialog(self, self.ddragon, self._t("select_ally", n=idx + 1), _done, lang=self.settings.language)

    def _pick_enemy(self, idx: int) -> None:
        def _done(cid: Optional[str]) -> None:
            self.enemies[idx] = cid
            self._refresh_all_views()

        ChampionPickerDialog(self, self.ddragon, self._t("select_enemy", n=idx + 1), _done, lang=self.settings.language)

    def _select_recommended_champ(self, cid: str) -> None:
        self.my_champ = cid
        self._refresh_all_views()
        self._switch_tab("Build")

    # ------------------------------------------------------------------
    # Icon Helper (Cached CTkImage)
    # ------------------------------------------------------------------
    def _get_ctk_icon(
        self, kind: str, identifier: Any, size: tuple[int, int]
    ) -> Optional[ctk.CTkImage]:
        key = f"{kind}:{identifier}:{size[0]}x{size[1]}"
        if key in self._tk_images:
            return self._tk_images[key]
        # Cache-only on UI thread so rendering never blocks on network!
        pil = self.ddragon.load_pil_icon(kind, identifier, size=size, allow_download=False)
        if pil is None:
            return None
        cimg = ctk.CTkImage(light_image=pil, dark_image=pil, size=size)
        self._tk_images[key] = cimg
        return cimg

    def _on_icons_fetched(self) -> None:
        self._icon_refresh_scheduled = False
        self._render_draft_slots()
        self._dirty_tabs[self._active_tab] = True
        self._render_active_tab_if_dirty()

    # ------------------------------------------------------------------
    # Render Views (Off-UI-Thread Compute + Lazy Dirty-Checked Rendering)
    # ------------------------------------------------------------------
    def _refresh_all_views(self) -> None:
        self._render_draft_slots()

        ally_ids = tuple(c for c in self.allies if c)
        enemy_ids = tuple(c for c in self.enemies if c)

        picks_sig = (
            f"{self.my_role}|{self.my_champ}|{ally_ids}|{enemy_ids}|{tuple(self.bans)}|"
            f"{tuple(self.settings.preferred_champions)}|{self.settings.include_hard_champs}|"
            f"{self.meta_sync.snapshot.synced_at}"
        )
        need_picks = (picks_sig != self._tab_sigs["Picks"]) or (not self._cached_recs)
        if need_picks:
            self._tab_sigs["Picks"] = picks_sig

        meta_sig = (
            f"{self._meta_role_filter}|{self._meta_changed_only}|{self.meta_sync.snapshot.synced_at}"
        )
        need_meta = (meta_sig != self._tab_sigs["Meta"]) or (not self._cached_meta_list)
        if need_meta:
            self._tab_sigs["Meta"] = meta_sig

        target_champ = self.my_champ or (self._cached_recs[0].champ_id if self._cached_recs else "Ahri")
        consumables_and_wards = {2003, 2010, 2031, 2033, 2055, 3340, 3363, 3364}
        live_items = (
            tuple(
                sorted(
                    iid
                    for iid in self.live_game_state.my_items
                    if iid not in consumables_and_wards and self.ddragon.get_item_gold(iid) >= 350
                )
            )
            if self.live_game_state.active
            else ()
        )
        fed_tuple = (
            tuple(
                (p.raw_champion_name or p.champion_name, p.kills >= 4 and p.kills >= p.deaths + 2)
                for p in self.live_game_state.enemies
            )
            if self.live_game_state.active
            else ()
        )
        build_sig = f"{target_champ}|{self.my_role}|{enemy_ids}|{live_items}|{fed_tuple}|{self.my_champ is None}"
        need_guide = (build_sig != self._tab_sigs["Build"]) or (self._current_guide is None)
        if need_guide:
            self._tab_sigs["Build"] = build_sig

        phase_b = self._live_phase_bucket(self.live_game_state.game_time) if self.live_game_state.active else -1
        coach_sig = f"{target_champ}|{self.my_role}|{ally_ids}|{enemy_ids}|{phase_b}|{fed_tuple}|{self._jg_start_side}"
        need_coach = (coach_sig != self._tab_sigs["Coach"]) or (self._current_plan is None)
        if need_coach:
            self._tab_sigs["Coach"] = coach_sig

        if not (need_picks or need_meta or need_guide or need_coach):
            self._render_active_tab_if_dirty()
            return

        self._compute_req_id += 1
        req = ComputeRequest(
            request_id=self._compute_req_id,
            my_role=self.my_role,
            my_champ=self.my_champ,
            allies=ally_ids,
            enemies=enemy_ids,
            bans=tuple(self.bans),
            preferred_champs=tuple(self.settings.preferred_champions),
            include_hard_champs=self.settings.include_hard_champs,
            live_game=self.live_game_state,
            meta_role_filter=self._meta_role_filter,
            meta_changed_only=self._meta_changed_only,
            compute_picks=need_picks,
            compute_meta=need_meta,
            compute_guide=need_guide,
            compute_coach=need_coach,
            jg_start_side=self._jg_start_side,
        )
        self._compute_worker.start()
        self._compute_worker.submit(req)

    def _on_compute_result(self, res: ComputeResult) -> None:
        if res.recs is not None:
            self._cached_recs = res.recs
            self._dirty_tabs["Picks"] = True
        if res.draft_health is not None:
            self._draft_health = res.draft_health
            self._dirty_tabs["Picks"] = True
        if res.meta_list is not None:
            self._cached_meta_list = res.meta_list
            self._dirty_tabs["Meta"] = True
        if res.guide is not None:
            self._current_guide = res.guide
            self._dirty_tabs["Build"] = True
        if res.plan is not None:
            self._current_plan = res.plan
            self._dirty_tabs["Coach"] = True

        self._render_active_tab_if_dirty()
        if self._current_guide and self._current_plan:
            self._update_compact_summary(self._current_guide, self._current_plan)
            if self.live_game_state.active and not self._is_hovered:
                top_h = (
                    (self._current_plan.upcoming_hints[0] if self._current_plan.upcoming_hints else "")
                    or self._current_plan.recall_callout
                    or self._current_plan.objective_window_callout
                )
                if top_h:
                    self._set_label_if_changed(self.live_hint_lbl, top_h, text_color=CYAN)

        # Prefetch icons in parallel in background (never blocks UI)
        if self._current_guide:
            g = self._current_guide
            ally_ids = [c for c in self.allies if c]
            enemy_ids = [c for c in self.enemies if c]
            needed_champs = list({g.champ_id, *ally_ids, *enemy_ids, *(r.champ_id for r in self._cached_recs)})
            needed_items = list({*g.starter, *g.all_boot_options, *g.core_items, *g.situational_items, *g.adaptive_item_ids, *([g.next_buy_id] if g.next_buy_id else [])})
            needed_runes = list(g.perks[:6])
            self.ddragon.prefetch_icons_async(
                needed_champs,
                needed_items,
                rune_ids=needed_runes,
                on_done=lambda: self.after(50, self._on_icons_fetched),
            )

    def _save_scroll(self, sf: ctk.CTkScrollableFrame) -> float:
        try:
            return float(sf._parent_canvas.yview()[0])
        except Exception:
            return 0.0

    def _restore_scroll(self, sf: ctk.CTkScrollableFrame, pos: float) -> None:
        if pos <= 0.0:
            return
        try:
            self.after(20, lambda: sf._parent_canvas.yview_moveto(pos))
        except Exception:
            pass

    def _render_active_tab_if_dirty(self) -> None:
        tab = self._active_tab
        if tab == "Settings" or not self._dirty_tabs.get(tab):
            return
        # Freeze heavy widget rebuilds while user is hovering/reading the overlay!
        if self._is_hovered:
            self._pending_rebuild_on_leave = True
            return
        self._dirty_tabs[tab] = False
        if tab == "Picks":
            pos = self._save_scroll(self.picks_scroll)
            self._render_picks_tab(self._cached_recs)
            self._restore_scroll(self.picks_scroll, pos)
        elif tab == "Meta":
            pos = self._save_scroll(self.meta_scroll)
            self._render_meta_tab()
            self._restore_scroll(self.meta_scroll, pos)
        elif tab == "Build" and self._current_guide:
            pos = self._save_scroll(self.build_scroll)
            self._render_build_tab(self._current_guide, is_preview=(self.my_champ is None))
            self._restore_scroll(self.build_scroll, pos)
        elif tab == "Coach" and self._current_plan and self._current_guide:
            pos = self._save_scroll(self.coach_scroll)
            self._render_coach_tab(self._current_plan, self._current_guide)
            self._restore_scroll(self.coach_scroll, pos)

    def _update_live_labels_in_place(self) -> None:
        live = self.live_game_state
        if not live.active:
            return
        lang = self.settings.language
        mins = live.game_time / 60.0 if live.game_time > 0 else 0.0
        nb_id = self._current_guide.next_buy_id if self._current_guide else None

        # Always update top calm Live Predictive Hint banner & Compact Bar
        upcoming = compute_upcoming_hints(self.ddragon, self.my_role, live, jg_start_side=self._jg_start_side)
        callouts = compute_live_callouts(self.ddragon, self.my_role, live, next_buy_id=nb_id)
        top_hint = (upcoming[0] if upcoming else "") or callouts["recall"] or callouts["objective_window"]
        hint_color = AMBER if (upcoming and upcoming[0].startswith(("⚠", "🌲"))) else (GREEN if callouts["recall"] else CYAN)
        if not self._is_hovered:
            self._set_label_if_changed(self.live_hint_lbl, top_hint, text_color=hint_color)
            if getattr(self.live_hint_bar, "_apex_bcol", None) != hint_color:
                setattr(self.live_hint_bar, "_apex_bcol", hint_color)
                self.live_hint_bar.configure(border_color=hint_color)

        if self._is_hovered:
            return

        if self._next_buy_lbl and nb_id:
            cost = max(1, self.ddragon.get_item_gold(nb_id))
            nb_name = self.ddragon.get_item_name(nb_id)
            needed_raw = max(0, cost - int(live.my_gold))
            needed_bucket = 0 if needed_raw == 0 else ((needed_raw + 49) // 50) * 50
            reason_suffix = f" — {self._current_guide.next_buy_reason}" if self._current_guide and self._current_guide.next_buy_reason else ""
            nb_txt = (
                self._t("next_buy_ready", item=nb_name) + reason_suffix
                if needed_bucket == 0
                else self._t("next_buy_wait", item=nb_name, gold=needed_bucket) + reason_suffix
            )
            self._set_label_if_changed(self._next_buy_lbl, nb_txt, text_color=GREEN if needed_bucket == 0 else GOLD_BRIGHT)
            self._set_progress_if_changed(
                self._next_buy_bar,
                live.my_gold / cost,
                color=GREEN if needed_bucket == 0 else CYAN,
            )

        if self._coach_pace_lbl and mins >= 2.0:
            cs_per_min = live.my_cs / mins
            target_cs = 4.0 if self.my_role == "SUPPORT" else (6.5 if self.my_role == "JUNGLE" else 8.0)
            on_pace = cs_per_min >= target_cs - 0.8
            status = tr_coach(lang, "pace_on" if on_pace else "pace_behind")
            pace_txt = tr_coach(
                lang,
                "pace_fmt",
                cs=live.my_cs,
                cspm=cs_per_min,
                target=target_cs,
                status=status,
                gold=(int(live.my_gold) // 50) * 50,
                k=live.my_kills,
                d=live.my_deaths,
                a=live.my_assists,
            )
            self._set_label_if_changed(self._coach_pace_lbl, pace_txt)
            self._set_progress_if_changed(
                self._coach_pace_bar,
                cs_per_min / max(1.0, target_cs),
                color=GREEN if on_pace else AMBER,
            )

        self._set_label_if_changed(self._coach_recall_lbl, callouts["recall"] or self._t("hud_recall_def"))
        self._set_label_if_changed(self._coach_obj_lbl, callouts["objective_window"])
        self._set_label_if_changed(self._coach_carry_lbl, callouts["ally_carry"] or self._t("hud_ally_def"))
        self._set_label_if_changed(self._coach_threat_lbl, callouts["enemy_threat"] or self._t("hud_threat_def"))
        self._set_label_if_changed(self._coach_disc_lbl, callouts["death_discipline"] or self._t("hud_disc_def"))

        if self._coach_upcoming_lbl:
            up_txt = "\n".join(f"• {u}" for u in upcoming) if upcoming else self._t("hud_obj_def")
            self._set_label_if_changed(self._coach_upcoming_lbl, up_txt)

        if self._coach_diff_lbl or self._coach_scan_lbl:
            lane_diff, watches = compute_lane_diff_and_scanners(self.ddragon, self.my_role, live)
            if lane_diff:
                self._set_label_if_changed(self._coach_diff_lbl, lane_diff)
            if watches:
                self._set_label_if_changed(self._coach_scan_lbl, "\n".join(watches))

        if self._coach_jg_risk_lbl:
            radar = compute_jungle_radar(self.ddragon, self.my_role, live, start_side=self._jg_start_side)
            if radar:
                rcol = RED if radar.risk_level == "HIGH" else (AMBER if radar.risk_level == "MED" else GREEN)
                self._set_label_if_changed(self._coach_jg_risk_lbl, radar.risk_label, text_color=rcol)
                self._set_label_if_changed(self._coach_jg_head_lbl, radar.headline)
                self._set_label_if_changed(self._coach_jg_pred_lbl, radar.prediction)

        if self._current_guide and self._current_plan:
            self._update_compact_summary(self._current_guide, self._current_plan)

    def _render_draft_slots(self) -> None:
        my_icon = self._get_ctk_icon("champion", self.my_champ, (28, 28)) if self.my_champ else None
        ally_icons = [self._get_ctk_icon("champion", c, (26, 26)) if c else None for c in self.allies]
        enemy_icons = [self._get_ctk_icon("champion", c, (26, 26)) if c else None for c in self.enemies]

        slots_sig = (
            self.my_champ,
            bool(my_icon),
            tuple((c, bool(ic)) for c, ic in zip(self.allies, ally_icons)),
            tuple((c, bool(ic)) for c, ic in zip(self.enemies, enemy_icons)),
        )
        if getattr(self, "_last_slots_sig", None) == slots_sig:
            return
        self._last_slots_sig = slots_sig

        if self.my_champ:
            self.my_pick_btn.configure(
                image=my_icon,
                text="" if my_icon else self.ddragon.get_champion_name(self.my_champ)[:4],
            )
        else:
            self.my_pick_btn.configure(image=None, text=self._t("pick_btn"))

        for i, btn in enumerate(self.ally_btns):
            cid = self.allies[i]
            icon = ally_icons[i]
            if cid:
                btn.configure(image=icon, text="" if icon else cid[:3])
            else:
                btn.configure(image=None, text="+")

        for i, btn in enumerate(self.enemy_btns):
            cid = self.enemies[i]
            icon = enemy_icons[i]
            if cid:
                btn.configure(image=icon, text="" if icon else cid[:3])
            else:
                btn.configure(image=None, text="+")

    def _render_picks_tab(self, recs: List[PickRecommendation]) -> None:
        for w in self.picks_scroll.winfo_children():
            w.destroy()

        enemy_count = len([c for c in self.enemies if c])
        self.picks_summary_lbl.configure(
            text=self._t("picks_hdr", role=self.my_role, n=enemy_count, ver=self.ddragon.version)
        )

        # Compact Team Comp Radar Bar
        if self._draft_health is not None and (any(self.allies) or self.my_champ):
            dh = self._draft_health
            hcard = ctk.CTkFrame(
                self.picks_scroll,
                fg_color="#0B1320",
                border_width=1,
                border_color=AMBER if dh.warnings else BORDER_SUBTLE,
                corner_radius=8,
            )
            hcard.pack(fill="x", padx=6, pady=(4, 5))

            hdr_r = ctk.CTkFrame(hcard, fg_color="transparent")
            hdr_r.pack(fill="x", padx=10, pady=(6, 3))
            ctk.CTkLabel(
                hdr_r,
                text=f"{self._t('comp_radar')} • {dh.damage_split}",
                font=("Segoe UI", 10, "bold"),
                text_color=GOLD_BRIGHT,
            ).pack(side="left")
            ctk.CTkLabel(
                hdr_r, text=dh.scaling_label, font=("Segoe UI", 10, "bold"), text_color=CYAN
            ).pack(side="right")

            chips_r = ctk.CTkFrame(hcard, fg_color="transparent")
            chips_r.pack(fill="x", padx=10, pady=(0, 5))
            for ok_flag, lbl_key in (
                (dh.has_frontline, "frontline"),
                (dh.has_engage, "engage"),
                (dh.has_peel, "peel"),
                (dh.has_waveclear, "waveclear"),
            ):
                ctk.CTkLabel(
                    chips_r,
                    text=f"{'✓' if ok_flag else '✗'} {self._t(lbl_key)}",
                    font=("Segoe UI", 9, "bold"),
                    fg_color="#113322" if ok_flag else "#2A181D",
                    text_color=GREEN if ok_flag else AMBER,
                    corner_radius=4,
                    padx=6,
                    pady=1,
                ).pack(side="left", padx=(0, 4))

            for w_txt in dh.warnings:
                ctk.CTkLabel(
                    hcard,
                    text=f"⚠ {w_txt}",
                    font=("Segoe UI", 10),
                    text_color=AMBER,
                    wraplength=460,
                    justify="left",
                ).pack(anchor="w", padx=10, pady=(0, 4))

        if not recs:
            ctk.CTkLabel(
                self.picks_scroll,
                text=self._t("no_picks"),
                text_color=TEXT_MUTED,
            ).pack(pady=20)
            return

        for idx_r, r in enumerate(recs):
            is_top = idx_r == 0
            card = ctk.CTkFrame(
                self.picks_scroll,
                fg_color="#162238" if is_top else BG_CARD,
                border_width=2 if (r.grade == "S+" or is_top) else 1,
                border_color=GOLD if r.grade == "S+" else (CYAN if is_top else BORDER_SUBTLE),
                corner_radius=8,
            )
            card.pack(fill="x", padx=6, pady=4)

            top = ctk.CTkFrame(card, fg_color="transparent")
            top.pack(fill="x", padx=8, pady=(7, 4))

            # Left Grade Pill with luminous outline
            g_bg = "#3D2B0D" if r.grade == "S+" else ("#08333D" if r.grade == "S" else "#1B263B")
            g_fg = GOLD_BRIGHT if r.grade == "S+" else (CYAN if r.grade == "S" else TEXT_MUTED)
            grade_box = ctk.CTkFrame(
                top,
                fg_color=g_bg,
                border_width=1,
                border_color=GOLD if r.grade == "S+" else (CYAN if r.grade == "S" else BORDER_SUBTLE),
                width=42,
                height=42,
                corner_radius=7,
            )
            grade_box.pack(side="left", padx=(0, 8))
            grade_box.pack_propagate(False)
            ctk.CTkLabel(grade_box, text=r.grade, font=("Segoe UI", 14, "bold"), text_color=g_fg).pack(expand=True)

            icon = self._get_ctk_icon("champion", r.champ_id, (40, 40))
            if icon:
                ctk.CTkLabel(top, image=icon, text="").pack(side="left", padx=(0, 8))

            info_col = ctk.CTkFrame(top, fg_color="transparent")
            info_col.pack(side="left", fill="x", expand=True)

            name_row = ctk.CTkFrame(info_col, fg_color="transparent")
            name_row.pack(fill="x")
            ctk.CTkLabel(
                name_row,
                text=("★ " if is_top else "") + r.champ_name,
                font=("Segoe UI", 13, "bold"),
                text_color=GOLD_BRIGHT if is_top else TEXT_PRIMARY,
            ).pack(side="left")
            ctk.CTkLabel(
                name_row,
                text=f"  {r.score:.0f}/99 • {self._t('dmg_' + r.damage_type)}",
                font=("Segoe UI", 10, "bold"),
                text_color=CYAN if r.grade == "S" else (GOLD_BRIGHT if r.grade == "S+" else TEXT_MUTED),
            ).pack(side="left")

            # Score Power Bar
            pbar = ctk.CTkProgressBar(
                info_col,
                height=5,
                corner_radius=3,
                fg_color="#090F1A",
                progress_color=GOLD_BRIGHT if r.grade == "S+" else (CYAN if r.grade == "S" else "#64748B"),
            )
            pbar.set(max(0.05, min(1.0, r.score / 100.0)))
            pbar.pack(fill="x", padx=(0, 12), pady=(3, 1))

            if r.badges:
                badge_row = ctk.CTkFrame(info_col, fg_color="transparent")
                badge_row.pack(fill="x", pady=(3, 0))
                buf_lbl = self._t("dir_BUFFED")
                nerf_lbl = self._t("dir_NERFED")
                adj_lbl = self._t("dir_ADJUSTED")
                pos_badges = {
                    self._t("badge_COUNTER"), self._t("badge_SYNERGY"), "COUNTER", "SYNERGY"
                }
                for b in r.badges:
                    if b.startswith(buf_lbl) or b.startswith("BUFFED"):
                        bcolor = "#166534"
                    elif b.startswith(nerf_lbl) or b.startswith("NERFED"):
                        bcolor = "#7F1D1D"
                    elif b.startswith(adj_lbl) or b.startswith("ADJUSTED"):
                        bcolor = "#78350F"
                    elif b in pos_badges:
                        bcolor = "#14532D"
                    else:
                        bcolor = "#1E3A5F"
                    ctk.CTkLabel(
                        badge_row,
                        text=b,
                        font=("Segoe UI", 9, "bold"),
                        fg_color=bcolor,
                        text_color=TEXT_PRIMARY,
                        corner_radius=4,
                        padx=6,
                        pady=1,
                    ).pack(side="left", padx=(0, 4))

            ctk.CTkButton(
                top,
                text=self._t("use_build"),
                width=68,
                height=30,
                font=("Segoe UI", 11, "bold"),
                fg_color=GOLD,
                hover_color=GOLD_BRIGHT,
                text_color="#070B12",
                command=lambda c=r.champ_id: self._select_recommended_champ(c),
            ).pack(side="right", padx=(6, 0))

            for reason in r.reasons[:2]:
                ctk.CTkLabel(
                    card,
                    text=f"› {reason}",
                    font=("Segoe UI", 11),
                    text_color="#CBD5E1",
                    anchor="w",
                    wraplength=460,
                    justify="left",
                ).pack(fill="x", padx=12, pady=(0, 2))

            for warn in r.warnings:
                ctk.CTkLabel(
                    card,
                    text=f"⚠ {warn}",
                    font=("Segoe UI", 10, "bold"),
                    text_color=AMBER,
                    anchor="w",
                    wraplength=460,
                    justify="left",
                ).pack(fill="x", padx=12, pady=(0, 2))

            ctk.CTkFrame(card, fg_color="transparent", height=4).pack()

    def _render_meta_tab(self) -> None:
        for w in self.meta_scroll.winfo_children():
            w.destroy()

        snap = self.meta_sync.snapshot

        # Item / System Shift Card from latest patch
        if snap.item_changes:
            icard = ctk.CTkFrame(
                self.meta_scroll, fg_color="#101B2E", border_width=1, border_color=CYAN, corner_radius=8
            )
            icard.pack(fill="x", padx=6, pady=(6, 4))
            ctk.CTkLabel(
                icard,
                text=self._t("item_shifts_title", patch=snap.patch_label),
                font=("Segoe UI", 11, "bold"),
                text_color=CYAN,
            ).pack(anchor="w", padx=10, pady=(6, 2))
            for item_chg in snap.item_changes[:4]:
                ctx = item_chg.context
                if len(ctx) > 150:
                    ctx = ctx[:147].rsplit(" ", 1)[0] + "..."
                dir_lbl = self._t(f"dir_{item_chg.direction}")
                ctk.CTkLabel(
                    icard,
                    text=f"• {item_chg.name} [{dir_lbl}]: {ctx}",
                    font=("Segoe UI", 10),
                    text_color=TEXT_PRIMARY,
                    wraplength=460,
                    justify="left",
                ).pack(anchor="w", padx=10, pady=(0, 4))

        heroes: List[MetaHeroEntry] = self._cached_meta_list
        if not heroes and self.ddragon._loaded:
            heroes = self.meta_sync.get_meta_tier_list(
                self.ddragon,
                role=self._meta_role_filter,
                only_changed=self._meta_changed_only,
                lang=self.settings.language,
            )[:15]

        if not heroes:
            ctk.CTkLabel(
                self.meta_scroll,
                text=self._t("no_picks"),
                text_color=TEXT_MUTED,
            ).pack(pady=20)
            return

        # Prefetch missing icons in parallel and refresh once done
        self.ddragon.prefetch_icons_async(
            [h.champ_id for h in heroes],
            [],
            on_done=lambda: self.after(50, self._on_icons_fetched),
        )

        for h in heroes:
            card = ctk.CTkFrame(
                self.meta_scroll,
                fg_color=BG_CARD,
                border_width=1,
                border_color=GOLD if h.meta_tier == "S+" else BORDER_SUBTLE,
                corner_radius=8,
            )
            card.pack(fill="x", padx=6, pady=4)

            top = ctk.CTkFrame(card, fg_color="transparent")
            top.pack(fill="x", padx=8, pady=(6, 2))

            icon = self._get_ctk_icon("champion", h.champ_id, (32, 32))
            if icon:
                ctk.CTkLabel(top, image=icon, text="").pack(side="left", padx=(0, 8))

            mid_col = ctk.CTkFrame(top, fg_color="transparent")
            mid_col.pack(side="left", fill="x", expand=True)

            row1 = ctk.CTkFrame(mid_col, fg_color="transparent")
            row1.pack(fill="x")
            ctk.CTkLabel(
                row1, text=h.champ_name, font=("Segoe UI", 13, "bold"), text_color=TEXT_PRIMARY
            ).pack(side="left")

            tcolor = GOLD_BRIGHT if h.meta_tier == "S+" else (CYAN if h.meta_tier == "S" else TEXT_MUTED)
            wr_txt = (
                self._t("chal_wr_fmt", wr=h.challenger_wr, g=h.challenger_games)
                if h.challenger_wr is not None
                else ""
            )
            ctk.CTkLabel(
                row1,
                text=f"  {h.meta_tier} ({h.meta_score:.0f}) • {'/'.join(h.roles)}{wr_txt}",
                font=("Segoe UI", 11, "bold"),
                text_color=tcolor,
            ).pack(side="left")

            if h.patch_badge:
                pcolor = (
                    "#166534" if h.patch_direction == "BUFFED"
                    else ("#7F1D1D" if h.patch_direction == "NERFED" else "#78350F")
                )
                ctk.CTkLabel(
                    mid_col,
                    text=h.patch_badge,
                    font=("Segoe UI", 9, "bold"),
                    fg_color=pcolor,
                    text_color=TEXT_PRIMARY,
                    corner_radius=4,
                    padx=6,
                    pady=1,
                ).pack(anchor="w", pady=(2, 0))

            ctk.CTkButton(
                top,
                text=self._t("build_guide_btn"),
                width=74,
                height=26,
                font=("Segoe UI", 10, "bold"),
                fg_color="#1E3A5F",
                hover_color="#2563EB",
                command=lambda c=h.champ_id, r=h.roles[0]: self._pick_from_meta(c, r),
            ).pack(side="right", padx=(6, 0))

            ctk.CTkLabel(
                card,
                text=h.why_meta,
                font=("Segoe UI", 11),
                text_color="#CBD5E1",
                anchor="w",
                wraplength=460,
                justify="left",
            ).pack(fill="x", padx=10, pady=(2, 8))

    def _pick_from_meta(self, cid: str, default_role: str) -> None:
        if default_role in ROLES:
            self.my_role = default_role
            self.role_seg.set(default_role)
        self.my_champ = cid
        self._refresh_all_views()
        self._switch_tab("Build")

    def _render_build_tab(self, guide: AdaptiveBuildGuide, is_preview: bool) -> None:
        for w in self.build_scroll.winfo_children():
            w.destroy()

        # 1. Hero Header + Visual Skill Max Keycaps
        hdr = ctk.CTkFrame(self.build_scroll, fg_color=BG_CARD, border_width=1, border_color=BORDER_SUBTLE, corner_radius=8)
        hdr.pack(fill="x", padx=6, pady=(6, 4))

        top_h = ctk.CTkFrame(hdr, fg_color="transparent")
        top_h.pack(fill="x", padx=10, pady=8)

        cicon = self._get_ctk_icon("champion", guide.champ_id, (42, 42))
        if cicon:
            ctk.CTkLabel(top_h, image=cicon, text="").pack(side="left", padx=(0, 10))

        title_txt = f"{guide.champ_name} • {guide.role}" + (f" ({self._t('top_pick_preview')})" if is_preview else "")
        col = ctk.CTkFrame(top_h, fg_color="transparent")
        col.pack(side="left", fill="x", expand=True)
        ctk.CTkLabel(col, text=title_txt, font=("Segoe UI", 14, "bold"), text_color=GOLD_BRIGHT).pack(anchor="w")

        meta_row = ctk.CTkFrame(col, fg_color="transparent")
        meta_row.pack(fill="x", pady=(3, 0))
        ctk.CTkLabel(meta_row, text=f"{self._t('skill_max')}:", font=("Segoe UI", 10, "bold"), text_color=TEXT_MUTED).pack(side="left", padx=(0, 4))
        key_colors = {"Q": "#1D4ED8", "W": "#0F766E", "E": "#B45309", "R": "#7E22CE"}
        skills = [s.strip() for s in guide.skill_max.split(">")]
        for idx, sk in enumerate(skills):
            ctk.CTkLabel(
                meta_row,
                text=sk,
                font=("Segoe UI", 10, "bold"),
                fg_color=key_colors.get(sk, "#334155"),
                text_color="#FFFFFF",
                corner_radius=4,
                width=22,
                height=20,
            ).pack(side="left", padx=1)
            if idx < len(skills) - 1:
                ctk.CTkLabel(meta_row, text="›", font=("Segoe UI", 11, "bold"), text_color=TEXT_MUTED).pack(side="left", padx=2)

        summ_names = " + ".join(self.ddragon.get_summoner_name(s) for s in guide.summoners)
        ctk.CTkLabel(
            meta_row,
            text=f"   |   {summ_names}",
            font=("Segoe UI", 10, "bold"),
            text_color=CYAN,
        ).pack(side="left")

        if self.live_game_state.active and guide.core_items:
            done_core = sum(1 for cid in guide.core_items if cid in guide.owned_item_ids)
            total_core = len(guide.core_items)
            ctk.CTkLabel(
                top_h,
                text=f"CORE {done_core}/{total_core}",
                font=("Segoe UI", 10, "bold"),
                fg_color="#0E342A" if done_core >= total_core else "#14233C",
                text_color=GREEN if done_core >= total_core else GOLD_BRIGHT,
                corner_radius=5,
                padx=8,
                pady=3,
            ).pack(side="right")

        # 2. Live Next Buy Banner (with Item Icon + Gold Progress Meter!)
        self._next_buy_lbl = None
        self._next_buy_bar = None
        self._next_buy_card = None
        if self.live_game_state.active and guide.next_buy_id:
            is_ready_nb = guide.next_buy_gold_needed == 0
            nb_card = ctk.CTkFrame(
                self.build_scroll,
                fg_color="#0D261F" if is_ready_nb else "#0D1A2B",
                border_width=2 if is_ready_nb else 1,
                border_color=GREEN if is_ready_nb else CYAN,
                corner_radius=8,
            )
            nb_card.pack(fill="x", padx=6, pady=4)
            self._next_buy_card = nb_card
            nb_row = ctk.CTkFrame(nb_card, fg_color="transparent")
            nb_row.pack(fill="x", padx=10, pady=(6, 4))
            nb_icon = self._get_ctk_icon("item", guide.next_buy_id, (30, 30))
            if nb_icon:
                ctk.CTkLabel(nb_row, image=nb_icon, text="").pack(side="left", padx=(0, 8))

            nb_name = self.ddragon.get_item_name(guide.next_buy_id)
            reason_suffix = f" — {guide.next_buy_reason}" if guide.next_buy_reason else ""
            if is_ready_nb:
                nb_txt = self._t("next_buy_ready", item=nb_name) + reason_suffix
            else:
                nb_txt = self._t("next_buy_wait", item=nb_name, gold=guide.next_buy_gold_needed) + reason_suffix
            self._next_buy_lbl = ctk.CTkLabel(
                nb_row,
                text=nb_txt,
                font=("Segoe UI", 11, "bold"),
                text_color=GREEN if is_ready_nb else GOLD_BRIGHT,
                wraplength=410,
                justify="left",
            )
            self._next_buy_lbl.pack(side="left", fill="x", expand=True)

            item_cost = max(1, self.ddragon.get_item_gold(guide.next_buy_id))
            self._next_buy_bar = ctk.CTkProgressBar(
                nb_card,
                height=6,
                corner_radius=3,
                fg_color="#08101A",
                progress_color=GREEN if is_ready_nb else CYAN,
            )
            self._next_buy_bar.set(max(0.0, min(1.0, self.live_game_state.my_gold / item_cost)))
            self._next_buy_bar.pack(fill="x", padx=10, pady=(0, 7))

        # 3. Enemy Threat Alerts
        if guide.alerts:
            al_frame = ctk.CTkFrame(
                self.build_scroll, fg_color="#231419", border_width=1, border_color=RED, corner_radius=8
            )
            al_frame.pack(fill="x", padx=6, pady=4)
            ctk.CTkLabel(
                al_frame, text=self._t("threat_alerts_title"), font=("Segoe UI", 10, "bold"), text_color=RED
            ).pack(anchor="w", padx=10, pady=(6, 2))
            for al in guide.alerts:
                ctk.CTkLabel(
                    al_frame,
                    text=f"• {al.title}: {al.action}",
                    font=("Segoe UI", 10),
                    text_color=TEXT_PRIMARY,
                    wraplength=460,
                    justify="left",
                ).pack(anchor="w", padx=10, pady=(0, 3))

        # 4. Item Sections (Flow for Core + 3-Col Grid for Situational!)
        owned_set = set(guide.owned_item_ids)
        adaptive_set = set(guide.adaptive_item_ids)
        self._render_item_group(self._t("starter_boots"), [*guide.starter, *guide.all_boot_options], owned_set, guide.boot_reason, adaptive_set=adaptive_set, flow_arrows=False, columns=3)
        self._render_item_group(self._t("core_order"), guide.core_items, owned_set, numbered=True, adaptive_set=adaptive_set, flow_arrows=True, columns=3)
        self._render_item_group(self._t("situational_items"), guide.situational_items, owned_set, adaptive_set=adaptive_set, flow_arrows=False, columns=3)

        # 5. Pro 2-Column Rune Page + Shards + One-Click Client Import
        rcard = ctk.CTkFrame(self.build_scroll, fg_color=BG_CARD, border_width=1, border_color=BORDER_SUBTLE, corner_radius=8)
        rcard.pack(fill="x", padx=6, pady=4)
        rhdr = ctk.CTkFrame(rcard, fg_color="transparent")
        rhdr.pack(fill="x", padx=10, pady=(8, 4))
        ctk.CTkLabel(
            rhdr,
            text=f"{self._t('runes_title')}: {self.ddragon.get_rune_name(guide.primary_tree)} + {self.ddragon.get_rune_name(guide.secondary_tree)}",
            font=("Segoe UI", 12, "bold"),
            text_color=GOLD_BRIGHT,
        ).pack(side="left")

        ctk.CTkButton(
            rhdr,
            text=self._t("import_client"),
            width=110,
            height=26,
            font=("Segoe UI", 10, "bold"),
            fg_color="#1E3A5F",
            hover_color="#2563EB",
            command=lambda g=guide: self._import_runes_to_client(g),
        ).pack(side="right")

        self.rune_import_status_lbl = ctk.CTkLabel(
            rcard, text="", font=("Segoe UI", 10), text_color=CYAN
        )

        cols = ctk.CTkFrame(rcard, fg_color="transparent")
        cols.pack(fill="x", padx=8, pady=2)
        cols.grid_columnconfigure(0, weight=1)
        cols.grid_columnconfigure(1, weight=1)

        left_col = ctk.CTkFrame(cols, fg_color=BG_PANEL, corner_radius=6)
        left_col.grid(row=0, column=0, sticky="nsew", padx=(0, 4), pady=2)
        right_col = ctk.CTkFrame(cols, fg_color=BG_PANEL, corner_radius=6)
        right_col.grid(row=0, column=1, sticky="nsew", padx=(4, 0), pady=2)

        for idx, pid in enumerate(guide.perks[:4]):
            rname = self.ddragon.get_rune_name(pid)
            ricon = self._get_ctk_icon("rune", pid, (24 if idx == 0 else 18, 24 if idx == 0 else 18))
            rrow = ctk.CTkFrame(left_col, fg_color="transparent")
            rrow.pack(fill="x", padx=8, pady=3 if idx == 0 else 2)
            if ricon:
                ctk.CTkLabel(rrow, image=ricon, text="").pack(side="left", padx=(0, 6))
            ctk.CTkLabel(
                rrow,
                text=rname,
                font=("Segoe UI", 11 if idx == 0 else 10, "bold" if idx == 0 else "normal"),
                text_color=GOLD_BRIGHT if idx == 0 else TEXT_PRIMARY,
            ).pack(side="left")

        for idx, pid in enumerate(guide.perks[4:6]):
            rname = self.ddragon.get_rune_name(pid)
            ricon = self._get_ctk_icon("rune", pid, (18, 18))
            rrow = ctk.CTkFrame(right_col, fg_color="transparent")
            rrow.pack(fill="x", padx=8, pady=2)
            if ricon:
                ctk.CTkLabel(rrow, image=ricon, text="").pack(side="left", padx=(0, 6))
            ctk.CTkLabel(
                rrow, text=rname, font=("Segoe UI", 10), text_color=TEXT_PRIMARY
            ).pack(side="left")

        shards = guide.perks[6:9]
        if shards:
            s_text = " • ".join(self._t(f"shard_{s}") for s in shards)
            ctk.CTkLabel(
                right_col,
                text=f"{self._t('shards_lbl')}: {s_text}",
                font=("Segoe UI", 9, "bold"),
                text_color=CYAN,
                wraplength=200,
                justify="left",
            ).pack(anchor="w", padx=8, pady=(6, 4))

        if guide.rune_note:
            ctk.CTkLabel(
                rcard,
                text=f"{self._t('tip_lbl')}: {guide.rune_note}",
                font=("Segoe UI", 10),
                text_color=TEXT_MUTED,
                wraplength=460,
                justify="left",
            ).pack(anchor="w", padx=10, pady=(4, 6))
        self.rune_import_status_lbl.pack(anchor="w", padx=10, pady=(0, 4))

        # Optional Live Challenger Sample Button
        if self.settings.riot_api_key:
            chal_frame = ctk.CTkFrame(self.build_scroll, fg_color=BG_CARD, corner_radius=8)
            chal_frame.pack(fill="x", padx=6, pady=4)
            self.chal_lbl = ctk.CTkLabel(
                chal_frame,
                text=self._t("chal_prompt"),
                font=("Segoe UI", 11),
                text_color=TEXT_MUTED,
                wraplength=450,
                justify="left",
            )
            self.chal_lbl.pack(anchor="w", padx=10, pady=(6, 4))
            ctk.CTkButton(
                chal_frame,
                text=self._t("chal_btn", champ=guide.champ_name),
                height=28,
                fg_color="#1E3A5F",
                command=lambda c=guide.champ_id: self._fetch_challenger_sample(c),
            ).pack(anchor="w", padx=10, pady=(0, 8))

    def _render_item_group(
        self,
        title: str,
        item_ids: List[int],
        owned_set: set[int],
        subtitle: str = "",
        numbered: bool = False,
        adaptive_set: Optional[set[int]] = None,
        flow_arrows: bool = False,
        columns: int = 3,
    ) -> None:
        card = ctk.CTkFrame(self.build_scroll, fg_color=BG_CARD, border_width=1, border_color=BORDER_SUBTLE, corner_radius=8)
        card.pack(fill="x", padx=6, pady=4)
        ctk.CTkLabel(card, text=title, font=("Segoe UI", 10, "bold"), text_color=GOLD_BRIGHT).pack(
            anchor="w", padx=10, pady=(6, 2)
        )
        if subtitle:
            ctk.CTkLabel(
                card, text=subtitle, font=("Segoe UI", 10), text_color=CYAN, wraplength=460, justify="left"
            ).pack(anchor="w", padx=10, pady=(0, 4))

        adapt = adaptive_set or set()
        if flow_arrows:
            row = ctk.CTkFrame(card, fg_color="transparent")
            row.pack(fill="x", padx=8, pady=(0, 8))
            for idx, iid in enumerate(item_ids):
                self._build_item_chip(row, iid, idx, owned_set, adapt, numbered).pack(side="left", fill="x", expand=True, padx=2, pady=2)
                if idx < len(item_ids) - 1:
                    ctk.CTkLabel(row, text="›", font=("Segoe UI", 15, "bold"), text_color=GOLD).pack(side="left", padx=2)
        else:
            grid = ctk.CTkFrame(card, fg_color="transparent")
            grid.pack(fill="x", padx=8, pady=(0, 8))
            for c in range(columns):
                grid.grid_columnconfigure(c, weight=1)
            for idx, iid in enumerate(item_ids):
                chip = self._build_item_chip(grid, iid, idx, owned_set, adapt, numbered)
                chip.grid(row=idx // columns, column=idx % columns, sticky="ew", padx=3, pady=3)

    def _build_item_chip(
        self,
        parent: tk.Misc,
        iid: int,
        idx: int,
        owned_set: set[int],
        adapt: set[int],
        numbered: bool,
    ) -> ctk.CTkFrame:
        is_owned = iid in owned_set
        is_adapt = iid in adapt
        border_c = GREEN if is_owned else (CYAN if is_adapt else BORDER_SUBTLE)
        bg_c = "#0F2922" if is_owned else ("#102436" if is_adapt else BG_PANEL)
        box = ctk.CTkFrame(parent, fg_color=bg_c, border_width=1, border_color=border_c, corner_radius=6)
        icon = self._get_ctk_icon("item", iid, (28, 28))
        if icon:
            ctk.CTkLabel(box, image=icon, text="").pack(side="left", padx=(5, 5), pady=4)
        name = self.ddragon.get_item_name(iid)
        gold = self.ddragon.get_item_gold(iid)
        short_name = name if len(name) <= 16 else name[:14] + ".."
        prefix = f"#{idx + 1} " if numbered else ("★ " if is_adapt and not is_owned else "")
        lbl_txt = f"{prefix}{short_name}\n{gold}g" + (" ✓" if is_owned else "")
        ctk.CTkLabel(
            box,
            text=lbl_txt,
            font=("Segoe UI", 9, "bold" if (is_owned or is_adapt) else "normal"),
            text_color=GREEN if is_owned else (CYAN if is_adapt else TEXT_PRIMARY),
            justify="left",
        ).pack(side="left", padx=(0, 6), pady=3)
        return box

    def _render_coach_tab(self, plan: CoachActionPlan, guide: AdaptiveBuildGuide) -> None:
        for w in self.coach_scroll.winfo_children():
            w.destroy()

        # 1. 2x2 Live Tactical MMR HUD Grid (Updates in-place every 2.5s!)
        hud = ctk.CTkFrame(
            self.coach_scroll, fg_color="#0A1220", border_width=1, border_color=GOLD, corner_radius=8
        )
        hud.pack(fill="x", padx=6, pady=(6, 4))
        ctk.CTkLabel(
            hud, text=self._t("hud_title"), font=("Segoe UI", 10, "bold"), text_color=GOLD_BRIGHT
        ).pack(anchor="w", padx=10, pady=(6, 3))

        grid = ctk.CTkFrame(hud, fg_color="transparent")
        grid.pack(fill="x", padx=8, pady=(0, 8))
        grid.grid_columnconfigure(0, weight=1)
        grid.grid_columnconfigure(1, weight=1)

        def _tile(r: int, c: int, title: str, tcolor: str) -> ctk.CTkFrame:
            f = ctk.CTkFrame(grid, fg_color=BG_CARD, corner_radius=6)
            f.grid(row=r, column=c, sticky="nsew", padx=3, pady=3)
            ctk.CTkLabel(f, text=title, font=("Segoe UI", 9, "bold"), text_color=tcolor).pack(anchor="w", padx=8, pady=(5, 1))
            return f

        t_obj = _tile(0, 0, self._t("hud_obj"), CYAN)
        self._coach_obj_lbl = ctk.CTkLabel(
            t_obj,
            text=plan.objective_window_callout or self._t("hud_obj_def"),
            font=("Segoe UI", 10, "bold"),
            text_color=TEXT_PRIMARY,
            wraplength=210,
            justify="left",
        )
        self._coach_obj_lbl.pack(anchor="w", padx=8, pady=(0, 6))

        t_rec = _tile(0, 1, self._t("hud_recall"), GREEN)
        self._coach_recall_lbl = ctk.CTkLabel(
            t_rec,
            text=plan.recall_callout or self._t("hud_recall_def"),
            font=("Segoe UI", 10, "bold" if plan.recall_callout else "normal"),
            text_color=GREEN if plan.recall_callout else TEXT_MUTED,
            wraplength=210,
            justify="left",
        )
        self._coach_recall_lbl.pack(anchor="w", padx=8, pady=(0, 6))

        t_ally = _tile(1, 0, self._t("hud_ally"), GOLD_BRIGHT)
        self._coach_carry_lbl = ctk.CTkLabel(
            t_ally,
            text=plan.ally_carry_callout or self._t("hud_ally_def"),
            font=("Segoe UI", 10),
            text_color=TEXT_PRIMARY,
            wraplength=210,
            justify="left",
        )
        self._coach_carry_lbl.pack(anchor="w", padx=8, pady=(0, 6))

        t_thr = _tile(1, 1, self._t("hud_threat"), AMBER)
        self._coach_threat_lbl = ctk.CTkLabel(
            t_thr,
            text=plan.enemy_threat_callout or self._t("hud_threat_def"),
            font=("Segoe UI", 10),
            text_color=AMBER if plan.enemy_threat_callout else TEXT_MUTED,
            wraplength=210,
            justify="left",
        )
        self._coach_threat_lbl.pack(anchor="w", padx=8, pady=(0, 2))
        self._coach_disc_lbl = ctk.CTkLabel(
            t_thr,
            text=plan.death_discipline_callout or self._t("hud_disc_def"),
            font=("Segoe UI", 9),
            text_color=TEXT_MUTED,
            wraplength=210,
            justify="left",
        )
        self._coach_disc_lbl.pack(anchor="w", padx=8, pady=(0, 6))

        # 1b. Exclusive: Upcoming 60s Predictor Card
        self._coach_upcoming_lbl = None
        up_card = ctk.CTkFrame(
            self.coach_scroll, fg_color="#111C2D", border_width=1, border_color=CYAN, corner_radius=8
        )
        up_card.pack(fill="x", padx=6, pady=4)
        ctk.CTkLabel(
            up_card, text=self._t("hud_upcoming_title"), font=("Segoe UI", 10, "bold"), text_color=CYAN
        ).pack(anchor="w", padx=10, pady=(6, 2))
        up_txt = "\n".join(f"• {u}" for u in plan.upcoming_hints) if plan.upcoming_hints else self._t("hud_obj_def")
        self._coach_upcoming_lbl = ctk.CTkLabel(
            up_card, text=up_txt, font=("Segoe UI", 10, "bold"), text_color=TEXT_PRIMARY, wraplength=460, justify="left"
        )
        self._coach_upcoming_lbl.pack(anchor="w", padx=10, pady=(0, 8))

        # 1b2. Exclusive: Predictive Jungle Radar + 1-Click Start Side ([Auto | Bot | Top])
        self._coach_jg_risk_lbl = None
        self._coach_jg_head_lbl = None
        self._coach_jg_pred_lbl = None
        if self.live_game_state.active and plan.jungle_radar:
            jr = plan.jungle_radar
            rcol = RED if jr.risk_level == "HIGH" else (AMBER if jr.risk_level == "MED" else GREEN)
            jg_card = ctk.CTkFrame(
                self.coach_scroll, fg_color="#121A2A", border_width=1, border_color=rcol, corner_radius=8
            )
            jg_card.pack(fill="x", padx=6, pady=4)
            jg_top = ctk.CTkFrame(jg_card, fg_color="transparent")
            jg_top.pack(fill="x", padx=10, pady=(6, 2))
            ctk.CTkLabel(
                jg_top, text=self._t("hud_jg_radar"), font=("Segoe UI", 10, "bold"), text_color=GOLD_BRIGHT
            ).pack(side="left")

            for s_code, s_key in (("TOP", "jg_start_top"), ("BOT", "jg_start_bot"), ("AUTO", "jg_start_auto")):
                active_s = self._jg_start_side == s_code
                ctk.CTkButton(
                    jg_top,
                    text=self._t(s_key),
                    width=44,
                    height=20,
                    font=("Segoe UI", 9, "bold"),
                    fg_color=CYAN if active_s else "#1E293B",
                    text_color="#090D16" if active_s else TEXT_MUTED,
                    corner_radius=4,
                    command=lambda c=s_code: self._set_jg_start_side(c),
                ).pack(side="right", padx=2)
            ctk.CTkLabel(
                jg_top, text=self._t("jg_start_lbl"), font=("Segoe UI", 9), text_color=TEXT_MUTED
            ).pack(side="right", padx=(0, 4))

            self._coach_jg_risk_lbl = ctk.CTkLabel(
                jg_card, text=jr.risk_label, font=("Segoe UI", 10, "bold"), text_color=rcol
            )
            self._coach_jg_risk_lbl.pack(anchor="w", padx=10, pady=(0, 1))
            self._coach_jg_head_lbl = ctk.CTkLabel(
                jg_card, text=jr.headline, font=("Segoe UI", 10, "bold"), text_color=TEXT_PRIMARY, wraplength=460, justify="left"
            )
            self._coach_jg_head_lbl.pack(anchor="w", padx=10, pady=(0, 2))
            self._coach_jg_pred_lbl = ctk.CTkLabel(
                jg_card, text=jr.prediction, font=("Segoe UI", 9), text_color="#CBD5E1", wraplength=460, justify="left"
            )
            self._coach_jg_pred_lbl.pack(anchor="w", padx=10, pady=(0, 8))

        # 1c. Exclusive: Lane Item Gold Diff + Enemy Combat Item & Vision Audit (when live)
        self._coach_diff_lbl = None
        self._coach_scan_lbl = None
        if self.live_game_state.active:
            sc_card = ctk.CTkFrame(
                self.coach_scroll, fg_color=BG_CARD, border_width=1, border_color=BORDER_SUBTLE, corner_radius=8
            )
            sc_card.pack(fill="x", padx=6, pady=4)
            if plan.lane_diff_summary:
                ctk.CTkLabel(
                    sc_card, text=self._t("hud_lane_diff"), font=("Segoe UI", 10, "bold"), text_color=GOLD_BRIGHT
                ).pack(anchor="w", padx=10, pady=(6, 1))
                self._coach_diff_lbl = ctk.CTkLabel(
                    sc_card, text=plan.lane_diff_summary, font=("Segoe UI", 10, "bold"), text_color=TEXT_PRIMARY, wraplength=460, justify="left"
                )
                self._coach_diff_lbl.pack(anchor="w", padx=10, pady=(0, 5))
            ctk.CTkLabel(
                sc_card, text=self._t("hud_enemy_watch"), font=("Segoe UI", 10, "bold"), text_color=AMBER
            ).pack(anchor="w", padx=10, pady=(4, 1))
            scan_txt = "\n".join(plan.enemy_combat_watches) if plan.enemy_combat_watches else ""
            self._coach_scan_lbl = ctk.CTkLabel(
                sc_card, text=scan_txt, font=("Segoe UI", 10), text_color="#CBD5E1", wraplength=460, justify="left"
            )
            self._coach_scan_lbl.pack(anchor="w", padx=10, pady=(0, 8))

        # 2. Direct Lane Matchup Card (YOU vs OPPONENT) with glowing matchup verdict
        if plan.lane_opponent_id:
            scolor = GREEN if ("FAVOR" in plan.lane_status or "有利" in plan.lane_status) else (RED if ("TOUGH" in plan.lane_status or "DURA" in plan.lane_status or "DIFÍCIL" in plan.lane_status or "不利" in plan.lane_status) else AMBER)
            mcard = ctk.CTkFrame(
                self.coach_scroll, fg_color=BG_CARD, border_width=2, border_color=scolor, corner_radius=8
            )
            mcard.pack(fill="x", padx=6, pady=4)
            mrow = ctk.CTkFrame(mcard, fg_color="transparent")
            mrow.pack(fill="x", padx=10, pady=(8, 4))

            my_ic = self._get_ctk_icon("champion", guide.champ_id, (32, 32))
            opp_ic = self._get_ctk_icon("champion", plan.lane_opponent_id, (32, 32))
            if my_ic:
                ctk.CTkLabel(mrow, image=my_ic, text="").pack(side="left", padx=(0, 6))
            ctk.CTkLabel(
                mrow,
                text=f"{guide.champ_name}  vs  {plan.lane_opponent_name}",
                font=("Segoe UI", 13, "bold"),
                text_color=TEXT_PRIMARY,
            ).pack(side="left")
            if opp_ic:
                ctk.CTkLabel(mrow, image=opp_ic, text="").pack(side="left", padx=(6, 8))

            ctk.CTkLabel(
                mrow,
                text=plan.lane_status,
                font=("Segoe UI", 9, "bold"),
                fg_color="#1E293B",
                text_color=scolor,
                corner_radius=4,
                padx=7,
                pady=2,
            ).pack(side="right")

            ctk.CTkLabel(
                mcard,
                text=f"› {plan.matchup_tip}\n› {plan.laning_plan}",
                font=("Segoe UI", 11),
                text_color="#CBD5E1",
                wraplength=460,
                justify="left",
            ).pack(anchor="w", padx=10, pady=(0, 8))

        # 3. Live Phase & Pace Card (+ CS Tempo Progress Bar!)
        pcard = ctk.CTkFrame(
            self.coach_scroll, fg_color="#0E1E2E", border_width=1, border_color=CYAN, corner_radius=8
        )
        pcard.pack(fill="x", padx=6, pady=4)
        ctk.CTkLabel(
            pcard, text=plan.current_phase_title, font=("Segoe UI", 12, "bold"), text_color=CYAN
        ).pack(anchor="w", padx=10, pady=(8, 4))

        self._coach_pace_lbl = None
        self._coach_pace_bar = None
        if plan.live_pace_summary:
            self._coach_pace_lbl = ctk.CTkLabel(
                pcard,
                text=plan.live_pace_summary,
                font=("Segoe UI", 11, "bold"),
                text_color=GOLD_BRIGHT,
                wraplength=460,
                justify="left",
            )
            self._coach_pace_lbl.pack(anchor="w", padx=10, pady=(0, 3))
            mins_now = self.live_game_state.game_time / 60.0 if self.live_game_state.game_time > 0 else 1.0
            cspm_now = self.live_game_state.my_cs / max(1.0, mins_now)
            target_now = 4.0 if self.my_role == "SUPPORT" else (6.5 if self.my_role == "JUNGLE" else 8.0)
            self._coach_pace_bar = ctk.CTkProgressBar(
                pcard,
                height=6,
                corner_radius=3,
                fg_color="#08101A",
                progress_color=GREEN if cspm_now >= target_now - 0.8 else AMBER,
            )
            self._coach_pace_bar.set(max(0.04, min(1.0, cspm_now / max(1.0, target_now))))
            self._coach_pace_bar.pack(fill="x", padx=10, pady=(0, 5))

        for t in plan.current_phase_tasks:
            ctk.CTkLabel(
                pcard,
                text=f"☑ {t}",
                font=("Segoe UI", 11),
                text_color=TEXT_PRIMARY,
                wraplength=460,
                justify="left",
            ).pack(anchor="w", padx=10, pady=1)
        ctk.CTkFrame(pcard, fg_color="transparent", height=6).pack()

        sections = [
            (f"{self._t('win_con_title')} — {plan.team_identity}", plan.win_condition, GOLD_BRIGHT),
            (self._t("jungle_title"), plan.jungle_watch, AMBER),
            (self._t("spikes_title"), f"{plan.powerspikes}\n\n{plan.mid_late_plan}", TEXT_PRIMARY),
        ]
        if not plan.lane_opponent_id:
            sections.insert(
                2,
                (f"{self._t('lane_script_title')} ({guide.champ_name})", f"{plan.matchup_tip}\n\n{plan.laning_plan}", CYAN),
            )
        for title, body, color in sections:
            c = ctk.CTkFrame(self.coach_scroll, fg_color=BG_CARD, corner_radius=8)
            c.pack(fill="x", padx=6, pady=4)
            ctk.CTkLabel(c, text=title, font=("Segoe UI", 11, "bold"), text_color=color).pack(
                anchor="w", padx=10, pady=(8, 2)
            )
            ctk.CTkLabel(
                c,
                text=body,
                font=("Segoe UI", 11),
                text_color="#CBD5E1",
                wraplength=460,
                justify="left",
            ).pack(anchor="w", padx=10, pady=(0, 8))

        # Optional AI Coach Q&A
        if self.settings.llm_api_key:
            qcard = ctk.CTkFrame(self.coach_scroll, fg_color=BG_CARD, corner_radius=8)
            qcard.pack(fill="x", padx=6, pady=4)
            ctk.CTkLabel(
                qcard, text=self._t("ask_ai_title"), font=("Segoe UI", 11, "bold"), text_color=GOLD_BRIGHT
            ).pack(anchor="w", padx=10, pady=(8, 4))
            qrow = ctk.CTkFrame(qcard, fg_color="transparent")
            qrow.pack(fill="x", padx=10, pady=2)
            self.ai_q_entry = ctk.CTkEntry(
                qrow, placeholder_text=self._t("ask_ai_placeholder"), height=30
            )
            self.ai_q_entry.pack(side="left", fill="x", expand=True, padx=(0, 6))
            ctk.CTkButton(
                qrow, text=self._t("ask_btn"), width=60, height=30, fg_color=GOLD, text_color="#090D16", command=self._ask_ai
            ).pack(side="right")
            self.ai_ans_lbl = ctk.CTkLabel(
                qcard, text="", font=("Segoe UI", 11), text_color=TEXT_PRIMARY, wraplength=450, justify="left"
            )
            self.ai_ans_lbl.pack(anchor="w", padx=10, pady=(4, 8))

    def _update_compact_summary(self, guide: AdaptiveBuildGuide, plan: CoachActionPlan) -> None:
        nb = self.ddragon.get_item_name(guide.next_buy_id) if guide.next_buy_id else self._t("full_build")
        if self.live_game_state.active and guide.next_buy_id:
            needed = max(0, self.ddragon.get_item_gold(guide.next_buy_id) - int(self.live_game_state.my_gold))
            nb_str = f"{nb} ({self._t('compact_buy_now')})" if needed == 0 else f"{nb} (-{((needed + 49) // 50) * 50}g)"
            upcoming = compute_upcoming_hints(self.ddragon, self.my_role, self.live_game_state, jg_start_side=self._jg_start_side)
            callouts = compute_live_callouts(self.ddragon, self.my_role, self.live_game_state, next_buy_id=guide.next_buy_id)
            priority = (upcoming[0] if upcoming else "") or callouts["recall"] or callouts["objective_window"]
            self._set_label_if_changed(
                self.compact_lbl,
                f"{guide.champ_name} ({guide.role}) | {nb_str} | {priority[:54]}",
            )
            return
        first_task = plan.current_phase_tasks[0] if plan.current_phase_tasks else ""
        self._set_label_if_changed(
            self.compact_lbl,
            f"{guide.champ_name} ({guide.role}) | {self._t('compact_next')}: {nb} | {first_task[:52]}",
        )

    # ------------------------------------------------------------------
    # Actions & Settings Handlers
    # ------------------------------------------------------------------
    def _import_runes_to_client(self, guide: AdaptiveBuildGuide) -> None:
        self.rune_import_status_lbl.configure(text=self._t("importing_runes"))

        def _work() -> None:
            ok, msg = self.riot_local.push_rune_page(
                f"ApexCoach {guide.champ_name}",
                guide.primary_tree,
                guide.secondary_tree,
                guide.perks,
            )
            self.after(
                0,
                lambda: self.rune_import_status_lbl.configure(
                    text=msg, text_color=GREEN if ok else AMBER
                ),
            )

        threading.Thread(target=_work, daemon=True).start()

    def _fetch_challenger_sample(self, champ_id: str) -> None:
        self.chal_lbl.configure(text=self._t("chal_querying", champ=self.ddragon.get_champion_name(champ_id)))

        def _work() -> None:
            ok, res = fetch_challenger_build_sample(
                self.settings.riot_api_key, self.settings.riot_region, champ_id
            )
            if ok:
                matches = res["matches"]
                wins = res["wins"]
                items_str = ", ".join(
                    f"{self.ddragon.get_item_name(iid)} ({cnt}x)"
                    for iid, cnt in res["top_items"][:5]
                )
                msg = self._t(
                    "chal_sample",
                    matches=matches,
                    wins=wins,
                    items=items_str or self._t("chal_no_games"),
                )
            else:
                msg = str(res.get("error", self._t("chal_failed")))
            self.after(0, lambda: self.chal_lbl.configure(text=msg, text_color=CYAN if ok else AMBER))

        threading.Thread(target=_work, daemon=True).start()

    def _ask_ai(self) -> None:
        question = self.ai_q_entry.get().strip()
        if not question:
            return
        self.ai_ans_lbl.configure(text=self._t("thinking"), text_color=CYAN)
        allies_str = ", ".join(c for c in self.allies if c) or "Unknown"
        enemies_str = ", ".join(c for c in self.enemies if c) or "Unknown"
        ctx = (
            f"Patch {self.ddragon.version} | Role: {self.my_role} | My Champ: {self.my_champ or 'Undecided'} | "
            f"Allies: {allies_str} | Enemies: {enemies_str}"
        )

        def _work() -> None:
            ok, ans = ask_optional_ai_coach(
                self.settings.llm_provider, self.settings.llm_api_key, question, ctx
            )
            self.after(0, lambda: self.ai_ans_lbl.configure(text=ans, text_color=TEXT_PRIMARY if ok else AMBER))

        threading.Thread(target=_work, daemon=True).start()

    def _on_opacity_change(self, val: float) -> None:
        self.settings.opacity = float(val)
        self.attributes("-alpha", self.settings.opacity)
        self.settings_mgr.save(self.settings)

    def _add_comfort_champ(self) -> None:
        def _done(cid: Optional[str]) -> None:
            if cid and cid not in self.settings.preferred_champions:
                self.settings.preferred_champions.append(cid)
                self._save_preferences()
                self.pref_champs_lbl.configure(
                    text=self._t("comfort_lbl", list=", ".join(self.settings.preferred_champions))
                )
                self._refresh_all_views()

        ChampionPickerDialog(
            self,
            self.ddragon,
            self._t("select_you"),
            _done,
            allow_clear=False,
            lang=self.settings.language,
        )

    def _clear_comfort_champs(self) -> None:
        self.settings.preferred_champions.clear()
        self._save_preferences()
        self.pref_champs_lbl.configure(
            text=self._t("comfort_lbl", list=self._t("none_set"))
        )
        self._refresh_all_views()

    def _save_preferences(self) -> None:
        self.settings.include_hard_champs = bool(self.hard_champs_var.get())
        self.settings.riot_api_key = self.riot_key_entry.get().strip()
        self.settings.riot_region = self.region_menu.get()
        self.settings.llm_api_key = self.llm_key_entry.get().strip()
        self.settings.llm_provider = self.llm_provider_menu.get()
        self.settings_mgr.save(self.settings)
        self._refresh_all_views()


def main() -> None:
    try:
        app = LoLCoachOverlayApp()
        app.mainloop()
    except Exception:
        import traceback

        log_path = Path(__file__).resolve().parent / "overlay_error.log"
        log_path.write_text(traceback.format_exc(), encoding="utf-8")
        raise


if __name__ == "__main__":
    main()
