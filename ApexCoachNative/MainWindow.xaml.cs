using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ApexCoach.Interop;
using ApexCoach.Models;
using ApexCoach.Services;

namespace ApexCoach;

public partial class MainWindow : Window
{
    private static readonly string[] Roles = { "TOP", "JUNGLE", "MID", "ADC", "SUPPORT" };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Brush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Color> ColorCache = new(StringComparer.OrdinalIgnoreCase);

    private static Brush HexBrush(string hex) => BrushCache.GetOrAdd(hex, h =>
    {
        var b = new SolidColorBrush(HexColor(h));
        b.Freeze();
        return b;
    });

    private static Color HexColor(string hex) => ColorCache.GetOrAdd(hex, h =>
        (Color)ColorConverter.ConvertFromString(h)!);

    private readonly string _baseDir;
    private readonly string _cacheDir;
    private readonly string _settingsPath;

    private readonly LocalizationService _i18n = new();
    private readonly KnowledgeBaseRoot _kb;
    private readonly DataDragonService _dd;
    private readonly RiotLocalService _riotLocal = new();
    private readonly HighEloBuildService _highElo;
    private readonly MetaSyncService _metaSync;
    private readonly CoachEngine _engine;
    private readonly FeedbackService _feedback;
    private OverlaySettings _settings;
    private bool _wasInLiveMatch;
    private PostMatchContext? _lastMatchCtx;
    private bool _fbHelpful = true;
    private readonly HashSet<string> _fbTags = new(StringComparer.OrdinalIgnoreCase);
    private bool _textInputFocused;
    private int _fbBannerSeq;

    private string _myRole = "MID";
    private string? _myChamp;
    private readonly string?[] _allies = new string?[4];
    private readonly string?[] _enemies = new string?[5];
    private List<string> _bans = new();
    private bool _autoSync = true;
    private string _metaRoleFilter = "ALL";
    private bool _metaChangedOnly;
    private string _jgStartSide = "AUTO";
    private string _activeTab = "Picks";

    private ChampSelectState _csState = new();
    private LiveGameState _liveState = new();
    private string _lastSyncSig = "";
    private string _lastMajorItems = "";
    private bool _isCompact;
    private bool _isHidden;
    private bool _isClickThrough;
    private bool _isHovered;
    private bool _pendingRebuildOnLeave;
    private double _savedHeight = 790;
    private double _savedWidth = 560;
    private double _singleTabWidth = 560;

    private List<PickRecommendation> _cachedRecs = new();
    private DraftHealthReport? _draftHealth;
    private AdaptiveBuildGuide? _currentGuide;
    private CoachActionPlan? _currentPlan;
    private List<MetaHeroEntry> _cachedMetaList = new();
    private readonly Dictionary<string, bool> _dirtyTabs = new()
    {
        ["Picks"] = true, ["Meta"] = true, ["Build"] = true, ["Coach"] = true,
    };
    private readonly Dictionary<string, string> _tabSigs = new()
    {
        ["Picks"] = "", ["Meta"] = "", ["Build"] = "", ["Coach"] = "",
    };

    private readonly Button[] _allyBtns = new Button[4];
    private readonly Button[] _enemyBtns = new Button[5];

    // Live in-place UI references (zero rebuild lag!)
    private TextBlock? _nextBuyLbl;
    private ProgressBar? _nextBuyBar;
    private Border? _nextBuyBorder;
    private Border? _coachBuildDock;
    private TextBlock? _coachNextBuyLbl;
    private ProgressBar? _coachNextBuyBar;
    private Border? _coachNextBuyBorder;
    private TextBlock? _paceLbl;
    private ProgressBar? _paceBar;
    private TextBlock? _objLbl;
    private TextBlock? _recallLbl;
    private TextBlock? _allyLbl;
    private TextBlock? _threatLbl;
    private TextBlock? _discLbl;
    private TextBlock? _upcomingLbl;
    private TextBlock? _jgRiskLbl;
    private TextBlock? _jgHeadLbl;
    private TextBlock? _jgPredLbl;
    private TextBlock? _diffLbl;
    private TextBlock? _scanLbl;
    private TextBlock? _runeStatusLbl;

    private readonly DispatcherTimer _pollTimer = new();
    private readonly DispatcherTimer _hotkeyTimer = new();
    private bool _pollRunning;
    private bool _computing;
    private bool _recomputePending;
    private bool _recomputeForce;
    private int _refreshSeq;
    private bool _wasShowKeyDown;
    private bool _wasGhostKeyDown;
    private bool _uiInitialized;

    public MainWindow()
    {
        InitializeComponent();

        _baseDir = AppContext.BaseDirectory;
        string assetsDir = Path.Combine(_baseDir, "Assets");
        _cacheDir = ResolveDataCacheDir();
        _settingsPath = Path.Combine(_cacheDir, "settings.json");

        _settings = OverlaySettings.Load(_settingsPath);
        _myRole = Roles.Contains(_settings.PreferredRole) ? _settings.PreferredRole : "MID";

        _i18n.Load(assetsDir);
        _kb = JsonSerializer.Deserialize<KnowledgeBaseRoot>(File.ReadAllText(Path.Combine(assetsDir, "knowledge_base.json")))
              ?? new KnowledgeBaseRoot();
        _dd = new DataDragonService(_cacheDir);
        _highElo = new HighEloBuildService(_cacheDir);
        _metaSync = new MetaSyncService(_cacheDir, _kb, _i18n);
        _engine = new CoachEngine(_kb, _i18n);
        _feedback = new FeedbackService(_cacheDir);

        Opacity = Math.Clamp(_settings.Opacity, 0.45, 1.0);
        Topmost = _settings.AlwaysOnTop;

        BuildSlotButtons();
        BuildMetaFilterButtons();
        SyncSettingsControls();
        _uiInitialized = true;

        ApplyStaticTranslations();
        SwitchTab("Picks");

        SourceInitialized += (_, _) =>
        {
            Win32Overlay.ApplyOverlayStyles(this, _settings.AlwaysOnTop, _isClickThrough);
            StartTimers();
            _ = InitializeAssetsAsync();
        };

        AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(Window_PreviewMouseDown), true);
        Deactivated += (_, _) => ReleaseTextInputFocus();
    }

    private string ResolveDataCacheDir()
    {
        static bool CanWriteDir(string dirPath)
        {
            try
            {
                Directory.CreateDirectory(dirPath);
                var probe = Path.Combine(dirPath, $".write_test_{Environment.ProcessId}");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        var localSeed = Path.Combine(_baseDir, "data_cache");
        if (Directory.Exists(localSeed) && CanWriteDir(localSeed))
            return localSeed;

        var dir = new DirectoryInfo(_baseDir);
        for (int i = 0; i < 5 && dir?.Parent != null; i++)
        {
            dir = dir.Parent;
            var candidate = Path.Combine(dir.FullName, "data_cache");
            if (Directory.Exists(candidate) && CanWriteDir(candidate))
                return candidate;
        }

        if (CanWriteDir(localSeed))
            return localSeed;

        var userDataCache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HopeDiff",
            "data_cache");
        Directory.CreateDirectory(userDataCache);

        if (Directory.Exists(localSeed))
        {
            try
            {
                foreach (var srcFile in Directory.EnumerateFiles(localSeed))
                {
                    var name = Path.GetFileName(srcFile);
                    if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("feedback_log.jsonl", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var dst = Path.Combine(userDataCache, name);
                    if (!File.Exists(dst))
                        File.Copy(srcFile, dst, false);
                }
            }
            catch { }
        }

        return userDataCache;
    }

    private string T(string key, params (string K, object? V)[] args) => _i18n.Tr(_settings.Language, key, args);

    private void BuildSlotButtons()
    {
        AlliesPanel.Children.Clear();
        for (int i = 0; i < 4; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Width = 36, Height = 36, Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(1),
                Style = (Style)FindResource("HextechBtn"), BorderBrush = HexBrush("#1F6B4E"),
                Content = "+", FontWeight = FontWeights.Bold, FontSize = 12, Foreground = HexBrush("#2EE58A"),
            };
            btn.Click += (_, _) => PickAlly(idx);
            _allyBtns[i] = btn;
            AlliesPanel.Children.Add(btn);
        }

        EnemiesPanel.Children.Clear();
        for (int i = 0; i < 5; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Width = 36, Height = 36, Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(1),
                Style = (Style)FindResource("HextechBtn"), BorderBrush = HexBrush("#6B2432"),
                Content = "+", FontWeight = FontWeights.Bold, FontSize = 12, Foreground = HexBrush("#FF5A67"),
            };
            btn.Click += (_, _) => PickEnemy(idx);
            _enemyBtns[i] = btn;
            EnemiesPanel.Children.Add(btn);
        }
    }

    private void BuildMetaFilterButtons()
    {
        MetaFilterPanel.Children.Clear();
        foreach (var r in new[] { "ALL", "TOP", "JUNGLE", "MID", "ADC", "SUPPORT" })
        {
            string code = r;
            var btn = new Button
            {
                Content = code == "JUNGLE" ? "JG" : (code == "SUPPORT" ? "SUP" : code),
                FontSize = 9.5, Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(0, 0, 3, 0),
                Style = (Style)FindResource("HextechBtn"), Tag = code,
            };
            btn.Click += (_, _) =>
            {
                _metaRoleFilter = code;
                HighlightMetaFilters();
                RefreshAllViews();
            };
            MetaFilterPanel.Children.Add(btn);
        }
        HighlightMetaFilters();
    }

    private void HighlightMetaFilters()
    {
        foreach (Button b in MetaFilterPanel.Children)
        {
            bool active = (b.Tag as string) == _metaRoleFilter;
            b.Background = HexBrush(active ? "#D4A438" : "#18263D");
            b.Foreground = HexBrush(active ? "#060910" : "#CBD5E1");
        }
    }

    private void SyncSettingsControls()
    {
        OpacitySlider.Value = _settings.Opacity;
        HardChampsChk.IsChecked = _settings.IncludeHardChamps;
        PostMatchPromptChk.IsChecked = _settings.PostMatchPromptEnabled;
        if (!string.IsNullOrEmpty(_settings.FeedbackWebhookUrl)) FbWebhookBox.Text = _settings.FeedbackWebhookUrl;
        if (!string.IsNullOrEmpty(_settings.RiotApiKey)) RiotKeyBox.Password = _settings.RiotApiKey;
        foreach (ComboBoxItem item in HotkeyCombo.Items)
        {
            if ((item.Content as string) == _settings.Hotkey) { HotkeyCombo.SelectedItem = item; break; }
        }
        foreach (ComboBoxItem item in RegionCombo.Items)
        {
            if ((item.Content as string) == _settings.RiotRegion) { RegionCombo.SelectedItem = item; break; }
        }
    }

    private void StartTimers()
    {
        _pollTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _pollTimer.Tick += async (_, _) => await PollRiotApisAsync();
        _pollTimer.Start();

        _hotkeyTimer.Interval = TimeSpan.FromMilliseconds(120);
        _hotkeyTimer.Tick += (_, _) =>
        {
            bool showDown = Win32Overlay.IsKeyDown(_settings.Hotkey);
            if (showDown && !_wasShowKeyDown) ToggleVisibility();
            _wasShowKeyDown = showDown;

            bool ghostDown = Win32Overlay.IsVkDown(0x76); // F7
            if (ghostDown && !_wasGhostKeyDown) ToggleClickThrough();
            _wasGhostKeyDown = ghostDown;
        };
        _hotkeyTimer.Start();
    }

    private async Task InitializeAssetsAsync()
    {
        try
        {
            if (_dd.TryLoadDiskCache(_settings.Language))
            {
                _metaSync.EnsureLocale(_settings.Language);
                PatchInfoLbl.Text = T("active_patch_lbl", ("ver", _dd.Version), ("patch", _metaSync.Snapshot.PatchLabel));
                SetLabelIfChanged(StatusPillLbl, T("patch_ready", ("ver", _dd.Version)), "#00E5D1");

                RefreshAllViews();
                _ = PollRiotApisAsync();
                _ = CheckPatchUpdateBackgroundAsync();
                _ = SyncMetaAsync(false);
                return;
            }

            SetLabelIfChanged(StatusPillLbl, T("loading_data"), "#FFB020");
            await _dd.LoadAsync(false, _settings.Language);
            _metaSync.EnsureLocale(_settings.Language);
            PatchInfoLbl.Text = T("active_patch_lbl", ("ver", _dd.Version), ("patch", _metaSync.Snapshot.PatchLabel));
            SetLabelIfChanged(StatusPillLbl, T("patch_ready", ("ver", _dd.Version)), "#00E5D1");

            RefreshAllViews();
            _ = PollRiotApisAsync();
            _ = SyncMetaAsync(false);
        }
        catch (Exception ex)
        {
            SetLabelIfChanged(StatusPillLbl, T("data_err", ("exc", ex.Message)), "#FF5A67");
        }
    }

    private async Task CheckPatchUpdateBackgroundAsync()
    {
        try
        {
            if (await _dd.CheckForNewerPatchAsync(_settings.Language))
            {
                PatchInfoLbl.Text = T("active_patch_lbl", ("ver", _dd.Version), ("patch", _metaSync.Snapshot.PatchLabel));
                SetLabelIfChanged(StatusPillLbl, T("patch_ready", ("ver", _dd.Version)), "#00E5D1");
                foreach (var k in _tabSigs.Keys.ToList()) { _tabSigs[k] = ""; _dirtyTabs[k] = true; }
                RefreshAllViews();
            }
        }
        catch { }
    }

    private async Task SyncMetaAsync(bool force)
    {
        SetLabelIfChanged(MetaSyncLbl, T("meta_syncing"), "#00E5D1");
        try
        {
            var prev = _metaSync.Snapshot.SyncedAt;
            var snap = await _metaSync.SyncLiveMetaAsync(_dd, _settings.RiotApiKey, _settings.RiotRegion, force, _highElo);
            PatchInfoLbl.Text = T("active_patch_lbl", ("ver", _dd.Version), ("patch", snap.PatchLabel));
            SetLabelIfChanged(MetaSyncLbl, T("meta_updated", ("src", snap.SourceSummary), ("n", snap.ChampionChanges.Count)), "#00E5D1");
            if (Math.Abs(snap.SyncedAt - prev) > 0.1 || force) RefreshAllViews();
        }
        catch (Exception ex)
        {
            SetLabelIfChanged(MetaSyncLbl, T("cached_meta", ("exc", ex.Message)), "#94A3B8");
        }
    }

    private async Task PollRiotApisAsync()
    {
        if (_pollRunning || !_dd.Loaded) return;
        _pollRunning = true;
        try
        {
            var liveTask = Task.Run(() => _riotLocal.GetLiveGameStateAsync(_myChamp));
            var live = await liveTask;
            var cs = new ChampSelectState { Active = false };
            bool lcuOk = false;

            if (!live.Active)
            {
                cs = await Task.Run(() => _riotLocal.GetChampSelectStateAsync());
                lcuOk = cs.Active || await Task.Run(() => _riotLocal.IsLcuConnectedAsync());
            }

            _liveState = live;
            _csState = cs;

            if (live.Active)
            {
                _wasInLiveMatch = true;
                int mm = (int)(live.GameTime / 60.0);
                int ss = ((int)(live.GameTime % 60.0) / 5) * 5;
                string txt = _isHovered ? T("reading_paused") : T("live_status", ("mm", mm), ("ss", ss));
                SetLabelIfChanged(StatusPillLbl, txt, _isHovered ? "#00E5D1" : "#2EE58A");
                if (_autoSync) SyncFromLiveGame(live);

                if (live.GameTime >= 120)
                {
                    _lastMatchCtx = new PostMatchContext
                    {
                        ChampId = _myChamp ?? "",
                        ChampName = _currentGuide?.ChampName ?? _dd.GetChampionName(_myChamp ?? ""),
                        Role = _myRole,
                        GameTime = live.GameTime,
                        Kills = live.MyKills,
                        Deaths = live.MyDeaths,
                        Assists = live.MyAssists,
                        SourceBadge = _currentGuide?.SourceBadge ?? "",
                        BestBuild = _currentGuide?.BestBuildHeadline ?? "",
                        Allies = _allies.Where(c => !string.IsNullOrEmpty(c)).Select(c => _dd.GetChampionName(c!)).ToList(),
                        Enemies = _enemies.Where(c => !string.IsNullOrEmpty(c)).Select(c => _dd.GetChampionName(c!)).ToList(),
                        PatchVersion = _dd.Version,
                        Language = _settings.Language,
                    };
                }
            }
            else if (_wasInLiveMatch)
            {
                _wasInLiveMatch = false;
                if (_lastMatchCtx != null && _settings.PostMatchPromptEnabled)
                    OpenFeedbackBanner(_lastMatchCtx);
            }

            if (!live.Active && cs.Active)
            {
                SetLabelIfChanged(StatusPillLbl, T("cs_status", ("phase", cs.Phase)), "#F5CE6B");
                if (_autoSync) SyncFromChampSelect(cs);
            }
            else if (lcuOk)
            {
                SetLabelIfChanged(StatusPillLbl, T("client_connected"), "#00E5D1");
            }
            else
            {
                SetLabelIfChanged(StatusPillLbl, T("manual_draft"), "#94A3B8");
            }
        }
        catch { }
        finally { _pollRunning = false; }
    }

    private void SyncFromChampSelect(ChampSelectState cs)
    {
        string allySig = string.Join(",", cs.Allies.Select(m => $"{m.ChampKey}:{m.HoverKey}"));
        string enemySig = string.Join(",", cs.Enemies.Select(m => $"{m.ChampKey}:{m.HoverKey}"));
        string sig = $"CS:{cs.MyRole}:{cs.MyChampKey}:{cs.MyHoverKey}:{allySig}:{enemySig}:{string.Join(",", cs.Bans)}";
        if (sig == _lastSyncSig) return;
        _lastSyncSig = sig;

        if (Roles.Contains(cs.MyRole) && cs.MyRole != _myRole) _myRole = cs.MyRole;
        var myCid = _dd.ResolveChampionId(cs.MyChampKey > 0 ? cs.MyChampKey : cs.MyHoverKey);
        if (!string.IsNullOrEmpty(myCid)) _myChamp = myCid;

        var aList = cs.Allies.Select(m => _dd.ResolveChampionId(m.ChampKey > 0 ? m.ChampKey : m.HoverKey))
            .Where(c => !string.IsNullOrEmpty(c) && c != _myChamp).Take(4).ToList();
        for (int i = 0; i < 4; i++) _allies[i] = i < aList.Count ? aList[i] : null;

        var eList = cs.Enemies.Select(m => _dd.ResolveChampionId(m.ChampKey > 0 ? m.ChampKey : m.HoverKey))
            .Where(c => !string.IsNullOrEmpty(c)).Take(5).ToList();
        for (int i = 0; i < 5; i++) _enemies[i] = i < eList.Count ? eList[i] : null;

        _bans = cs.Bans.Select(b => _dd.ResolveChampionId(b)).Where(c => !string.IsNullOrEmpty(c)).Cast<string>().ToList();
        RefreshAllViews(forceRender: false);
    }

    private static int PhaseBucket(double gt)
    {
        double m = gt / 60.0;
        if (m < 1.5) return 0;
        if (m < 5.5) return 1;
        if (m < 14.0) return 2;
        if (m < 24.0) return 3;
        return 4;
    }

    private static readonly HashSet<int> ConsumableIds = new() { 2003, 2010, 2031, 2033, 2055, 3340, 3363, 3364 };

    private string TrackedItemSig(IEnumerable<int> items) =>
        string.Join(",", items.Where(i => !ConsumableIds.Contains(i) && (CoachEngine.IsFinishedBoot(_dd, i) || _dd.GetItemGold(CoachEngine.NormalizeBaseItemId(i)) >= 300)).OrderBy(x => x));

    private void SyncFromLiveGame(LiveGameState live)
    {
        var major = TrackedItemSig(live.MyItems);
        var fed = string.Join(",", live.Enemies.Select(p => $"{p.RawChampionName}:{p.Kills >= 4 && p.Kills >= p.Deaths + 2}"));
        var roster = $"{live.MyChampion}|{string.Join(",", live.Allies.Select(p => p.RawChampionName))}|{string.Join(",", live.Enemies.Select(p => p.RawChampionName))}";
        var sig = $"LIVE:{roster}:{live.MyRole}:{major}:{fed}:{PhaseBucket(live.GameTime)}";

        if (sig != _lastSyncSig)
        {
            bool enteringMatch = !_lastSyncSig.StartsWith("LIVE:", StringComparison.Ordinal);
            bool majorChanged = !string.Equals(major, _lastMajorItems, StringComparison.Ordinal);
            _lastSyncSig = sig;
            _lastMajorItems = major;
            if (Roles.Contains(live.MyRole) && live.MyRole != _myRole) _myRole = live.MyRole;
            var myCid = _dd.ResolveChampionId(live.MyChampion);
            if (!string.IsNullOrEmpty(myCid)) _myChamp = myCid;

            var aList = live.Allies.Select(p => _dd.ResolveChampionId(string.IsNullOrEmpty(p.RawChampionName) ? p.ChampionName : p.RawChampionName))
                .Where(c => !string.IsNullOrEmpty(c) && c != _myChamp).Take(4).ToList();
            for (int i = 0; i < 4; i++) _allies[i] = i < aList.Count ? aList[i] : null;

            var eList = live.Enemies.Select(p => _dd.ResolveChampionId(string.IsNullOrEmpty(p.RawChampionName) ? p.ChampionName : p.RawChampionName))
                .Where(c => !string.IsNullOrEmpty(c)).Take(5).ToList();
            for (int i = 0; i < 5; i++) _enemies[i] = i < eList.Count ? eList[i] : null;

            if (enteringMatch && (_activeTab == "Picks" || _activeTab == "Meta"))
                SwitchTab("Coach");

            RefreshAllViews(forceRender: enteringMatch || majorChanged);
            return;
        }
        UpdateLiveLabelsInPlace();
    }

    private void ApplyStaticTranslations()
    {
        TitleLbl.Text = "◆ " + T("app_title");
        PinBtn.Content = _settings.AlwaysOnTop ? T("pin") : T("unpin");
        HotkeyHintLbl.Text = _isClickThrough ? T("ghost_on") : T("hide_hint", ("hk", _settings.Hotkey));

        TabBtnPicks.Content = T("tab_picks");
        TabBtnMeta.Content = T("tab_meta");
        TabBtnBuild.Content = T("tab_build");
        TabBtnCoach.Content = T("tab_coach");
        TabBtnSplit.Content = T("tab_split");
        TabBtnSettings.Content = T("tab_settings");

        AutoSyncChk.Content = T("autosync");
        ResetBtn.Content = T("reset");
        YouLbl.Text = T("you");
        AlliesLbl.Text = T("allies");
        EnemiesLbl.Text = T("enemies");

        MetaSyncBtn.Content = T("sync_now");
        MetaChangedChk.Content = T("patch_shifts_chk");

        SettingsDataHdr.Text = T("settings_data");
        SettingsLangLbl.Text = T("language_lbl");
        RefreshPatchBtn.Content = T("refresh_patch");
        SettingsOvHdr.Text = T("settings_overlay");
        OpacityLbl.Text = T("opacity_lbl");
        HotkeyLbl.Text = T("hotkey_lbl");
        HardChampsChk.Content = T("hard_champs_chk");
        var pool = _settings.PreferredChampions.Count > 0
            ? string.Join(", ", _settings.PreferredChampions.Select(c => _dd.Loaded ? _dd.GetChampionName(c) : c))
            : T("none_set");
        ComfortLbl.Text = T("comfort_lbl", ("list", pool));
        AddComfortBtn.Content = T("add_btn");
        ClearComfortBtn.Content = T("clear_btn");
        SettingsApiHdr.Text = T("settings_apis");
        ApiSubLbl.Text = T("api_sub");
        RegionLbl.Text = T("riot_region_lbl");
        SaveSettingsBtn.Content = T("save_btn");

        FbYesBtn.Content = T("fb_helpful");
        FbNoBtn.Content = T("fb_not_helpful");
        FbTagBuild.Content = T("fb_tag_build");
        FbTagBoots.Content = T("fb_tag_boots");
        FbTagCounters.Content = T("fb_tag_counters");
        FbTagRadar.Content = T("fb_tag_radar");
        FbTagBug.Content = T("fb_tag_bug");
        FbCommentHintLbl.Text = T("fb_comment_hint");
        FbSendBtn.Content = T("fb_send");
        FbSettingsHdr.Text = T("fb_settings_hdr");
        FbSettingsSub.Text = T("fb_settings_sub");
        PostMatchPromptChk.Content = T("fb_prompt_chk");
        FbWebhookLbl.Text = T("fb_webhook_lbl");
        FbOpenSettingsBtn.Content = T("fb_open_btn");
        SaveFeedbackSettingsBtn.Content = T("save_btn");
        UpdateFeedbackTitle();
        HighlightFeedbackButtons();

        if (!_liveState.Active)
            SetLabelIfChanged(LiveHintLbl, T("live_hint_idle"), "#00E5D1");

        // Highlight active language pills (header + settings)
        var langBtns = new (Button Btn, string Code)[]
        {
            (LangBtnPt, "pt_BR"), (LangBtnEn, "en_US"), (LangBtnEs, "es_ES"), (LangBtnJa, "ja_JP"),
            (SetLangPt, "pt_BR"), (SetLangEn, "en_US"), (SetLangEs, "es_ES"), (SetLangJa, "ja_JP"),
        };
        foreach (var (b, code) in langBtns)
        {
            bool active = code == _settings.Language;
            b.Background = HexBrush(active ? "#D4A438" : "Transparent");
            b.Foreground = HexBrush(active ? "#060910" : "#94A3B8");
        }
    }

    private async void RefreshAllViews(bool forceRender = true)
    {
        if (!_dd.Loaded) return;
        HighlightRoles();
        RenderDraftSlots();

        if (_computing)
        {
            _recomputePending = true;
            if (forceRender) _recomputeForce = true;
            return;
        }
        _computing = true;
        int mySeq = ++_refreshSeq;

        try
        {
            var allyIds = _allies.Where(c => !string.IsNullOrEmpty(c)).Cast<string>().ToList();
            var enemyIds = _enemies.Where(c => !string.IsNullOrEmpty(c)).Cast<string>().ToList();

            string picksSig = $"{_settings.Language}|{_myRole}|{_myChamp}|{string.Join(",", allyIds)}|{string.Join(",", enemyIds)}|{string.Join(",", _bans)}|{string.Join(",", _settings.PreferredChampions)}|{_settings.IncludeHardChamps}|{_metaSync.Snapshot.SyncedAt}";
            bool needPicks = picksSig != _tabSigs["Picks"] || _cachedRecs.Count == 0;
            if (needPicks) _tabSigs["Picks"] = picksSig;

            string metaSig = $"{_settings.Language}|{_metaRoleFilter}|{_metaChangedOnly}|{_metaSync.Snapshot.SyncedAt}";
            bool needMeta = metaSig != _tabSigs["Meta"] || _cachedMetaList.Count == 0;
            if (needMeta) _tabSigs["Meta"] = metaSig;

            var preTarget = _myChamp ?? (_cachedRecs.FirstOrDefault()?.ChampId ?? "Ahri");
            var preOpp = _engine.ResolveLaneOpponent(_dd, _myRole, enemyIds, _liveState);
            var preHe = _highElo.TryGetCached(preTarget, _myRole, preOpp) ?? _highElo.TryGetStaleDiskFallback(preTarget, _myRole, preOpp);
            var liveItems = _liveState.Active ? TrackedItemSig(_liveState.MyItems) : "";
            var fedSig = _liveState.Active
                ? string.Join(",", _liveState.Enemies.Select(p => $"{p.RawChampionName}:{p.Kills >= 4 && p.Kills >= p.Deaths + 2}"))
                : "";
            string buildSig = $"{_settings.Language}|{preTarget}|{_myRole}|{preOpp}|{string.Join(",", enemyIds)}|{liveItems}|{fedSig}|{_myChamp == null}|{preHe?.FetchedAt ?? 0}";
            bool needGuide = needPicks || buildSig != _tabSigs["Build"] || _currentGuide == null;

            int pb = _liveState.Active ? PhaseBucket(_liveState.GameTime) : -1;
            string coachSig = $"{_settings.Language}|{preTarget}|{_myRole}|{string.Join(",", allyIds)}|{string.Join(",", enemyIds)}|{pb}|{fedSig}|{_jgStartSide}";
            bool needCoach = needGuide || coachSig != _tabSigs["Coach"] || _currentPlan == null;

            if (!needPicks && !needMeta && !needGuide && !needCoach)
            {
                if (_highElo.TryGetCached(preTarget, _myRole, preOpp) == null)
                    _ = EnsureHighEloBuildAsync(preTarget, _myRole, preOpp);
                RenderActiveTabIfDirty(forceRender);
                return;
            }

            string? needsHighEloFetchFor = null;
            string? needsHighEloOpp = null;
            // Compute off the UI thread (zero lag!)
            await Task.Run(() =>
            {
                if (needPicks)
                {
                    _cachedRecs = _engine.RecommendPicks(_dd, _myRole, allyIds, enemyIds, _bans, _settings.PreferredChampions, _settings.IncludeHardChamps, 6, _metaSync);
                    var fullAllies = new List<string>(allyIds);
                    if (!string.IsNullOrEmpty(_myChamp) && !fullAllies.Contains(_myChamp)) fullAllies.Add(_myChamp);
                    _draftHealth = _engine.AnalyzeDraftHealth(_dd, fullAllies, enemyIds);
                    _dirtyTabs["Picks"] = true;
                }
                string target = _myChamp ?? (_cachedRecs.FirstOrDefault()?.ChampId ?? "Ahri");
                string laneOpp = _engine.ResolveLaneOpponent(_dd, _myRole, enemyIds, _liveState);
                var freshHe = _highElo.TryGetCached(target, _myRole, laneOpp);
                if (freshHe == null) { needsHighEloFetchFor = target; needsHighEloOpp = laneOpp; }
                var heData = freshHe ?? _highElo.TryGetStaleDiskFallback(target, _myRole, laneOpp);

                string realBuildSig = $"{_settings.Language}|{target}|{_myRole}|{laneOpp}|{string.Join(",", enemyIds)}|{liveItems}|{fedSig}|{_myChamp == null}|{heData?.FetchedAt ?? 0}";
                if (realBuildSig != _tabSigs["Build"] || _currentGuide == null)
                {
                    _tabSigs["Build"] = realBuildSig;
                    _currentGuide = _engine.BuildAdaptiveGuide(_dd, target, _myRole, allyIds, enemyIds, _liveState, heData);
                    _dirtyTabs["Build"] = true;
                    needCoach = true;
                }
                string realCoachSig = $"{_settings.Language}|{target}|{_myRole}|{string.Join(",", allyIds)}|{string.Join(",", enemyIds)}|{pb}|{fedSig}|{_jgStartSide}";
                if (needCoach && (realCoachSig != _tabSigs["Coach"] || _currentPlan == null))
                {
                    _tabSigs["Coach"] = realCoachSig;
                    _currentPlan = _engine.GenerateCoachPlan(_dd, target, _myRole, allyIds, enemyIds, _liveState, _currentGuide?.NextBuyId, _jgStartSide);
                    _dirtyTabs["Coach"] = true;
                }
                if (needMeta)
                {
                    _cachedMetaList = _metaSync.GetMetaTierList(_dd, _metaRoleFilter, _metaChangedOnly, _settings.Language).Take(15).ToList();
                    _dirtyTabs["Meta"] = true;
                }
            });

            if (!string.IsNullOrEmpty(needsHighEloFetchFor))
                _ = EnsureHighEloBuildAsync(needsHighEloFetchFor, _myRole, needsHighEloOpp);

            RenderActiveTabIfDirty(forceRender);
            if (_currentGuide != null && _currentPlan != null)
            {
                UpdateCompactSummary(_currentGuide, _currentPlan);
                if (_liveState.Active && !_isHovered)
                {
                    var topH = _currentPlan.UpcomingHints.FirstOrDefault() ?? _currentPlan.RecallCallout;
                    if (string.IsNullOrEmpty(topH)) topH = _currentPlan.ObjectiveWindowCallout;
                    if (!string.IsNullOrEmpty(topH)) SetLabelIfChanged(LiveHintLbl, topH, "#00E5D1");
                }
            }

            // Fire-and-forget icon prefetch so downloads never stall Build/Gameplan updates
            if (_currentGuide != null)
                _ = PrefetchIconsDetachedAsync(mySeq, allyIds, enemyIds, _currentGuide);
        }
        finally
        {
            _computing = false;
            if (_recomputePending)
            {
                bool f = _recomputeForce;
                _recomputePending = false;
                _recomputeForce = false;
                RefreshAllViews(f);
            }
        }
    }

    private async Task EnsureHighEloBuildAsync(string champId, string role, string? laneOpp = null)
    {
        try
        {
            var he = await _highElo.FetchBuildAsync(_dd, champId, role, laneOpp);
            if (he != null && he.HasValidBuild && string.Equals(role, _myRole, StringComparison.OrdinalIgnoreCase))
            {
                string curTarget = _myChamp ?? (_cachedRecs.FirstOrDefault()?.ChampId ?? "Ahri");
                if (string.Equals(curTarget, champId, StringComparison.OrdinalIgnoreCase))
                {
                    _tabSigs["Build"] = "";
                    _tabSigs["Coach"] = "";
                    RefreshAllViews(forceRender: true);
                }
            }
        }
        catch { }
    }

    private async Task PrefetchIconsDetachedAsync(int seq, List<string> allyIds, List<string> enemyIds, AdaptiveBuildGuide g)
    {
        try
        {
            var champs = new HashSet<string>(allyIds.Concat(enemyIds).Append(g.ChampId)
                .Concat(_cachedRecs.Select(r => r.ChampId))
                .Concat(_cachedMetaList.Select(m => m.ChampId)));
            var items = new HashSet<int>(g.Starter.Concat(g.AllBootOptions).Concat(g.CoreItems).Concat(g.SituationalItems).Concat(g.AdaptiveItemIds));
            if (g.NextBuyId.HasValue) items.Add(g.NextBuyId.Value);
            int dl = await _dd.PrefetchIconsAsync(champs, items, g.Perks.Take(6));
            if (dl > 0 && seq == _refreshSeq)
            {
                RenderDraftSlots();
                foreach (var r in _cachedRecs) r.Icon = _dd.GetCachedIcon("champion", r.ChampId);
                foreach (var h in _cachedMetaList) h.Icon = _dd.GetCachedIcon("champion", h.ChampId);
                if (_activeTab == "Split") { _dirtyTabs["Build"] = true; _dirtyTabs["Coach"] = true; }
                else if (_dirtyTabs.ContainsKey(_activeTab)) _dirtyTabs[_activeTab] = true;
                RenderActiveTabIfDirty(forceRender: true);
            }
        }
        catch { }
    }

    private void HighlightRoles()
    {
        var map = new (Button Btn, string R)[]
        {
            (RoleBtnTOP, "TOP"), (RoleBtnJUNGLE, "JUNGLE"), (RoleBtnMID, "MID"), (RoleBtnADC, "ADC"), (RoleBtnSUPPORT, "SUPPORT"),
        };
        foreach (var (b, r) in map)
        {
            bool active = r == _myRole;
            b.Background = HexBrush(active ? "#D4A438" : "#18263D");
            b.Foreground = HexBrush(active ? "#060910" : "#CBD5E1");
        }
    }

    private void RenderDraftSlots()
    {
        if (!string.IsNullOrEmpty(_myChamp))
        {
            var ic = _dd.GetCachedIcon("champion", _myChamp);
            MyPickBtn.Content = ic != null
                ? new Image { Source = ic, Width = 32, Height = 32 }
                : new TextBlock { Text = _dd.GetChampionName(_myChamp)[..Math.Min(4, _dd.GetChampionName(_myChamp).Length)], FontWeight = FontWeights.Bold, Foreground = HexBrush("#F5CE6B") };
        }
        else
        {
            MyPickBtn.Content = new TextBlock { Text = T("pick_btn"), FontWeight = FontWeights.Bold, FontSize = 10, Foreground = HexBrush("#F5CE6B") };
        }

        for (int i = 0; i < 4; i++)
        {
            var cid = _allies[i];
            if (!string.IsNullOrEmpty(cid))
            {
                var ic = _dd.GetCachedIcon("champion", cid);
                _allyBtns[i].Content = ic != null ? new Image { Source = ic, Width = 28, Height = 28 } : cid[..Math.Min(3, cid.Length)];
            }
            else _allyBtns[i].Content = "+";
        }
        for (int i = 0; i < 5; i++)
        {
            var cid = _enemies[i];
            if (!string.IsNullOrEmpty(cid))
            {
                var ic = _dd.GetCachedIcon("champion", cid);
                _enemyBtns[i].Content = ic != null ? new Image { Source = ic, Width = 28, Height = 28 } : cid[..Math.Min(3, cid.Length)];
            }
            else _enemyBtns[i].Content = "+";
        }
    }

    private void RenderActiveTabIfDirty(bool forceRender = false)
    {
        if (_activeTab == "Settings") return;
        if (_activeTab == "Split")
        {
            bool bDirty = _dirtyTabs.GetValueOrDefault("Build");
            bool cDirty = _dirtyTabs.GetValueOrDefault("Coach");
            if (!bDirty && !cDirty) return;
            if (_isHovered && !forceRender) { _pendingRebuildOnLeave = true; return; }
            _pendingRebuildOnLeave = false;
            if (bDirty && _currentGuide != null) { _dirtyTabs["Build"] = false; RenderBuildTab(_currentGuide, _myChamp == null); }
            if (cDirty && _currentPlan != null && _currentGuide != null) { _dirtyTabs["Coach"] = false; RenderCoachTab(_currentPlan, _currentGuide); }
            return;
        }
        if (!_dirtyTabs.TryGetValue(_activeTab, out bool dirty) || !dirty) return;
        if (_isHovered && !forceRender) { _pendingRebuildOnLeave = true; return; }
        _pendingRebuildOnLeave = false;
        _dirtyTabs[_activeTab] = false;

        if (_activeTab == "Picks") RenderPicksTab();
        else if (_activeTab == "Meta") RenderMetaTab();
        else if (_activeTab == "Build" && _currentGuide != null) RenderBuildTab(_currentGuide, _myChamp == null);
        else if (_activeTab == "Coach" && _currentPlan != null && _currentGuide != null) RenderCoachTab(_currentPlan, _currentGuide);
    }

    private void RenderPicksTab()
    {
        int enemyCnt = _enemies.Count(c => !string.IsNullOrEmpty(c));
        PicksHdrLbl.Text = T("picks_hdr", ("role", _myRole), ("n", enemyCnt), ("ver", _dd.Version));

        if (_draftHealth != null && (_allies.Any(a => !string.IsNullOrEmpty(a)) || !string.IsNullOrEmpty(_myChamp)))
        {
            CompRadarCard.Visibility = Visibility.Visible;
            CompRadarCard.BorderBrush = HexBrush(_draftHealth.Warnings.Count > 0 ? "#FFB020" : "#223452");
            CompSplitLbl.Text = $"{T("comp_radar")} • {_draftHealth.DamageSplit}";
            CompScaleLbl.Text = _draftHealth.ScalingLabel;
            CompChipsPanel.Children.Clear();
            foreach (var (ok, k) in new[]
            {
                (_draftHealth.HasFrontline, "frontline"), (_draftHealth.HasEngage, "engage"),
                (_draftHealth.HasPeel, "peel"), (_draftHealth.HasWaveclear, "waveclear"),
            })
            {
                CompChipsPanel.Children.Add(new Border
                {
                    Background = HexBrush(ok ? "#103224" : "#2A161D"),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 5, 2),
                    Child = new TextBlock
                    {
                        Text = $"{(ok ? "✓" : "✗")} {T(k)}",
                        Foreground = HexBrush(ok ? "#2EE58A" : "#FFB020"),
                        FontWeight = FontWeights.Bold, FontSize = 9.5,
                    },
                });
            }
            CompWarningsList.ItemsSource = _draftHealth.Warnings;
        }
        else CompRadarCard.Visibility = Visibility.Collapsed;

        NoPicksLbl.Text = T("no_picks");
        NoPicksLbl.Visibility = _cachedRecs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PicksItemsControl.ItemsSource = null;
        PicksItemsControl.ItemsSource = _cachedRecs;
    }

    private void RenderMetaTab()
    {
        var snap = _metaSync.Snapshot;
        ItemShiftsList.Children.Clear();
        if (snap.ItemChanges.Count > 0)
        {
            ItemShiftsCard.Visibility = Visibility.Visible;
            ItemShiftsTitleLbl.Text = T("item_shifts_title", ("patch", snap.PatchLabel));
            foreach (var ic in snap.ItemChanges.Take(4))
            {
                var dir = T($"dir_{ic.Direction}");
                var ctx = ic.Context.Length > 145 ? ic.Context[..142] + "..." : ic.Context;
                ItemShiftsList.Children.Add(new TextBlock
                {
                    Text = $"• {ic.Name} [{dir}]: {ctx}",
                    Foreground = HexBrush("#F5EFE6"), FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 2),
                });
            }
        }
        else ItemShiftsCard.Visibility = Visibility.Collapsed;

        MetaHeroesStack.Children.Clear();
        if (_cachedMetaList.Count == 0)
        {
            MetaHeroesStack.Children.Add(new TextBlock { Text = T("no_picks"), Foreground = HexBrush("#94A3B8"), Margin = new Thickness(0, 20, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
            return;
        }

        foreach (var h in _cachedMetaList)
        {
            var card = new Border
            {
                Background = HexBrush("#121C2E"),
                BorderBrush = HexBrush(h.MetaTier == "S+" ? "#D4A438" : "#223452"),
                BorderThickness = new Thickness(h.MetaTier == "S+" ? 1.5 : 1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 4, 6),
            };
            var stack = new StackPanel();
            var top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icBorder = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(6), Background = HexBrush("#09101C"), Margin = new Thickness(0, 0, 8, 0), ClipToBounds = true };
            if (h.Icon != null) icBorder.Child = new Image { Source = h.Icon, Stretch = Stretch.UniformToFill };
            Grid.SetColumn(icBorder, 0); top.Children.Add(icBorder);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = $"{h.ChampName}   {h.MetaTier} ({h.MetaScore:F0}) • {string.Join("/", h.Roles)}", Foreground = HexBrush(h.MetaTier == "S+" ? "#F5CE6B" : "#F5EFE6"), FontWeight = FontWeights.Bold, FontSize = 12.5 });
            if (!string.IsNullOrEmpty(h.PatchBadge))
            {
                var pbg = h.PatchDirection == "BUFFED" ? "#166534" : (h.PatchDirection == "NERFED" ? "#7F1D1D" : "#78350F");
                info.Children.Add(new Border
                {
                    Background = HexBrush(pbg), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = h.PatchBadge, Foreground = HexBrush("#F5EFE6"), FontWeight = FontWeights.Bold, FontSize = 9.5 },
                });
            }
            Grid.SetColumn(info, 1); top.Children.Add(info);

            var btn = new Button { Content = T("build_guide_btn"), Style = (Style)FindResource("HextechBtn"), Padding = new Thickness(10, 5, 10, 5), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
            string hc = h.ChampId, hr = h.Roles.FirstOrDefault() ?? "MID";
            btn.Click += (_, _) => { if (Roles.Contains(hr)) _myRole = hr; _myChamp = hc; RefreshAllViews(); SwitchTab("Build"); };
            Grid.SetColumn(btn, 2); top.Children.Add(btn);

            stack.Children.Add(top);
            stack.Children.Add(new TextBlock { Text = h.WhyMeta, Foreground = HexBrush("#CBD5E1"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
            card.Child = stack;
            MetaHeroesStack.Children.Add(card);
        }
    }

    private WrapPanel BuildSkillMaxRow(string skillMax, List<int>? summoners = null, double fontSize = 10.5)
    {
        var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock { Text = $"{T("skill_max")}: ", Foreground = HexBrush("#94A3B8"), FontWeight = FontWeights.Bold, FontSize = fontSize, VerticalAlignment = VerticalAlignment.Center });
        var keyColors = new Dictionary<string, string> { ["Q"] = "#1D4ED8", ["W"] = "#0F766E", ["E"] = "#B45309", ["R"] = "#7E22CE" };
        var skills = skillMax.Split('>', StringSplitOptions.TrimEntries);
        for (int i = 0; i < skills.Length; i++)
        {
            var sk = skills[i];
            row.Children.Add(new Border
            {
                Background = HexBrush(keyColors.TryGetValue(sk, out var kc) ? kc : "#334155"),
                CornerRadius = new CornerRadius(4), Padding = new Thickness(5.5, 1.5, 5.5, 1.5),
                Child = new TextBlock { Text = sk, Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = Math.Max(9, fontSize - 0.5) },
            });
            if (i < skills.Length - 1)
                row.Children.Add(new TextBlock { Text = " › ", Foreground = HexBrush("#94A3B8"), FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        }
        if (summoners is { Count: > 0 })
        {
            var summs = string.Join(" + ", summoners.Select(_dd.GetSummonerName));
            row.Children.Add(new TextBlock { Text = $"   |   {summs}", Foreground = HexBrush("#00E5D1"), FontWeight = FontWeights.Bold, FontSize = fontSize, VerticalAlignment = VerticalAlignment.Center });
        }
        return row;
    }

    private void RenderBuildTab(AdaptiveBuildGuide guide, bool isPreview)
    {
        BuildStack.Children.Clear();
        _nextBuyLbl = null; _nextBuyBar = null; _nextBuyBorder = null;

        // 1. Hero Header + Skill Max Keycaps + Core Progress
        var hdr = new Border { Background = HexBrush("#121C2E"), BorderBrush = HexBrush("#253959"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 9, 10, 9), Margin = new Thickness(0, 0, 0, 6) };
        var topG = new Grid();
        topG.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topG.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topG.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var cIcon = _dd.GetCachedIcon("champion", guide.ChampId);
        var icBox = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(7), Background = HexBrush("#09101C"), Margin = new Thickness(0, 0, 10, 0), ClipToBounds = true };
        if (cIcon != null) icBox.Child = new Image { Source = cIcon, Stretch = Stretch.UniformToFill };
        Grid.SetColumn(icBox, 0); topG.Children.Add(icBox);

        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleTxt = $"{guide.ChampName} • {guide.Role}" + (isPreview ? $" ({T("top_pick_preview")})" : "");
        titleRow.Children.Add(new TextBlock { Text = titleTxt, Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 14, Margin = new Thickness(0, 0, 8, 0) });
        if (guide.IsHighEloLive && !string.IsNullOrEmpty(guide.SourceBadge))
        {
            titleRow.Children.Add(new Border
            {
                Background = HexBrush("#0E342A"), BorderBrush = HexBrush("#2EE58A"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1.5, 6, 1.5), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = guide.SourceBadge, Foreground = HexBrush("#2EE58A"), FontWeight = FontWeights.Bold, FontSize = 9.5 },
            });
        }
        col.Children.Add(titleRow);

        var metaRow = BuildSkillMaxRow(guide.SkillMax, guide.Summoners);
        metaRow.Margin = new Thickness(0, 4, 0, 0);
        col.Children.Add(metaRow);
        Grid.SetColumn(col, 1); topG.Children.Add(col);

        if (_liveState.Active && guide.CoreItems.Count > 0)
        {
            int doneCore = guide.CoreItems.Count(c => guide.OwnedItemIds.Contains(c));
            int totCore = guide.CoreItems.Count;
            var pill = new Border
            {
                Background = HexBrush(doneCore >= totCore ? "#0E342A" : "#14233C"),
                CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 4, 8, 4), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = $"CORE {doneCore}/{totCore}", Foreground = HexBrush(doneCore >= totCore ? "#2EE58A" : "#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 10.5 },
            };
            Grid.SetColumn(pill, 2); topG.Children.Add(pill);
        }
        hdr.Child = topG;
        BuildStack.Children.Add(hdr);

        // 1b. Best Build For This Specific Game Verdict Banner
        if (!string.IsNullOrEmpty(guide.BestBuildHeadline))
        {
            var bbCard = new Border
            {
                Background = HexBrush("#121D1A"),
                BorderBrush = HexBrush("#D4A438"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var bbSt = new StackPanel();
            bbSt.Children.Add(new TextBlock { Text = $"🎯 {T("best_build_badge")}", Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 9.5 });
            bbSt.Children.Add(new TextBlock { Text = guide.BestBuildHeadline, Foreground = HexBrush("#2EE58A"), FontWeight = FontWeights.Bold, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) });
            if (!string.IsNullOrEmpty(guide.BestBuildWhy))
                bbSt.Children.Add(new TextBlock { Text = guide.BestBuildWhy, Foreground = HexBrush("#CBD5E1"), FontSize = 10, TextWrapping = TextWrapping.Wrap });
            bbCard.Child = bbSt;
            BuildStack.Children.Add(bbCard);
        }

        // 2. Live Next Buy Gold Meter
        if (_liveState.Active && guide.NextBuyId.HasValue)
        {
            bool ready = guide.NextBuyGoldNeeded == 0;
            int cost = Math.Max(1, _dd.GetItemGold(guide.NextBuyId.Value));
            var nbCard = new Border
            {
                Background = HexBrush(ready ? "#0D261F" : "#0D1A2B"),
                BorderBrush = HexBrush(ready ? "#2EE58A" : "#00E5D1"),
                BorderThickness = new Thickness(ready ? 2 : 1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6),
            };
            _nextBuyBorder = nbCard;
            var nbStack = new StackPanel();
            var nbRow = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            nbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            nbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var nbIc = _dd.GetCachedIcon("item", guide.NextBuyId.Value);
            if (nbIc != null)
            {
                var ib = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 8, 0), ClipToBounds = true, Child = new Image { Source = nbIc } };
                Grid.SetColumn(ib, 0); nbRow.Children.Add(ib);
            }
            string nbName = _dd.GetItemName(guide.NextBuyId.Value);
            string suf = string.IsNullOrEmpty(guide.NextBuyReason) ? "" : $" — {guide.NextBuyReason}";
            string nbTxt = (ready ? T("next_buy_ready", ("item", nbName)) : T("next_buy_wait", ("item", nbName), ("gold", guide.NextBuyGoldNeeded))) + suf;
            _nextBuyLbl = new TextBlock { Text = nbTxt, Foreground = HexBrush(ready ? "#2EE58A" : "#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 11, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_nextBuyLbl, 1); nbRow.Children.Add(_nextBuyLbl);
            nbStack.Children.Add(nbRow);

            _nextBuyBar = new ProgressBar { Style = (Style)FindResource("CleanProgressBar"), Minimum = 0, Maximum = 1, Value = Math.Clamp(_liveState.MyGold / cost, 0, 1), Foreground = HexBrush(ready ? "#2EE58A" : "#00E5D1") };
            nbStack.Children.Add(_nextBuyBar);
            nbCard.Child = nbStack;
            BuildStack.Children.Add(nbCard);
        }

        // 3. Threat Alerts
        if (guide.Alerts.Count > 0)
        {
            var alCard = new Border { Background = HexBrush("#231419"), BorderBrush = HexBrush("#FF5A67"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6) };
            var st = new StackPanel();
            st.Children.Add(new TextBlock { Text = T("threat_alerts_title"), Foreground = HexBrush("#FF5A67"), FontWeight = FontWeights.Bold, FontSize = 10.5, Margin = new Thickness(0, 0, 0, 3) });
            foreach (var al in guide.Alerts)
                st.Children.Add(new TextBlock { Text = $"• {al.Title}: {al.Action}", Foreground = HexBrush("#F5EFE6"), FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 2) });
            alCard.Child = st;
            BuildStack.Children.Add(alCard);
        }

        // 4. Item Sections
        var ownedSet = new HashSet<int>();
        foreach (var rawId in guide.OwnedItemIds)
        {
            ownedSet.Add(rawId);
            ownedSet.Add(CoachEngine.NormalizeBaseItemId(rawId));
        }
        var adaptSet = new HashSet<int>(guide.AdaptiveItemIds);
        BuildStack.Children.Add(CreateItemGroup(T("starter_boots"), guide.Starter.Concat(guide.AllBootOptions).ToList(), ownedSet, adaptSet, guide.BootReason, false));
        BuildStack.Children.Add(CreateItemGroup(T("core_order"), guide.CoreItems, ownedSet, adaptSet, "", true));
        BuildStack.Children.Add(CreateItemGroup(T("situational_items"), guide.SituationalItems, ownedSet, adaptSet, "", false));

        // 5. Pro 2-Column Rune Page + Shards + Client Import
        var rCard = new Border { Background = HexBrush("#121C2E"), BorderBrush = HexBrush("#253959"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8) };
        var rStack = new StackPanel();
        var rHdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        rHdr.Children.Add(new TextBlock { Text = $"{T("runes_title")}: {_dd.GetRuneName(guide.PrimaryTree)} + {_dd.GetRuneName(guide.SecondaryTree)}", Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
        var impBtn = new Button { Content = T("import_client"), Style = (Style)FindResource("HextechBtn"), Padding = new Thickness(10, 4, 10, 4), FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Right };
        impBtn.Click += async (_, _) => await ImportRunesAsync(guide);
        rHdr.Children.Add(impBtn);
        rStack.Children.Add(rHdr);

        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftCol = new Border { Background = HexBrush("#0C121E"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 4, 0) };
        var lStack = new StackPanel();
        for (int i = 0; i < Math.Min(4, guide.Perks.Count); i++)
        {
            var pid = guide.Perks[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            var ric = _dd.GetCachedIcon("rune", pid);
            if (ric != null) row.Children.Add(new Image { Source = ric, Width = i == 0 ? 22 : 17, Height = i == 0 ? 22 : 17, Margin = new Thickness(0, 0, 6, 0) });
            row.Children.Add(new TextBlock { Text = _dd.GetRuneName(pid), Foreground = HexBrush(i == 0 ? "#F5CE6B" : "#F5EFE6"), FontWeight = i == 0 ? FontWeights.Bold : FontWeights.Normal, FontSize = i == 0 ? 11 : 10.5, VerticalAlignment = VerticalAlignment.Center });
            lStack.Children.Add(row);
        }
        leftCol.Child = lStack; Grid.SetColumn(leftCol, 0); cols.Children.Add(leftCol);

        var rightCol = new Border { Background = HexBrush("#0C121E"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(4, 0, 0, 0) };
        var rtStack = new StackPanel();
        for (int i = 4; i < Math.Min(6, guide.Perks.Count); i++)
        {
            var pid = guide.Perks[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            var ric = _dd.GetCachedIcon("rune", pid);
            if (ric != null) row.Children.Add(new Image { Source = ric, Width = 17, Height = 17, Margin = new Thickness(0, 0, 6, 0) });
            row.Children.Add(new TextBlock { Text = _dd.GetRuneName(pid), Foreground = HexBrush("#F5EFE6"), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center });
            rtStack.Children.Add(row);
        }
        if (guide.Perks.Count >= 9)
        {
            var shards = string.Join(" • ", guide.Perks.Skip(6).Take(3).Select(s => T($"shard_{s}")));
            rtStack.Children.Add(new TextBlock { Text = $"{T("shards_lbl")}: {shards}", Foreground = HexBrush("#00E5D1"), FontWeight = FontWeights.Bold, FontSize = 9.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        }
        rightCol.Child = rtStack; Grid.SetColumn(rightCol, 1); cols.Children.Add(rightCol);
        rStack.Children.Add(cols);

        if (!string.IsNullOrEmpty(guide.RuneNote))
            rStack.Children.Add(new TextBlock { Text = $"{T("tip_lbl")}: {guide.RuneNote}", Foreground = HexBrush("#94A3B8"), FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });

        _runeStatusLbl = new TextBlock { Foreground = HexBrush("#00E5D1"), FontSize = 10, Margin = new Thickness(0, 3, 0, 0) };
        rStack.Children.Add(_runeStatusLbl);
        rCard.Child = rStack;
        BuildStack.Children.Add(rCard);
    }

    private Border CreateItemGroup(string title, List<int> itemIds, HashSet<int> owned, HashSet<int> adapt, string subtitle, bool numbered)
    {
        var card = new Border { Background = HexBrush("#121C2E"), BorderBrush = HexBrush("#223452"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 10.5 });
        if (!string.IsNullOrEmpty(subtitle))
            stack.Children.Add(new TextBlock { Text = subtitle, Foreground = HexBrush("#94A3B8"), FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) });

        var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        for (int i = 0; i < itemIds.Count; i++)
        {
            int iid = itemIds[i];
            bool isOwned = owned.Contains(iid);
            bool isAdapt = adapt.Contains(iid);
            var chip = new Border
            {
                Background = HexBrush(isOwned ? "#0F2922" : (isAdapt ? "#102436" : "#0C121E")),
                BorderBrush = HexBrush(isOwned ? "#2EE58A" : (isAdapt ? "#00E5D1" : "#223452")),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 4, 7, 4), Margin = new Thickness(0, 0, 5, 5),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var ic = _dd.GetCachedIcon("item", iid);
            if (ic != null) row.Children.Add(new Image { Source = ic, Width = 26, Height = 26, Margin = new Thickness(0, 0, 6, 0) });

            string nm = _dd.GetItemName(iid);
            if (nm.Length > 17) nm = nm[..15] + "..";
            string pref = numbered ? $"#{i + 1} " : (isAdapt && !isOwned ? "★ " : "");
            row.Children.Add(new TextBlock
            {
                Text = $"{pref}{nm}\n{_dd.GetItemGold(iid)}g{(isOwned ? " ✓" : "")}",
                Foreground = HexBrush(isOwned ? "#2EE58A" : (isAdapt ? "#00E5D1" : "#F5EFE6")),
                FontWeight = (isOwned || isAdapt) ? FontWeights.Bold : FontWeights.Normal,
                FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center,
            });
            chip.Child = row;
            wrap.Children.Add(chip);
        }
        stack.Children.Add(wrap);
        card.Child = stack;
        return card;
    }

    private void RenderCoachTab(CoachActionPlan plan, AdaptiveBuildGuide guide)
    {
        CoachStack.Children.Clear();
        _coachBuildDock = null; _coachNextBuyLbl = null; _coachNextBuyBar = null; _coachNextBuyBorder = null;
        _paceLbl = null; _paceBar = null; _objLbl = null; _recallLbl = null; _allyLbl = null;
        _threatLbl = null; _discLbl = null; _upcomingLbl = null;
        _jgRiskLbl = null; _jgHeadLbl = null; _jgPredLbl = null; _diffLbl = null; _scanLbl = null;

        // 0. Always-Visible Compact Live Build Strip (hidden when Split mode already shows TabBuild side-by-side)
        _coachBuildDock = CreateCoachLiveBuildDock(guide);
        _coachBuildDock.Visibility = _activeTab == "Split" ? Visibility.Collapsed : Visibility.Visible;
        CoachStack.Children.Add(_coachBuildDock);

        // 1. 2x2 Live Tactical HUD
        var hud = new Border { Background = HexBrush("#0A1220"), BorderBrush = HexBrush("#D4A438"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 7, 9, 8), Margin = new Thickness(0, 0, 0, 6) };
        var hudStack = new StackPanel();
        hudStack.Children.Add(new TextBlock { Text = T("hud_title"), Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 10.5, Margin = new Thickness(0, 0, 0, 5) });

        var grid = new UniformGrid { Columns = 2 };
        TextBlock MakeTile(string title, string body, string tCol, string bCol)
        {
            var f = new Border { Background = HexBrush("#121C2E"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(2) };
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = title, Foreground = HexBrush(tCol), FontWeight = FontWeights.Bold, FontSize = 9.5, Margin = new Thickness(0, 0, 0, 2) });
            var lbl = new TextBlock { Text = body, Foreground = HexBrush(bCol), FontSize = 10, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            s.Children.Add(lbl);
            f.Child = s;
            grid.Children.Add(f);
            return lbl;
        }
        _objLbl = MakeTile(T("hud_obj"), string.IsNullOrEmpty(plan.ObjectiveWindowCallout) ? T("hud_obj_def") : plan.ObjectiveWindowCallout, "#00E5D1", "#F5EFE6");
        _recallLbl = MakeTile(T("hud_recall"), string.IsNullOrEmpty(plan.RecallCallout) ? T("hud_recall_def") : plan.RecallCallout, "#2EE58A", string.IsNullOrEmpty(plan.RecallCallout) ? "#94A3B8" : "#2EE58A");
        _allyLbl = MakeTile(T("hud_ally"), string.IsNullOrEmpty(plan.AllyCarryCallout) ? T("hud_ally_def") : plan.AllyCarryCallout, "#F5CE6B", "#F5EFE6");

        var thrBorder = new Border { Background = HexBrush("#121C2E"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(2) };
        var thrStack = new StackPanel();
        thrStack.Children.Add(new TextBlock { Text = T("hud_threat"), Foreground = HexBrush("#FFB020"), FontWeight = FontWeights.Bold, FontSize = 9.5, Margin = new Thickness(0, 0, 0, 2) });
        _threatLbl = new TextBlock { Text = string.IsNullOrEmpty(plan.EnemyThreatCallout) ? T("hud_threat_def") : plan.EnemyThreatCallout, Foreground = HexBrush(string.IsNullOrEmpty(plan.EnemyThreatCallout) ? "#94A3B8" : "#FFB020"), FontSize = 10, TextWrapping = TextWrapping.Wrap };
        _discLbl = new TextBlock { Text = string.IsNullOrEmpty(plan.DeathDisciplineCallout) ? T("hud_disc_def") : plan.DeathDisciplineCallout, Foreground = HexBrush("#94A3B8"), FontSize = 9.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        thrStack.Children.Add(_threatLbl); thrStack.Children.Add(_discLbl); thrBorder.Child = thrStack;
        grid.Children.Add(thrBorder);
        hudStack.Children.Add(grid); hud.Child = hudStack;
        CoachStack.Children.Add(hud);

        // 2. Next 60s Predictor
        var upCard = new Border { Background = HexBrush("#101B2D"), BorderBrush = HexBrush("#00E5D1"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
        var upStack = new StackPanel();
        upStack.Children.Add(new TextBlock { Text = T("hud_upcoming_title"), Foreground = HexBrush("#00E5D1"), FontWeight = FontWeights.Bold, FontSize = 10.5, Margin = new Thickness(0, 0, 0, 3) });
        _upcomingLbl = new TextBlock { Text = plan.UpcomingHints.Count > 0 ? string.Join("\n", plan.UpcomingHints.Select(h => $"• {h}")) : T("hud_obj_def"), Foreground = HexBrush("#F5EFE6"), FontWeight = FontWeights.Bold, FontSize = 10.5, TextWrapping = TextWrapping.Wrap };
        upStack.Children.Add(_upcomingLbl); upCard.Child = upStack;
        CoachStack.Children.Add(upCard);

        // 3. Predictive Jungle Radar (with 1-click Auto / Bot / Top Start Selector!)
        if (_liveState.Active && plan.JungleRadar != null)
        {
            var jr = plan.JungleRadar;
            var rcol = jr.RiskLevel == "HIGH" ? "#FF5A67" : (jr.RiskLevel == "MED" ? "#FFB020" : "#2EE58A");
            var jgCard = new Border { Background = HexBrush("#121A2A"), BorderBrush = HexBrush(rcol), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
            var jgStack = new StackPanel();
            var jgHdr = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            jgHdr.Children.Add(new TextBlock { Text = T("hud_jg_radar"), Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center });

            var sPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            sPanel.Children.Add(new TextBlock { Text = T("jg_start_lbl") + " ", Foreground = HexBrush("#94A3B8"), FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center });
            foreach (var (code, key) in new[] { ("AUTO", "jg_start_auto"), ("BOT", "jg_start_bot"), ("TOP", "jg_start_top") })
            {
                bool activeS = _jgStartSide == code;
                var sb = new Button
                {
                    Content = T(key), FontSize = 9.5, Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(2, 0, 0, 0),
                    Style = (Style)FindResource("HextechBtn"),
                    Background = HexBrush(activeS ? "#00E5D1" : "#1B263B"),
                    Foreground = HexBrush(activeS ? "#060910" : "#CBD5E1"),
                };
                string cCopy = code;
                sb.Click += (_, _) => { _jgStartSide = cCopy; _tabSigs["Coach"] = ""; RefreshAllViews(); };
                sPanel.Children.Add(sb);
            }
            jgHdr.Children.Add(sPanel);
            jgStack.Children.Add(jgHdr);
            _jgRiskLbl = new TextBlock { Text = jr.RiskLabel, Foreground = HexBrush(rcol), FontWeight = FontWeights.Bold, FontSize = 11 };
            _jgHeadLbl = new TextBlock { Text = jr.Headline, Foreground = HexBrush("#F5EFE6"), FontWeight = FontWeights.Bold, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            _jgPredLbl = new TextBlock { Text = jr.Prediction, Foreground = HexBrush("#CBD5E1"), FontSize = 9.5, TextWrapping = TextWrapping.Wrap };
            jgStack.Children.Add(_jgRiskLbl); jgStack.Children.Add(_jgHeadLbl); jgStack.Children.Add(_jgPredLbl);
            jgCard.Child = jgStack;
            CoachStack.Children.Add(jgCard);
        }

        // 4. Dedicated Ally Synergies & 5v5 Enemy Counters Playbook!
        var scCard = new Border { Background = HexBrush("#121C2E"), BorderBrush = HexBrush("#253959"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
        var scStack = new StackPanel();
        scStack.Children.Add(new TextBlock { Text = T("hud_syn_cnt"), Foreground = HexBrush("#00E5D1"), FontWeight = FontWeights.Bold, FontSize = 10.5, Margin = new Thickness(0, 0, 0, 4) });
        foreach (var item in plan.AllySynergyCombos)
            scStack.Children.Add(new TextBlock { Text = item.Text, Foreground = HexBrush(item.AccentHex), FontWeight = FontWeights.SemiBold, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 2) });
        foreach (var item in plan.EnemyCounterPlaybook)
            scStack.Children.Add(new TextBlock { Text = item.Text, Foreground = HexBrush(item.AccentHex), FontWeight = FontWeights.SemiBold, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 2) });
        scCard.Child = scStack;
        CoachStack.Children.Add(scCard);

        // 5. Live Lane Gold Diff + Enemy Combat Item/Vision Audit
        if (_liveState.Active)
        {
            var auditCard = new Border { Background = HexBrush("#121C2E"), BorderBrush = HexBrush("#223452"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
            var aStack = new StackPanel();
            if (!string.IsNullOrEmpty(plan.LaneDiffSummary))
            {
                aStack.Children.Add(new TextBlock { Text = T("hud_lane_diff"), Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 10.5 });
                _diffLbl = new TextBlock { Text = plan.LaneDiffSummary, Foreground = HexBrush("#F5EFE6"), FontWeight = FontWeights.Bold, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 5) };
                aStack.Children.Add(_diffLbl);
            }
            aStack.Children.Add(new TextBlock { Text = T("hud_enemy_watch"), Foreground = HexBrush("#FFB020"), FontWeight = FontWeights.Bold, FontSize = 10.5 });
            _scanLbl = new TextBlock { Text = string.Join("\n", plan.EnemyCombatWatches), Foreground = HexBrush("#CBD5E1"), FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            aStack.Children.Add(_scanLbl);
            auditCard.Child = aStack;
            CoachStack.Children.Add(auditCard);
        }

        // 6. VS Matchup Card
        if (!string.IsNullOrEmpty(plan.LaneOpponentId))
        {
            string sCol = (plan.LaneStatus.Contains("FAVOR") || plan.LaneStatus.Contains("有利")) ? "#2EE58A" : ((plan.LaneStatus.Contains("TOUGH") || plan.LaneStatus.Contains("DURA") || plan.LaneStatus.Contains("DIFÍCIL") || plan.LaneStatus.Contains("不利")) ? "#FF5A67" : "#FFB020");
            var mCard = new Border { Background = HexBrush("#121C2E"), BorderBrush = HexBrush(sCol), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
            var mStack = new StackPanel();
            var mHdr = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            var vsRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var myIc = _dd.GetCachedIcon("champion", guide.ChampId);
            var oppIc = _dd.GetCachedIcon("champion", plan.LaneOpponentId);
            if (myIc != null) vsRow.Children.Add(new Image { Source = myIc, Width = 30, Height = 30, Margin = new Thickness(0, 0, 6, 0) });
            vsRow.Children.Add(new TextBlock { Text = $"{guide.ChampName}  vs  {plan.LaneOpponentName}", Foreground = HexBrush("#F5EFE6"), FontWeight = FontWeights.Bold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            if (oppIc != null) vsRow.Children.Add(new Image { Source = oppIc, Width = 30, Height = 30, Margin = new Thickness(6, 0, 0, 0) });
            mHdr.Children.Add(vsRow);
            mHdr.Children.Add(new Border
            {
                Background = HexBrush("#1B263B"), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = plan.LaneStatus, Foreground = HexBrush(sCol), FontWeight = FontWeights.Bold, FontSize = 9.5 },
            });
            mStack.Children.Add(mHdr);
            mStack.Children.Add(new TextBlock { Text = $"› {plan.MatchupTip}\n› {plan.LaningPlan}", Foreground = HexBrush("#CBD5E1"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
            mCard.Child = mStack;
            CoachStack.Children.Add(mCard);
        }

        // 7. Live Phase + CS Tempo Bar + Sections
        var pCard = new Border { Background = HexBrush("#0E1E2E"), BorderBrush = HexBrush("#00E5D1"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
        var pStack = new StackPanel();
        pStack.Children.Add(new TextBlock { Text = plan.CurrentPhaseTitle, Foreground = HexBrush("#00E5D1"), FontWeight = FontWeights.Bold, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        if (!string.IsNullOrEmpty(plan.LivePaceSummary))
        {
            _paceLbl = new TextBlock { Text = plan.LivePaceSummary, Foreground = HexBrush("#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) };
            pStack.Children.Add(_paceLbl);
            double mins = _liveState.GameTime > 0 ? _liveState.GameTime / 60.0 : 1.0;
            double cspm = _liveState.MyCs / Math.Max(1.0, mins);
            double tgt = _myRole == "SUPPORT" ? 4.0 : (_myRole == "JUNGLE" ? 6.5 : 8.0);
            _paceBar = new ProgressBar { Style = (Style)FindResource("CleanProgressBar"), Minimum = 0, Maximum = 1, Value = Math.Clamp(cspm / Math.Max(1.0, tgt), 0.04, 1.0), Foreground = HexBrush(cspm >= tgt - 0.8 ? "#2EE58A" : "#FFB020"), Margin = new Thickness(0, 0, 0, 5) };
            pStack.Children.Add(_paceBar);
        }
        foreach (var t in plan.CurrentPhaseTasks)
            pStack.Children.Add(new TextBlock { Text = $"☑ {t}", Foreground = HexBrush("#F5EFE6"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 2) });
        pCard.Child = pStack;
        CoachStack.Children.Add(pCard);

        foreach (var (hdrTxt, bodyTxt, colHex) in new[]
        {
            ($"{T("win_con_title")} — {plan.TeamIdentity}", plan.WinCondition, "#F5CE6B"),
            (T("jungle_title"), plan.JungleWatch, "#FFB020"),
            (T("spikes_title"), $"{plan.Powerspikes}\n\n{plan.MidLatePlan}", "#F5EFE6"),
        })
        {
            var c = new Border { Background = HexBrush("#121C2E"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
            var st = new StackPanel();
            st.Children.Add(new TextBlock { Text = hdrTxt, Foreground = HexBrush(colHex), FontWeight = FontWeights.Bold, FontSize = 11, Margin = new Thickness(0, 0, 0, 3) });
            st.Children.Add(new TextBlock { Text = bodyTxt, Foreground = HexBrush("#CBD5E1"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
            c.Child = st;
            CoachStack.Children.Add(c);
        }
    }

    private Border CreateCoachLiveBuildDock(AdaptiveBuildGuide guide)
    {
        bool hasNb = guide.NextBuyId.HasValue;
        bool ready = _liveState.Active && hasNb && guide.NextBuyGoldNeeded == 0;
        var dock = new Border
        {
            Background = HexBrush(ready ? "#0D261F" : "#0D1628"),
            BorderBrush = HexBrush(ready ? "#2EE58A" : "#00E5D1"),
            BorderThickness = new Thickness(ready ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 6),
        };
        _coachNextBuyBorder = dock;
        var st = new StackPanel();

        // Row 1: Header + Skill Max + 1-click Split/Full Build shortcut
        var topRow = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHdr = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        leftHdr.Children.Add(new TextBlock { Text = guide.IsHighEloLive && !string.IsNullOrEmpty(guide.SourceBadge) ? guide.SourceBadge : T("live_build_strip"), Foreground = HexBrush(guide.IsHighEloLive ? "#2EE58A" : "#00E5D1"), FontWeight = FontWeights.Bold, FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        leftHdr.Children.Add(BuildSkillMaxRow(guide.SkillMax, null, 9.5));
        Grid.SetColumn(leftHdr, 0); topRow.Children.Add(leftHdr);

        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        var splitShortcut = new Button { Content = T("tab_split"), Style = (Style)FindResource("HextechBtn"), FontSize = 9.5, Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 4, 0) };
        splitShortcut.Click += (_, _) => SwitchTab("Split");
        var buildShortcut = new Button { Content = T("open_full_build"), Style = (Style)FindResource("HextechBtn"), FontSize = 9.5, Padding = new Thickness(7, 2, 7, 2) };
        buildShortcut.Click += (_, _) => SwitchTab("Build");
        btns.Children.Add(splitShortcut); btns.Children.Add(buildShortcut);
        Grid.SetColumn(btns, 1); topRow.Children.Add(btns);
        st.Children.Add(topRow);

        if (!string.IsNullOrEmpty(guide.BestBuildWhy))
            st.Children.Add(new TextBlock { Text = $"🎯 {guide.BestBuildWhy}", Foreground = HexBrush("#CBD5E1"), FontSize = 9.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });

        // Row 2: Next Buy Target + Gold Bar (updates in place smoothly)
        if (hasNb)
        {
            int nbId = guide.NextBuyId!.Value;
            int cost = Math.Max(1, _dd.GetItemGold(nbId));
            var nbGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            nbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            nbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var nbIc = _dd.GetCachedIcon("item", nbId);
            if (nbIc != null)
            {
                var ib = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 7, 0), ClipToBounds = true, Child = new Image { Source = nbIc } };
                Grid.SetColumn(ib, 0); nbGrid.Children.Add(ib);
            }
            string nbName = _dd.GetItemName(nbId);
            string suf = string.IsNullOrEmpty(guide.NextBuyReason) ? "" : $" — {guide.NextBuyReason}";
            string nbTxt = _liveState.Active
                ? (ready ? T("next_buy_ready", ("item", nbName)) : T("next_buy_wait", ("item", nbName), ("gold", guide.NextBuyGoldNeeded))) + suf
                : $"{nbName} ({cost}g){suf}";
            _coachNextBuyLbl = new TextBlock { Text = nbTxt, Foreground = HexBrush(ready ? "#2EE58A" : "#F5CE6B"), FontWeight = FontWeights.Bold, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_coachNextBuyLbl, 1); nbGrid.Children.Add(_coachNextBuyLbl);
            st.Children.Add(nbGrid);

            if (_liveState.Active)
            {
                _coachNextBuyBar = new ProgressBar { Style = (Style)FindResource("CleanProgressBar"), Minimum = 0, Maximum = 1, Value = Math.Clamp(_liveState.MyGold / cost, 0, 1), Foreground = HexBrush(ready ? "#2EE58A" : "#00E5D1"), Height = 4, Margin = new Thickness(0, 0, 0, 5) };
                st.Children.Add(_coachNextBuyBar);
            }
        }

        // Row 3: Quick Core + Boots Item Icon Strip
        var ownedSet = new HashSet<int>();
        foreach (var rawId in guide.OwnedItemIds)
        {
            ownedSet.Add(rawId);
            ownedSet.Add(CoachEngine.NormalizeBaseItemId(rawId));
        }
        var strip = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var quickIds = guide.AllBootOptions.Take(1).Concat(guide.CoreItems.Take(4)).Distinct().ToList();
        for (int i = 0; i < quickIds.Count; i++)
        {
            int iid = quickIds[i];
            bool owned = ownedSet.Contains(iid);
            bool isTarget = guide.NextBuyId == iid;
            var chip = new Border
            {
                Background = HexBrush(owned ? "#0F2922" : (isTarget ? "#102436" : "#09101C")),
                BorderBrush = HexBrush(owned ? "#2EE58A" : (isTarget ? "#00E5D1" : "#223452")),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(4, 2, 5, 2), Margin = new Thickness(0, 0, 4, 2),
                ToolTip = _dd.GetItemName(iid),
            };
            var r = new StackPanel { Orientation = Orientation.Horizontal };
            var ic = _dd.GetCachedIcon("item", iid);
            if (ic != null) r.Children.Add(new Image { Source = ic, Width = 18, Height = 18, Margin = new Thickness(0, 0, 4, 0) });
            string shortNm = _dd.GetItemName(iid);
            if (shortNm.Length > 13) shortNm = shortNm[..11] + "..";
            r.Children.Add(new TextBlock
            {
                Text = $"{shortNm}{(owned ? " ✓" : "")}",
                Foreground = HexBrush(owned ? "#2EE58A" : (isTarget ? "#00E5D1" : "#CBD5E1")),
                FontWeight = (owned || isTarget) ? FontWeights.Bold : FontWeights.Normal,
                FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center,
            });
            chip.Child = r;
            strip.Children.Add(chip);
        }
        st.Children.Add(strip);

        dock.Child = st;
        return dock;
    }

    private void UpdateNextBuyWidget(TextBlock? lbl, ProgressBar? bar, Border? border, int nbId, string reason)
    {
        if (lbl == null && bar == null && border == null) return;
        int cost = Math.Max(1, _dd.GetItemGold(nbId));
        string nbName = _dd.GetItemName(nbId);
        int rawNeed = Math.Max(0, cost - (int)_liveState.MyGold);
        int needBucket = rawNeed == 0 ? 0 : ((rawNeed + 49) / 50) * 50;
        string suf = string.IsNullOrEmpty(reason) ? "" : $" — {reason}";
        string txt = (needBucket == 0 ? T("next_buy_ready", ("item", nbName)) : T("next_buy_wait", ("item", nbName), ("gold", needBucket))) + suf;
        SetLabelIfChanged(lbl, txt, needBucket == 0 ? "#2EE58A" : "#F5CE6B");
        if (bar != null)
        {
            bar.Value = Math.Clamp(_liveState.MyGold / cost, 0, 1);
            bar.Foreground = HexBrush(needBucket == 0 ? "#2EE58A" : "#00E5D1");
        }
        if (border != null)
        {
            border.BorderBrush = HexBrush(needBucket == 0 ? "#2EE58A" : "#00E5D1");
            border.BorderThickness = new Thickness(needBucket == 0 ? 2 : 1);
        }
    }

    private void UpdateLiveLabelsInPlace()
    {
        if (!_liveState.Active) return;
        double mins = _liveState.GameTime > 0 ? _liveState.GameTime / 60.0 : 0.0;
        int? nbId = _currentGuide?.NextBuyId;

        var upcoming = _engine.ComputeUpcomingHints(_dd, _myRole, _liveState, _jgStartSide);
        var callouts = _engine.ComputeLiveCallouts(_dd, _myRole, _liveState, nbId);
        var topHint = upcoming.FirstOrDefault() ?? (string.IsNullOrEmpty(callouts["recall"]) ? callouts["objective_window"] : callouts["recall"]);
        string hCol = (upcoming.Count > 0 && (upcoming[0].StartsWith("⚠") || upcoming[0].StartsWith("🌲"))) ? "#FFB020" : (!string.IsNullOrEmpty(callouts["recall"]) ? "#2EE58A" : "#00E5D1");

        if (!_isHovered)
        {
            SetLabelIfChanged(LiveHintLbl, topHint, hCol);
            LiveHintBar.BorderBrush = HexBrush(hCol);
        }
        if (_isHovered) return;

        if (nbId.HasValue)
        {
            string reason = _currentGuide?.NextBuyReason ?? "";
            UpdateNextBuyWidget(_nextBuyLbl, _nextBuyBar, _nextBuyBorder, nbId.Value, reason);
            UpdateNextBuyWidget(_coachNextBuyLbl, _coachNextBuyBar, _coachNextBuyBorder, nbId.Value, reason);
        }

        if (_paceLbl != null && mins >= 2.0)
        {
            double cspm = _liveState.MyCs / mins;
            double tgt = _myRole == "SUPPORT" ? 4.0 : (_myRole == "JUNGLE" ? 6.5 : 8.0);
            bool onPace = cspm >= tgt - 0.8;
            var paceTxt = _i18n.TrCoach(_settings.Language, "pace_fmt",
                ("cs", _liveState.MyCs), ("cspm", cspm), ("target", tgt),
                ("status", _i18n.TrCoach(_settings.Language, onPace ? "pace_on" : "pace_behind")),
                ("gold", ((int)_liveState.MyGold / 50) * 50), ("k", _liveState.MyKills), ("d", _liveState.MyDeaths), ("a", _liveState.MyAssists));
            SetLabelIfChanged(_paceLbl, paceTxt);
            if (_paceBar != null)
            {
                _paceBar.Value = Math.Clamp(cspm / Math.Max(1.0, tgt), 0.04, 1.0);
                _paceBar.Foreground = HexBrush(onPace ? "#2EE58A" : "#FFB020");
            }
        }

        SetLabelIfChanged(_recallLbl, string.IsNullOrEmpty(callouts["recall"]) ? T("hud_recall_def") : callouts["recall"]);
        SetLabelIfChanged(_objLbl, callouts["objective_window"]);
        SetLabelIfChanged(_allyLbl, string.IsNullOrEmpty(callouts["ally_carry"]) ? T("hud_ally_def") : callouts["ally_carry"]);
        SetLabelIfChanged(_threatLbl, string.IsNullOrEmpty(callouts["enemy_threat"]) ? T("hud_threat_def") : callouts["enemy_threat"]);
        SetLabelIfChanged(_discLbl, string.IsNullOrEmpty(callouts["death_discipline"]) ? T("hud_disc_def") : callouts["death_discipline"]);
        if (_upcomingLbl != null)
            SetLabelIfChanged(_upcomingLbl, upcoming.Count > 0 ? string.Join("\n", upcoming.Select(h => $"• {h}")) : T("hud_obj_def"));

        if (_jgRiskLbl != null)
        {
            var jr = _engine.ComputeJungleRadar(_dd, _myRole, _liveState, _jgStartSide);
            if (jr != null)
            {
                var rcol = jr.RiskLevel == "HIGH" ? "#FF5A67" : (jr.RiskLevel == "MED" ? "#FFB020" : "#2EE58A");
                SetLabelIfChanged(_jgRiskLbl, jr.RiskLabel, rcol);
                SetLabelIfChanged(_jgHeadLbl, jr.Headline);
                SetLabelIfChanged(_jgPredLbl, jr.Prediction);
            }
        }

        if (_diffLbl != null || _scanLbl != null)
        {
            var (diff, watches) = _engine.ComputeLaneDiffAndScanners(_dd, _myRole, _liveState);
            if (!string.IsNullOrEmpty(diff)) SetLabelIfChanged(_diffLbl, diff);
            if (watches.Count > 0) SetLabelIfChanged(_scanLbl, string.Join("\n", watches));
        }

        if (_currentGuide != null && _currentPlan != null)
            UpdateCompactSummary(_currentGuide, _currentPlan);
    }

    private void UpdateCompactSummary(AdaptiveBuildGuide guide, CoachActionPlan plan)
    {
        string nb = guide.NextBuyId.HasValue ? _dd.GetItemName(guide.NextBuyId.Value) : T("full_build");
        if (_liveState.Active && guide.NextBuyId.HasValue)
        {
            int raw = Math.Max(0, _dd.GetItemGold(guide.NextBuyId.Value) - (int)_liveState.MyGold);
            string nbStr = raw == 0 ? $"{nb} ({T("compact_buy_now")})" : $"{nb} (-{((raw + 49) / 50) * 50}g)";
            var upcoming = _engine.ComputeUpcomingHints(_dd, _myRole, _liveState, _jgStartSide);
            var callouts = _engine.ComputeLiveCallouts(_dd, _myRole, _liveState, guide.NextBuyId);
            string pr = upcoming.FirstOrDefault() ?? (string.IsNullOrEmpty(callouts["recall"]) ? callouts["objective_window"] : callouts["recall"]);
            SetLabelIfChanged(CompactLbl, $"{guide.ChampName} ({guide.Role}) | {nbStr} | {pr}");
            return;
        }
        string t1 = plan.CurrentPhaseTasks.FirstOrDefault() ?? "";
        SetLabelIfChanged(CompactLbl, $"{guide.ChampName} ({guide.Role}) | {T("compact_next")}: {nb} | {t1}");
    }

    private static void SetLabelIfChanged(TextBlock? lbl, string text, string? colorHex = null)
    {
        if (lbl == null) return;
        if (lbl.Text != text) lbl.Text = text;
        if (colorHex != null)
        {
            var b = HexBrush(colorHex);
            if (!ReferenceEquals(lbl.Foreground, b))
                lbl.Foreground = b;
        }
    }

    // ---------------- UI Event Handlers ----------------
    private void TitleBar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void ResizeGrip_Down(object sender, MouseButtonEventArgs e)
    {
        if (_isCompact) return;
        Point startScreen = PointToScreen(e.GetPosition(this));
        double startW = Width, startH = Height;
        MouseEventHandler? moveH = null;
        MouseButtonEventHandler? upH = null;

        moveH = (_, me) =>
        {
            Point cur = PointToScreen(me.GetPosition(this));
            Width = Math.Max(460, startW + (cur.X - startScreen.X));
            Height = Math.Max(520, startH + (cur.Y - startScreen.Y));
        };
        upH = (_, _) =>
        {
            MouseMove -= moveH;
            MouseUp -= upH;
            ReleaseMouseCapture();
        };
        CaptureMouse();
        MouseMove += moveH;
        MouseUp += upH;
    }

    private void Root_MouseEnter(object sender, MouseEventArgs e)
    {
        _isHovered = true;
        RootBorder.BorderBrush = HexBrush("#00E5D1");
    }

    private void Root_MouseLeave(object sender, MouseEventArgs e)
    {
        _isHovered = false;
        RootBorder.BorderBrush = HexBrush("#D4A438");
        if (_pendingRebuildOnLeave)
        {
            _pendingRebuildOnLeave = false;
            RenderActiveTabIfDirty();
        }
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string k) SwitchTab(k);
    }

    private void SwitchTab(string tabKey)
    {
        bool wasSplit = _activeTab == "Split";
        bool isSplit = tabKey == "Split";
        _activeTab = tabKey;

        if (!_isCompact)
        {
            if (isSplit && !wasSplit)
            {
                _singleTabWidth = Math.Max(480, Width);
                if (Width < 960) Width = 980;
            }
            else if (!isSplit && wasSplit)
            {
                Width = Math.Max(480, _singleTabWidth);
            }
        }

        if (isSplit)
        {
            SplitColLeft.Width = new GridLength(1.0, GridUnitType.Star);
            SplitColGap.Width = new GridLength(8);
            SplitColRight.Width = new GridLength(1.12, GridUnitType.Star);
            SplitDivider.Visibility = Visibility.Visible;
            Grid.SetColumn(TabBuild, 0);
            Grid.SetColumn(TabCoach, 2);
        }
        else
        {
            SplitColLeft.Width = new GridLength(1.0, GridUnitType.Star);
            SplitColGap.Width = new GridLength(0);
            SplitColRight.Width = new GridLength(0);
            SplitDivider.Visibility = Visibility.Collapsed;
            Grid.SetColumn(TabBuild, 0);
            Grid.SetColumn(TabCoach, 0);
        }

        if (_coachBuildDock != null)
            _coachBuildDock.Visibility = isSplit ? Visibility.Collapsed : Visibility.Visible;

        var map = new (Button Btn, FrameworkElement View, string Key)[]
        {
            (TabBtnPicks, TabPicks, "Picks"), (TabBtnMeta, TabMeta, "Meta"),
            (TabBtnBuild, TabBuild, "Build"), (TabBtnCoach, TabCoach, "Coach"),
            (TabBtnSettings, TabSettings, "Settings"),
        };
        foreach (var (btn, view, key) in map)
        {
            bool viewVisible = isSplit ? (key == "Build" || key == "Coach") : (key == tabKey);
            bool btnActive = key == tabKey;
            view.Visibility = viewVisible ? Visibility.Visible : Visibility.Collapsed;
            btn.Background = HexBrush(btnActive ? "#D4A438" : "Transparent");
            btn.Foreground = HexBrush(btnActive ? "#060910" : "#94A3B8");
            btn.FontWeight = btnActive ? FontWeights.Bold : FontWeights.SemiBold;
            btn.BorderThickness = new Thickness(0);
        }

        TabBtnSplit.Background = HexBrush(isSplit ? "#00E5D1" : "Transparent");
        TabBtnSplit.Foreground = HexBrush(isSplit ? "#060910" : "#00E5D1");
        TabBtnSplit.FontWeight = isSplit ? FontWeights.Bold : FontWeights.SemiBold;
        TabBtnSplit.BorderThickness = new Thickness(0);

        RenderActiveTabIfDirty(forceRender: true);
    }

    private void Role_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string role)
        {
            _myRole = role;
            _settings.PreferredRole = role;
            _settings.Save(_settingsPath);
            RefreshAllViews();
        }
    }

    private void AutoSync_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiInitialized) return;
        _autoSync = AutoSyncChk.IsChecked == true;
        _lastSyncSig = "";
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _autoSync = false;
        AutoSyncChk.IsChecked = false;
        _myChamp = null;
        Array.Clear(_allies);
        Array.Clear(_enemies);
        _bans.Clear();
        _jgStartSide = "AUTO";
        RefreshAllViews();
    }

    private void MyPick_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ChampionPickerWindow(_dd, _engine, _i18n, _settings.Language, T("select_you"), true) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _myChamp = dlg.SelectedChampionId;
            RefreshAllViews();
            if (!string.IsNullOrEmpty(_myChamp) && _activeTab == "Picks") SwitchTab("Build");
        }
    }

    private void PickAlly(int idx)
    {
        var dlg = new ChampionPickerWindow(_dd, _engine, _i18n, _settings.Language, T("select_ally", ("n", idx + 1)), true) { Owner = this };
        if (dlg.ShowDialog() == true) { _allies[idx] = dlg.SelectedChampionId; RefreshAllViews(); }
    }

    private void PickEnemy(int idx)
    {
        var dlg = new ChampionPickerWindow(_dd, _engine, _i18n, _settings.Language, T("select_enemy", ("n", idx + 1)), true) { Owner = this };
        if (dlg.ShowDialog() == true) { _enemies[idx] = dlg.SelectedChampionId; RefreshAllViews(); }
    }

    private void UsePick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cid)
        {
            _myChamp = cid;
            RefreshAllViews();
            SwitchTab("Build");
        }
    }

    private async void LangPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string code) await SetLanguageAsync(code);
    }

    public async Task SetLanguageAsync(string langCode)
    {
        if (!_i18n.SupportedLanguages.ContainsKey(langCode)) langCode = "en_US";
        _settings.Language = langCode;
        _settings.Save(_settingsPath);
        ApplyStaticTranslations();

        try
        {
            if (!_dd.TryLoadDiskCache(langCode))
            {
                SetLabelIfChanged(StatusPillLbl, T("loading_data"), "#FFB020");
                await _dd.LoadAsync(false, langCode);
            }
            _metaSync.EnsureLocale(langCode);
            SetLabelIfChanged(StatusPillLbl, T("patch_ready", ("ver", _dd.Version)), "#00E5D1");
            PatchInfoLbl.Text = T("active_patch_lbl", ("ver", _dd.Version), ("patch", _metaSync.Snapshot.PatchLabel));
            foreach (var k in _tabSigs.Keys.ToList()) { _tabSigs[k] = ""; _dirtyTabs[k] = true; }
            RefreshAllViews();
            _ = SyncMetaAsync(false);
        }
        catch { }
    }

    private async void MetaSync_Click(object sender, RoutedEventArgs e) => await SyncMetaAsync(true);

    private void MetaChanged_Toggle(object sender, RoutedEventArgs e)
    {
        if (!_uiInitialized) return;
        _metaChangedOnly = MetaChangedChk.IsChecked == true;
        RefreshAllViews();
    }

    private async void RefreshPatch_Click(object sender, RoutedEventArgs e)
    {
        PatchInfoLbl.Text = T("loading_data");
        try
        {
            await _dd.LoadAsync(true, _settings.Language);
            PatchInfoLbl.Text = T("active_patch_lbl", ("ver", _dd.Version), ("patch", _metaSync.Snapshot.PatchLabel));
            foreach (var k in _tabSigs.Keys.ToList()) { _tabSigs[k] = ""; _dirtyTabs[k] = true; }
            RefreshAllViews();
            await SyncMetaAsync(true);
        }
        catch (Exception ex) { PatchInfoLbl.Text = T("refresh_failed", ("exc", ex.Message)); }
    }

    private async Task ImportRunesAsync(AdaptiveBuildGuide guide)
    {
        if (_runeStatusLbl != null) _runeStatusLbl.Text = T("importing_runes");
        var (ok, msg) = await _riotLocal.PushRunePageAsync($"HopeDiff {guide.ChampName}", guide.PrimaryTree, guide.SecondaryTree, guide.Perks);
        if (_runeStatusLbl != null)
        {
            _runeStatusLbl.Text = msg;
            _runeStatusLbl.Foreground = HexBrush(ok ? "#2EE58A" : "#FFB020");
        }
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
        Topmost = _settings.AlwaysOnTop;
        Win32Overlay.ApplyOverlayStyles(this, _settings.AlwaysOnTop, _isClickThrough);
        PinBtn.Content = _settings.AlwaysOnTop ? T("pin") : T("unpin");
        _settings.Save(_settingsPath);
    }

    private void ToggleClickThrough()
    {
        _isClickThrough = !_isClickThrough;
        Win32Overlay.ApplyOverlayStyles(this, _settings.AlwaysOnTop, _isClickThrough);
        HotkeyHintLbl.Text = _isClickThrough ? T("ghost_on") : T("hide_hint", ("hk", _settings.Hotkey));
        HotkeyHintLbl.Foreground = HexBrush(_isClickThrough ? "#FFB020" : "#64748B");
    }

    private void ToggleVisibility()
    {
        if (_isHidden) { Show(); Win32Overlay.EnforceTopmost(this, _settings.AlwaysOnTop); _isHidden = false; }
        else { Hide(); _isHidden = true; }
    }

    private void Compact_Click(object sender, RoutedEventArgs e)
    {
        _isCompact = !_isCompact;
        if (_isCompact)
        {
            _savedWidth = Width; _savedHeight = Height;
            BodyGrid.Visibility = Visibility.Collapsed;
            CompactBar.Visibility = Visibility.Visible;
            CompactBtn.Content = "+";
            Height = 76; Width = 480;
        }
        else
        {
            CompactBar.Visibility = Visibility.Collapsed;
            BodyGrid.Visibility = Visibility.Visible;
            CompactBtn.Content = "—";
            Width = _savedWidth; Height = _savedHeight;
        }
    }

    private void Opacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiInitialized) return;
        _settings.Opacity = e.NewValue;
        Opacity = e.NewValue;
        _settings.Save(_settingsPath);
    }

    private void Hotkey_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiInitialized) return;
        if (HotkeyCombo.SelectedItem is ComboBoxItem ci && ci.Content is string val)
        {
            _settings.Hotkey = val;
            _settings.Save(_settingsPath);
            if (!_isClickThrough) HotkeyHintLbl.Text = T("hide_hint", ("hk", _settings.Hotkey));
        }
    }

    private void HardChamps_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiInitialized) return;
        _settings.IncludeHardChamps = HardChampsChk.IsChecked == true;
        _settings.Save(_settingsPath);
        RefreshAllViews();
    }

    private void AddComfort_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ChampionPickerWindow(_dd, _engine, _i18n, _settings.Language, T("select_you"), false) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.SelectedChampionId) && !_settings.PreferredChampions.Contains(dlg.SelectedChampionId))
        {
            _settings.PreferredChampions.Add(dlg.SelectedChampionId);
            _settings.Save(_settingsPath);
            ApplyStaticTranslations();
            RefreshAllViews();
        }
    }

    private void ClearComfort_Click(object sender, RoutedEventArgs e)
    {
        _settings.PreferredChampions.Clear();
        _settings.Save(_settingsPath);
        ApplyStaticTranslations();
        RefreshAllViews();
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.RiotApiKey = RiotKeyBox.Password.Trim();
        if (RegionCombo.SelectedItem is ComboBoxItem rc && rc.Content is string rval) _settings.RiotRegion = rval;
        _settings.FeedbackWebhookUrl = FbWebhookBox.Text.Trim();
        _settings.PostMatchPromptEnabled = PostMatchPromptChk.IsChecked == true;
        _settings.Save(_settingsPath);
        RefreshAllViews();
    }

    private void PostMatchPrompt_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiInitialized) return;
        _settings.PostMatchPromptEnabled = PostMatchPromptChk.IsChecked == true;
        _settings.Save(_settingsPath);
    }

    private static Control? FindTextInputAncestor(DependencyObject? src)
    {
        while (src != null)
        {
            if (src is TextBoxBase tb) return tb;
            if (src is PasswordBox pb) return pb;
            src = VisualTreeHelper.GetParent(src) ?? LogicalTreeHelper.GetParent(src);
        }
        return null;
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var input = FindTextInputAncestor(e.OriginalSource as DependencyObject);
        if (input != null)
            FocusTextInput(input);
        else if (_textInputFocused)
            ReleaseTextInputFocus();
    }

    private void FocusTextInput(Control input)
    {
        _textInputFocused = true;
        Win32Overlay.SetTextInputFocus(this, allowActivation: true, _settings.AlwaysOnTop, _isClickThrough);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            input.Focus();
            Keyboard.Focus(input);
        }), DispatcherPriority.Input);
    }

    private void ReleaseTextInputFocus()
    {
        if (!_textInputFocused) return;
        _textInputFocused = false;
        Keyboard.ClearFocus();
        Win32Overlay.SetTextInputFocus(this, allowActivation: false, _settings.AlwaysOnTop, _isClickThrough);
    }

    private void UpdateFeedbackTitle()
    {
        string champ = _lastMatchCtx?.ChampName ?? _currentGuide?.ChampName ?? "";
        FbTitleLbl.Text = !string.IsNullOrEmpty(champ)
            ? T("fb_title_match", ("champ", champ))
            : T("fb_title_manual");
    }

    private void OpenFeedbackBanner(PostMatchContext? matchCtx = null)
    {
        _fbBannerSeq++;
        if (matchCtx != null) _lastMatchCtx = matchCtx;
        _fbHelpful = true;
        _fbTags.Clear();
        FbCommentBox.Text = "";
        FbStatusLbl.Visibility = Visibility.Collapsed;
        UpdateFeedbackTitle();
        HighlightFeedbackButtons();
        FeedbackBar.Visibility = Visibility.Visible;
        if (matchCtx == null)
            FocusTextInput(FbCommentBox);
    }

    private void HighlightFeedbackButtons()
    {
        FbYesBtn.Background = HexBrush(_fbHelpful ? "#0F3A2B" : "#18263D");
        FbYesBtn.BorderBrush = HexBrush(_fbHelpful ? "#2EE58A" : "#253959");
        FbNoBtn.Background = HexBrush(!_fbHelpful ? "#3B1822" : "#18263D");
        FbNoBtn.BorderBrush = HexBrush(!_fbHelpful ? "#FF5A67" : "#253959");

        foreach (var btn in new[] { FbTagBuild, FbTagBoots, FbTagCounters, FbTagRadar, FbTagBug })
        {
            bool on = btn.Tag is string k && _fbTags.Contains(k);
            btn.Background = HexBrush(on ? "#D4A438" : "#18263D");
            btn.Foreground = HexBrush(on ? "#060910" : "#CBD5E1");
        }
    }

    private void FeedbackHdr_Click(object sender, RoutedEventArgs e)
    {
        if (FeedbackBar.Visibility == Visibility.Visible)
        {
            FeedbackBar.Visibility = Visibility.Collapsed;
            ReleaseTextInputFocus();
            return;
        }
        if (_isCompact) Compact_Click(this, e);
        OpenFeedbackBanner(null);
    }

    private void FbClose_Click(object sender, RoutedEventArgs e)
    {
        _fbBannerSeq++;
        FeedbackBar.Visibility = Visibility.Collapsed;
        ReleaseTextInputFocus();
    }

    private void FbRate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string r)
        {
            _fbHelpful = r == "YES";
            HighlightFeedbackButtons();
        }
    }

    private void FbTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            if (!_fbTags.Add(tag)) _fbTags.Remove(tag);
            HighlightFeedbackButtons();
        }
    }

    private void FbComment_Changed(object sender, TextChangedEventArgs e) =>
        FbCommentHintLbl.Visibility = string.IsNullOrEmpty(FbCommentBox.Text) ? Visibility.Visible : Visibility.Collapsed;

    private void FbComment_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            FbSend_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            FbClose_Click(sender, e);
        }
    }

    private async void FbSend_Click(object sender, RoutedEventArgs e)
    {
        int seq = _fbBannerSeq;
        FbSendBtn.IsEnabled = false;
        ReleaseTextInputFocus();
        try
        {
            var ctx = _lastMatchCtx ?? new PostMatchContext
            {
                ChampId = _myChamp ?? (_currentGuide?.ChampId ?? ""),
                ChampName = _currentGuide?.ChampName ?? "",
                Role = _myRole,
                BestBuild = _currentGuide?.BestBuildHeadline ?? "",
                SourceBadge = _currentGuide?.SourceBadge ?? "",
                Allies = _allies.Where(c => !string.IsNullOrEmpty(c)).Select(c => _dd.GetChampionName(c!)).ToList(),
                Enemies = _enemies.Where(c => !string.IsNullOrEmpty(c)).Select(c => _dd.GetChampionName(c!)).ToList(),
                PatchVersion = _dd.Version,
                Language = _settings.Language,
            };
            var entry = new FeedbackEntry
            {
                Helpful = _fbHelpful,
                Tags = _fbTags.ToList(),
                Comment = FbCommentBox.Text.Trim(),
                Context = ctx,
            };
            var (sentOnline, _, copied) = await _feedback.SubmitAsync(entry, _settings.FeedbackWebhookUrl);
            if (sentOnline)
            {
                FbStatusLbl.Text = T("fb_sent_online");
                FbStatusLbl.Foreground = HexBrush("#2EE58A");
            }
            else if (!string.IsNullOrWhiteSpace(_settings.FeedbackWebhookUrl))
            {
                FbStatusLbl.Text = copied
                    ? "Saved locally & copied to clipboard — webhook endpoint failed (check URL in Settings)."
                    : "Saved to data_cache/feedback_log.jsonl — webhook endpoint failed.";
                FbStatusLbl.Foreground = HexBrush("#FFB020");
            }
            else
            {
                FbStatusLbl.Text = T("fb_sent_clip");
                FbStatusLbl.Foreground = HexBrush("#2EE58A");
            }
            FbStatusLbl.Visibility = Visibility.Visible;
            await Task.Delay(3200);
            if (seq == _fbBannerSeq)
                FeedbackBar.Visibility = Visibility.Collapsed;
        }
        finally
        {
            FbSendBtn.IsEnabled = true;
        }
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        _pollTimer.Stop();
        _hotkeyTimer.Stop();
        Application.Current.Shutdown();
    }
}
