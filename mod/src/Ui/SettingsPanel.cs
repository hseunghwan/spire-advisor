using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using SpireAdvisor.Decisions;
using SpireAdvisor.Net;

namespace SpireAdvisor.Ui;

public readonly struct ModelOption
{
    public readonly string Id;
    public readonly string File;
    public readonly string Character;
    public readonly bool Active;
    public readonly bool Failed;
    public readonly bool IsDread;

    public ModelOption(string file, string character, bool active, bool failed, string? id = null, bool isDread = false)
    {
        Id = string.IsNullOrEmpty(id) ? file : id;
        File = file;
        Character = character;
        Active = active;
        Failed = failed;
        IsDread = isDread;
    }
}

/// <summary>
/// In-game Settings overlay (Layer 95, toggled via HUD header button or F11, closed via Esc/F11).
/// Uses ONLY plain Godot engine nodes (no custom Node subclasses) styled identically to <see cref="Hud"/>.
/// Exposes display/language/scale/Top-N/Top-P controls, model selection, built-in and custom user speed presets,
/// every timing/delay parameter with slider + step buttons, quick toggles, live immediate application,
/// debounced persistence to SpireAdvisor.config.json, and Reset Defaults.
/// </summary>
public sealed class SettingsPanel : IDisposable
{
    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly Func<bool> _getAutoplayEnabled;
    private readonly Action<bool> _setAutoplayEnabled;
    private readonly ManagedServer? _server;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;
    private readonly ScrollContainer _scroll;
    private readonly Label _statusLabel;
    private readonly Label _modelInfoLabel;
    private readonly Label _modelWarnLabel;
    private readonly Label _modelEmptyLabel;
    private readonly VBoxContainer _modelListBox;
    private readonly List<Button> _modelBtns = new List<Button>();
    private readonly List<string> _modelTargets = new List<string>();
    private string _modelUiSig = "";
    private readonly StyleBoxFlat _modelAutoActiveStyle;
    private readonly StyleBoxFlat _modelManualActiveStyle;
    private readonly StyleBoxFlat _modelMismatchActiveStyle;
    private readonly StyleBoxFlat _modelIdleStyle;
    private readonly StyleBoxFlat _modelHoverStyle;
    private readonly StyleBoxFlat _modelFailedStyle;
    private readonly float _scale;

    private readonly LineEdit _presetNameInput;
    private readonly HFlowContainer _customPresetsFlow;
    private readonly Label _customPresetsEmptyLabel;

    private readonly List<Action> _refreshers = new List<Action>();
    private bool _suppressCallbacks;
    private bool _dragging;
    private Vector2 _dragOffset;
    private bool _positionedOnce;

    private bool _saveDirty;
    private double _saveDueMs;
    private double _savedToastUntilMs;
    private double _lastTickMs;

    private readonly Action _onEscPressed;
    private readonly Action _onEscReleased;
    private bool _escPressedBound;
    private bool _escReleasedBound;
    private bool _escBlocking;
    private double _escReleaseMinCleanupMs;
    private double _escReleaseCleanupAtMs;

    /// <summary>Invoked immediately whenever any setting changes so AutoPlay, Highlighter, and BackgroundGuard apply live.</summary>
    public Action? Changed;

    /// <summary>Invoked when Language or HUD Scale changes and the overlay UI needs to be rebuilt live.</summary>
    public Action? UiRebuildRequested;

    /// <summary>Invoked when the settings overlay closes so the advisor loop can immediately refresh UI highlights.</summary>
    public Action? Closed;

    /// <summary>Invoked when the user clicks "Auto" or a specific .pt model in Settings.</summary>
    public Action<string>? SelectModelRequested;

    /// <summary>Invoked when Settings opens or the user clicks Refresh to hot-scan models/.</summary>
    public Action? RefreshModelsRequested;

    public bool Visible => _layer.Visible;

    public Vector2 PanelPosition => _panel.Position;

    public SettingsPanel(
        Node parent,
        Config cfg,
        string configPath,
        float scale,
        Func<bool> getAutoplayEnabled,
        Action<bool> setAutoplayEnabled,
        ManagedServer? server = null,
        Vector2? initialPosition = null)
    {
        _cfg = cfg;
        _configPath = configPath;
        _scale = Math.Clamp(scale, 0.65f, 1.8f);
        _getAutoplayEnabled = getAutoplayEnabled;
        _setAutoplayEnabled = setAutoplayEnabled;
        _server = server;
        _onEscPressed = () =>
        {
            if (Visible)
            {
                Hide(fromEsc: true);
            }
        };
        _onEscReleased = () =>
        {
            if (!Visible)
            {
                UnbindEscAll();
            }
        };

        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;

        _layer = new CanvasLayer { Layer = 95, Name = "SpireAdvisorSettings", Visible = false };
        parent.AddChild(_layer);

        _panel = new PanelContainer
        {
            Name = "SettingsPanel",
            MouseFilter = Control.MouseFilterEnum.Stop,
            FocusMode = Control.FocusModeEnum.All,
        };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = Entry.IsBetaVersion
                ? new Color(0.038f, 0.052f, 0.076f, 0.96f)
                : new Color(0.050f, 0.062f, 0.082f, 0.95f),
            BorderColor = new Color(accent, 0.92f),
            ShadowColor = new Color(0f, 0f, 0f, 0.65f),
            ShadowSize = (int)(16 * _scale),
        };
        box.SetBorderWidthAll(Math.Max(1, (int)(2 * _scale)));
        box.SetCornerRadiusAll((int)(12 * _scale));
        box.SetContentMarginAll(14 * _scale);
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer root = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddThemeConstantOverride("separation", (int)(8 * _scale));
        _panel.AddChild(root);

        // ---- Header (draggable handle) ----
        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", (int)(8 * _scale));
        root.AddChild(head);

        MakeLabel(head, Labels.T($"⚙ SpireAdvisor v{Entry.Version} · 设置", $"⚙ SpireAdvisor v{Entry.Version} · Settings", $"⚙ SpireAdvisor v{Entry.Version} · 설정"), 17, accent, bold: true);
        if (Entry.IsBetaVersion)
        {
            head.AddChild(Hud.CreateBetaBadge(_scale));
        }
        Control headSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddChild(headSpacer);
        MakeLabel(head, $"{cfg.SettingsKey} / Esc", 12, accentDim);
        Button closeX = MakeButton(head, "✕", 13, new Color(accent, 0.10f), new Color(accent, 0.45f), Hud.Cream);
        closeX.CustomMinimumSize = new Vector2(28 * _scale, 24 * _scale);
        closeX.Pressed += Hide;

        AddSeparator(root);

        // ---- Built-in Speed Presets Bar (HFlowContainer wraps cleanly on narrow screens) ----
        HFlowContainer presetRow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        presetRow.AddThemeConstantOverride("h_separation", (int)(6 * _scale));
        presetRow.AddThemeConstantOverride("v_separation", (int)(4 * _scale));
        root.AddChild(presetRow);

        Label presetTitle = MakeLabel(presetRow, Labels.T("节奏预设:", "Presets:", "프리셋:"), 13, accent, bold: true);
        presetTitle.CustomMinimumSize = new Vector2(68 * _scale, 0);

        AddPresetButton(presetRow, Labels.T("极速", "Fast", "초고속"),
            combat: 280, endTurn: 350, cardSel: 450, map: 900, macro: 700, shopOpen: 600, autoProc: 250, gameOver: 2500, menuStart: 1500);
        AddPresetButton(presetRow, Labels.T("标准 (默认)", "Standard", "표준 (기본)"),
            combat: 650, endTurn: 800, cardSel: 900, map: 1500, macro: 1500, shopOpen: 800, autoProc: 500, gameOver: 4000, menuStart: 2500);
        AddPresetButton(presetRow, Labels.T("舒适观赏", "Watchable", "편안한 관전"),
            combat: 1000, endTurn: 1200, cardSel: 1400, map: 2400, macro: 2200, shopOpen: 1100, autoProc: 750, gameOver: 5000, menuStart: 3000);
        AddPresetButton(presetRow, Labels.T("慢速解说", "Slow", "느린 해설"),
            combat: 1500, endTurn: 1800, cardSel: 2000, map: 3500, macro: 3200, shopOpen: 1500, autoProc: 1000, gameOver: 6500, menuStart: 4000);

        // ---- Scrollable Settings Body (prevents overflow on 720p / scaled HUDs) ----
        _scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        root.AddChild(_scroll);

        VBoxContainer body = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        body.AddThemeConstantOverride("separation", (int)(6 * _scale));
        _scroll.AddChild(body);

        // ---- Section 0: Interface & Display (Language, Scale, TopN, TopP, Extra Rows) ----
        AddSectionHeader(body, Labels.T("界面与显示", "Interface & Display", "인터페이스 및 표시"));

        HFlowContainer langRow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        langRow.AddThemeConstantOverride("h_separation", (int)(6 * _scale));
        langRow.AddThemeConstantOverride("v_separation", (int)(4 * _scale));
        body.AddChild(langRow);

        Label langTitle = MakeLabel(langRow, Labels.T("界面语言:", "Language:", "언어:"), 12, Hud.Muted);
        langTitle.CustomMinimumSize = new Vector2(72 * _scale, 0);
        AddChoicePill(langRow, Labels.T("跟随游戏", "Follow Game", "게임 따라가기"),
            () => Config.NormalizeLanguage(_cfg.Language) == "auto",
            () => ApplyLanguage("auto"));
        AddChoicePill(langRow, "简体中文",
            () => Config.NormalizeLanguage(_cfg.Language) == "zh",
            () => ApplyLanguage("zh"));
        AddChoicePill(langRow, "English",
            () => Config.NormalizeLanguage(_cfg.Language) == "en",
            () => ApplyLanguage("en"));
        AddChoicePill(langRow, "한국어",
            () => Config.NormalizeLanguage(_cfg.Language) == "ko",
            () => ApplyLanguage("ko"));

        AddScaleRow(body, Labels.T("界面缩放", "HUD Scale", "HUD 크기"));

        HFlowContainer dispRow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        dispRow.AddThemeConstantOverride("h_separation", (int)(8 * _scale));
        dispRow.AddThemeConstantOverride("v_separation", (int)(6 * _scale));
        body.AddChild(dispRow);

        AddCycleSelector(dispRow, Labels.T("显示条数:", "Top-N:", "표시 개수:"), 16,
            () => Math.Clamp(_cfg.TopN, 1, 16) - 1,
            idx =>
            {
                _cfg.TopN = idx + 1;
                NotifyChanged(immediateSave: true);
            },
            idx => Labels.T($"{idx + 1} 条", $"{idx + 1} rows", $"{idx + 1}개"),
            compact: true);

        Label topPLabel = MakeLabel(dispRow, Labels.T("概率截断:", "Top-P:", "확률 컷:"), 12, Hud.Muted);
        topPLabel.TooltipText = Labels.T(
            "仅展示累计概率达到该阈值的动作（始终保留第 1 推荐）",
            "Hide low-probability tail actions past this cumulative cutoff (always keeps #1)",
            "누적 확률이 이 기준에 도달할 때까지의 행동만 표시 (1순위 추천은 항상 유지)");
        AddChoicePill(dispRow, Labels.T("不限", "Off", "제한 없음"), () => _cfg.TopP >= 0.999f, () => SetTopP(1.0f));
        AddChoicePill(dispRow, "99%", () => Math.Abs(_cfg.TopP - 0.99f) < 0.005f, () => SetTopP(0.99f));
        AddChoicePill(dispRow, "95%", () => Math.Abs(_cfg.TopP - 0.95f) < 0.005f, () => SetTopP(0.95f));
        AddChoicePill(dispRow, "90%", () => Math.Abs(_cfg.TopP - 0.90f) < 0.005f, () => SetTopP(0.90f));

        AddTogglePill(dispRow, Labels.T("战斗附带结束回合/药水行", "Extra Combat End-Turn/Potion Rows", "전투 시 턴 종료/물약 행 추가"),
            () => _cfg.ShowCombatExtraRows,
            v => { _cfg.ShowCombatExtraRows = v; NotifyChanged(immediateSave: true); },
            expand: false);

        // ---- Section 1: Model Selection (Auto / Manual) ----
        _modelAutoActiveStyle = MakeStyle(new Color(Hud.Good, 0.20f), new Color(Hud.Good, 0.82f), 6, 8, 4);
        _modelManualActiveStyle = MakeStyle(new Color(accent, 0.22f), new Color(accent, 0.90f), 6, 8, 4);
        _modelMismatchActiveStyle = MakeStyle(new Color(Hud.Bad, 0.20f), new Color(Hud.Bad, 0.85f), 6, 8, 4);
        _modelIdleStyle = MakeStyle(new Color(1f, 1f, 1f, 0.05f), new Color(accentDim, 0.40f), 6, 8, 4);
        _modelHoverStyle = MakeStyle(new Color(accent, 0.16f), new Color(accent, 0.78f), 6, 8, 4);
        _modelFailedStyle = MakeStyle(new Color(Hud.Bad, 0.10f), new Color(Hud.Bad, 0.45f), 6, 8, 4);

        AddSectionHeader(body, Labels.T("模型选择（自动按角色 / 手动指定）", "Model Selection (Auto / Manual)", "모델 선택 (캐릭터별 자동 / 수동)"));

        HBoxContainer modelHeadRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        modelHeadRow.AddThemeConstantOverride("separation", (int)(6 * _scale));
        body.AddChild(modelHeadRow);

        _modelInfoLabel = MakeLabel(modelHeadRow, Labels.T("当前模型: 读取中…", "Active model: loading…", "현재 모델: 불러오는 중…"), 12, Hud.Cream);
        _modelInfoLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _modelInfoLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        Button refreshModelsBtn = MakeButton(modelHeadRow, Labels.T("🔄 刷新列表", "🔄 Refresh", "🔄 새로고침"), 12, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.60f), Hud.Cream);
        refreshModelsBtn.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        refreshModelsBtn.Pressed += () => RefreshModelsRequested?.Invoke();

        _modelWarnLabel = MakeLabel(body, "", 12, Hud.Mid, bold: true);
        _modelWarnLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _modelWarnLabel.Visible = false;

        _modelListBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modelListBox.AddThemeConstantOverride("separation", (int)(4 * _scale));
        body.AddChild(_modelListBox);

        _modelEmptyLabel = MakeLabel(body, Labels.T("模型目录暂无 .pt 文件，请放入权重后点击「刷新列表」", "No .pt files found; add weights and click Refresh", "모델 폴더에 .pt 파일 없음. 가중치를 넣고 '새로고침'을 누르세요"), 12, Hud.Muted);
        _modelEmptyLabel.Visible = false;

        // ---- Section 2: Quick Toggles ----
        AddSectionHeader(body, Labels.T("功能开关", "Feature Toggles", "기능 켜기/끄기"));
        HFlowContainer toggleFlow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        toggleFlow.AddThemeConstantOverride("h_separation", (int)(8 * _scale));
        toggleFlow.AddThemeConstantOverride("v_separation", (int)(6 * _scale));
        body.AddChild(toggleFlow);

        AddTogglePill(toggleFlow, Labels.T($"自动爬塔 ({cfg.AutoplayKey})", $"Auto-Play ({cfg.AutoplayKey})", $"자동 플레이 ({cfg.AutoplayKey})"),
            _getAutoplayEnabled,
            v => { _setAutoplayEnabled(v); Changed?.Invoke(); },
            expand: false);

        AddTogglePill(toggleFlow, Labels.T($"画面高亮 ({cfg.HighlightKey})", $"Highlights ({cfg.HighlightKey})", $"화면 하이라이트 ({cfg.HighlightKey})"),
            () => _cfg.HighlightEnabled,
            v => { _cfg.HighlightEnabled = v; NotifyChanged(immediateSave: true); },
            expand: false);

        AddTogglePill(toggleFlow, Labels.T($"单步辅助 ({cfg.AssistKey})", $"Assist ({cfg.AssistKey})", $"단계별 보조 ({cfg.AssistKey})"),
            () => _cfg.AssistClickEnabled,
            v => { _cfg.AssistClickEnabled = v; NotifyChanged(immediateSave: true); },
            expand: false);

        AddTogglePill(toggleFlow, Labels.T("结算后自动开新局", "Auto-Restart After Run", "런 종료 후 자동 재시작"),
            () => _cfg.AutoplayAutoRestart,
            v => { _cfg.AutoplayAutoRestart = v; NotifyChanged(immediateSave: true); },
            expand: false);

        AddTogglePill(toggleFlow, Labels.T("自动运行时后台保活", "Background Keep-Alive", "자동 실행 시 백그라운드 유지"),
            () => _cfg.BackgroundKeepAlive,
            v => { _cfg.BackgroundKeepAlive = v; NotifyChanged(immediateSave: true); },
            expand: false);

        AddTogglePill(toggleFlow, Labels.T("顶栏实时胜率", "Top-Bar Win Rate", "상단 바 실시간 승률"),
            () => _cfg.ShowTopbarWinrate,
            v => { _cfg.ShowTopbarWinrate = v; NotifyChanged(immediateSave: true); },
            expand: false);

        if (_server != null)
        {
            HFlowContainer srvRow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            srvRow.AddThemeConstantOverride("h_separation", (int)(6 * _scale));
            srvRow.AddThemeConstantOverride("v_separation", (int)(6 * _scale));
            body.AddChild(srvRow);

            AddTogglePill(srvRow, Labels.T("自动启停本地服务", "Auto Server", "추론 서버 자동 관리"),
                () => _cfg.AutoManageServer,
                v =>
                {
                    _cfg.AutoManageServer = v;
                    _server.ApplyAutoManageSetting(v);
                    NotifyChanged(immediateSave: true);
                },
                expand: false);

            Button openModels = MakeButton(srvRow, Labels.T("📂 模型目录", "📂 Models", "📂 모델 폴더"), 12, new Color(accent, 0.12f), new Color(accent, 0.55f), accent);
            openModels.Pressed += _server.OpenModelsFolder;

            Button restartSrv = MakeButton(srvRow, Labels.T("🔄 重启服务", "🔄 Restart", "🔄 서버 재시작"), 12, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.60f), Hud.Cream);
            restartSrv.Pressed += _server.RequestRestart;

            Button dlModels = MakeButton(srvRow, Labels.T("🌐 下载权重", "🌐 Weights", "🌐 가중치 다운로드"), 12, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.60f), Hud.Cream);
            dlModels.Pressed += _server.OpenDownloadPage;
        }

        // Auto-restart target mode, character & ascension (default: follow last played run)
        HFlowContainer restartFlow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        restartFlow.AddThemeConstantOverride("h_separation", (int)(8 * _scale));
        restartFlow.AddThemeConstantOverride("v_separation", (int)(6 * _scale));
        body.AddChild(restartFlow);

        (string Id, string Zh, string En, string Ko)[] modeOpts =
        {
            ("AUTO", "跟随上局", "Follow Last", "이전 런 따라가기"),
            ("STANDARD", "标准", "Standard", "표준"),
            ("DREAD", "恐惧", "Dread", "공포"),
        };
        AddCycleSelector(restartFlow, Labels.T("重开模式:", "Restart Mode:", "재시작 모드:"), modeOpts.Length,
            () =>
            {
                string cur = Config.NormalizeAutoplayGameMode(_cfg.AutoplayGameMode);
                for (int i = 0; i < modeOpts.Length; i++)
                {
                    if (string.Equals(modeOpts[i].Id, cur, StringComparison.OrdinalIgnoreCase)) return i;
                }
                return 0;
            },
            idx =>
            {
                _cfg.AutoplayGameMode = modeOpts[idx].Id;
                NotifyChanged(immediateSave: true);
            },
            idx => Labels.T(modeOpts[idx].Zh, modeOpts[idx].En, modeOpts[idx].Ko),
            compact: true);

        (string Id, string Zh, string En, string Ko)[] charOpts =
        {
            ("AUTO", "跟随上局", "Follow Last", "이전 런 따라가기"),
            ("IRONCLAD", "铁甲战士", "Ironclad", "아이언클래드"),
            ("SILENT", "静默猎手", "Silent", "사일런트"),
            ("DEFECT", "故障机器人", "Defect", "디펙트"),
            ("FOOL", "愚者", "Fool", "바보"),
            ("REGENT", "储君", "Regent", "리젠트"),
            ("NECROBINDER", "亡灵契约师", "Necrobinder", "네크로바인더"),
        };
        AddCycleSelector(restartFlow, Labels.T("重开角色:", "Restart Char:", "재시작 캐릭터:"), charOpts.Length,
            () =>
            {
                string cur = (_cfg.AutoplayCharacter ?? "AUTO").Trim().ToUpperInvariant();
                for (int i = 0; i < charOpts.Length; i++)
                {
                    if (string.Equals(charOpts[i].Id, cur, StringComparison.OrdinalIgnoreCase)) return i;
                }
                return 0;
            },
            idx =>
            {
                _cfg.AutoplayCharacter = charOpts[idx].Id;
                NotifyChanged(immediateSave: true);
            },
            idx => Labels.T(charOpts[idx].Zh, charOpts[idx].En, charOpts[idx].Ko),
            compact: true);

        AddCycleSelector(restartFlow, Labels.T("重开进阶:", "Ascension:", "재시작 승천:"), 12,
            () => Math.Clamp(_cfg.AutoplayAscension, -1, 10) + 1,
            idx =>
            {
                _cfg.AutoplayAscension = idx - 1;
                NotifyChanged(immediateSave: true);
            },
            idx => idx == 0 ? Labels.T("跟随上局", "Follow Last", "이전 런 따라가기") : $"A{idx - 1}",
            compact: true);

        // ---- Section 3: Custom Speed Presets (TODO #2) ----
        AddSectionHeader(body, Labels.T("自定义速度模板（保存全部 12 项时长）", "Custom Speed Presets (All 12 Timers)", "사용자 템플릿 (12개 시간 전체 저장)"));

        HBoxContainer savePresetRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        savePresetRow.AddThemeConstantOverride("separation", (int)(6 * _scale));
        body.AddChild(savePresetRow);

        _presetNameInput = new LineEdit
        {
            PlaceholderText = Labels.T("输入模板名（如：直播慢速 / 挂机极速）", "Preset name (e.g. Stream / Fast Farm)", "템플릿 이름 (예: 방송용 느림 / 방치 초고속)"),
            MaxLength = 24,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClearButtonEnabled = true,
        };
        if (Hud.BodyFont != null)
        {
            _presetNameInput.AddThemeFontOverride("font", Hud.BodyFont);
        }
        _presetNameInput.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(12 * _scale)));
        _presetNameInput.AddThemeColorOverride("font_color", Hud.Cream);
        _presetNameInput.AddThemeColorOverride("font_placeholder_color", Hud.Muted);
        _presetNameInput.AddThemeStyleboxOverride("normal", MakeStyle(new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), 5, 8, 4));
        _presetNameInput.AddThemeStyleboxOverride("focus", MakeStyle(new Color(1f, 1f, 1f, 0.10f), new Color(accent, 0.90f), 5, 8, 4));
        _presetNameInput.TextSubmitted += _ => SaveCurrentAsCustomPreset();
        savePresetRow.AddChild(_presetNameInput);

        Button savePresetBtn = MakeButton(savePresetRow, Labels.T("💾 保存模板", "💾 Save Preset", "💾 템플릿 저장"), 12, new Color(accent, 0.16f), new Color(accent, 0.72f), accent);
        savePresetBtn.TooltipText = Labels.T(
            "将下方 12 项延迟与扫描参数保存为自定义模板（同名自动覆盖）",
            "Save all 12 delay and scan parameters below as a named preset (overwrites same name)",
            "아래 12개 지연·스캔 값을 사용자 템플릿으로 저장 (같은 이름은 덮어쓰기)");
        savePresetBtn.Pressed += SaveCurrentAsCustomPreset;

        _customPresetsFlow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _customPresetsFlow.AddThemeConstantOverride("h_separation", (int)(6 * _scale));
        _customPresetsFlow.AddThemeConstantOverride("v_separation", (int)(5 * _scale));
        body.AddChild(_customPresetsFlow);

        _customPresetsEmptyLabel = MakeLabel(body, Labels.T("暂无自定义模板：调好下方时长后输入名称即可一键保存与切换", "No custom presets yet: tune timers below, enter a name, and click Save Preset", "사용자 템플릿 없음: 아래 시간을 조정하고 이름을 입력한 뒤 '템플릿 저장'을 누르세요"), 12, Hud.Muted);
        _customPresetsEmptyLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        RebuildCustomPresetsUi();

        // ---- Section 4: Combat & Action Delays ----
        AddSectionHeader(body, Labels.T("战斗与操作时长（毫秒 / 秒）", "Combat & Action Delays (ms / s)", "전투 및 조작 지연 (ms / 초)"));

        AddTimerRow(body,
            Labels.T("战斗出牌 / 用药间隔", "Combat Card / Potion", "전투 카드 / 물약 간격"),
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayCombatCardMs,
            v => _cfg.AutoplayDelayCombatCardMs = v);

        AddTimerRow(body,
            Labels.T("战斗结束回合延迟", "Combat End Turn", "전투 턴 종료 지연"),
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayCombatEndTurnMs,
            v => _cfg.AutoplayDelayCombatEndTurnMs = v);

        AddTimerRow(body,
            Labels.T("选牌界面每步延迟", "Card Select Pick", "카드 선택 단계별 지연"),
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayCardSelectMs,
            v => _cfg.AutoplayDelayCardSelectMs = v);

        AddTimerRow(body,
            Labels.T("选地图路线延迟", "Map Node Travel", "지도 경로 선택 지연"),
            50, 10000, 30000, 100,
            () => _cfg.AutoplayDelayMapMs,
            v => _cfg.AutoplayDelayMapMs = v);

        AddTimerRow(body,
            Labels.T("商店 / 事件 / 火堆 / 奖励延迟", "Shop / Event / Rest / Reward", "상점 / 이벤트 / 휴식처 / 보상 지연"),
            50, 10000, 30000, 100,
            () => _cfg.AutoplayDelayMacroMs,
            v => _cfg.AutoplayDelayMacroMs = v);

        AddTimerRow(body,
            Labels.T("打开商店货架等待", "Shop Inventory Open Wait", "상점 진열대 열기 대기"),
            600, 5000, 15000, 50,
            () => _cfg.AutoplayDelayShopOpenMs,
            v => _cfg.AutoplayDelayShopOpenMs = v);

        AddTimerRow(body,
            Labels.T("自动推进 / 拾金币延迟", "Auto-Proceed & Gold", "자동 진행 / 골드 획득 지연"),
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayAutoProceedMs,
            v => _cfg.AutoplayDelayAutoProceedMs = v);

        // ---- Section 5: Flow, Scan & Safety Timers ----
        AddSectionHeader(body, Labels.T("结算、扫描与保护时长", "Flow, Scan & Protection Timers", "결산, 스캔 및 보호 시간"));

        AddTimerRow(body,
            Labels.T("结算界面停留时长", "Game Over Summary Pause", "결산 화면 표시 시간"),
            500, 20000, 30000, 250,
            () => _cfg.AutoplayDelayGameOverMs,
            v => _cfg.AutoplayDelayGameOverMs = v);

        AddTimerRow(body,
            Labels.T("主菜单自动开局等待", "Main Menu Auto-Start Wait", "메인 메뉴 자동 시작 대기"),
            500, 15000, 30000, 250,
            () => _cfg.AutoplayDelayMenuStartMs,
            v => _cfg.AutoplayDelayMenuStartMs = v);

        AddTimerRow(body,
            Labels.T("决策画面扫描间隔", "Decision Scan Interval", "결정 화면 스캔 간격"),
            30, 1000, 2000, 10,
            () => _cfg.ScanIntervalMs,
            v => _cfg.ScanIntervalMs = v);

        AddTimerRow(body,
            Labels.T("防悬浮窗遮挡延迟 (0=关)", "Hover Tooltip Clear (0=Off)", "툴팁 가림 방지 지연 (0=끔)"),
            0, 5000, 10000, 100,
            () => _cfg.AutoplayHoverClearMs,
            v => _cfg.AutoplayHoverClearMs = v,
            zeroLabel: Labels.T("关闭", "Off", "끔"));

        AddTimerRow(body,
            Labels.T("防连点冷却时长", "Anti-Double-Click Guard", "연속 클릭 방지 대기"),
            500, 10000, 15000, 250,
            () => _cfg.AutoplayDoubleClickGuardMs,
            v => _cfg.AutoplayDoubleClickGuardMs = v);

        // ---- Footer ----
        AddSeparator(root);
        HBoxContainer foot = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        foot.AddThemeConstantOverride("separation", (int)(8 * _scale));
        root.AddChild(foot);

        _statusLabel = MakeLabel(foot, DefaultStatusText(), 12, Hud.Muted);
        _statusLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        Button resetBtn = MakeButton(foot, Labels.T("恢复默认", "Reset Defaults", "기본값 복원"), 13, new Color(Hud.Bad, 0.14f), new Color(Hud.Bad, 0.55f), Hud.Cream);
        resetBtn.TooltipText = Labels.T("恢复默认数值与界面选项（不会删除已保存的自定义速度模板）", "Restore default values & display options (keeps saved custom speed presets)", "기본 수치와 표시 옵션 복원 (저장된 사용자 템플릿은 유지)");
        resetBtn.Pressed += ResetDefaults;

        Button closeBtn = MakeButton(foot, Labels.T("关闭", "Close", "닫기"), 13, new Color(accent, 0.18f), new Color(accent, 0.80f), accent);
        closeBtn.CustomMinimumSize = new Vector2(76 * _scale, 0);
        closeBtn.Pressed += Hide;

        if (initialPosition.HasValue)
        {
            _positionedOnce = true;
            _panel.Position = initialPosition.Value;
        }

        _panel.GuiInput += OnGuiInput;
        RefreshFromConfig();
    }

    public void Dispose()
    {
        FlushSaveNow();
        UnbindEscAll();
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer.GetParent()?.RemoveChild(_layer);
            _layer.QueueFree();
        }
    }

    private static string DefaultStatusText() =>
        Labels.T("拖动面板顶部可移动 · 所有修改实时生效并自动保存", "Drag panel to move · Changes apply live & auto-save", "상단을 끌어 이동 · 변경 즉시 적용·자동 저장");

    private void ShowToast(string text, Color color, double durationMs = 2200)
    {
        _statusLabel.Text = text;
        _statusLabel.AddThemeColorOverride("font_color", color);
        _savedToastUntilMs = (_lastTickMs > 0 ? _lastTickMs : Time.GetTicksMsec()) + durationMs;
    }

    private void ApplyLanguage(string lang)
    {
        string norm = Config.NormalizeLanguage(lang);
        if (string.Equals(Config.NormalizeLanguage(_cfg.Language), norm, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _cfg.Language = norm;
        NotifyChanged(immediateSave: true);
        UiRebuildRequested?.Invoke();
    }

    private void SetTopP(float p)
    {
        _cfg.TopP = p;
        _cfg.ClampTimings();
        RefreshFromConfig();
        NotifyChanged(immediateSave: true);
    }

    private void SaveCurrentAsCustomPreset()
    {
        string name = (_presetNameInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(name))
        {
            int n = (_cfg.CustomSpeedPresets?.Count ?? 0) + 1;
            string prefix = Labels.T("模板 ", "Preset ", "템플릿 ");
            while (_cfg.CustomSpeedPresets != null && _cfg.CustomSpeedPresets.Exists(p => string.Equals(p.Name, prefix + n, StringComparison.OrdinalIgnoreCase)))
            {
                n++;
            }
            name = prefix + n;
        }
        bool existed = _cfg.CustomSpeedPresets != null && _cfg.CustomSpeedPresets.Exists(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        CustomSpeedPreset saved = _cfg.SaveOrUpdateCustomPreset(name);
        _presetNameInput.Text = saved.Name;
        RebuildCustomPresetsUi();
        NotifyChanged(immediateSave: true);
        ShowToast(
            existed
                ? Labels.T($"✓ 已覆盖模板「{saved.Name}」", $"✓ Updated preset '{saved.Name}'", $"✓ 템플릿 '{saved.Name}' 덮어씀")
                : Labels.T($"✓ 已保存模板「{saved.Name}」", $"✓ Saved preset '{saved.Name}'", $"✓ 템플릿 '{saved.Name}' 저장됨"),
            Hud.Good);
    }

    private void RebuildCustomPresetsUi()
    {
        foreach (Node child in _customPresetsFlow.GetChildren())
        {
            _customPresetsFlow.RemoveChild(child);
            child.QueueFree();
        }
        List<CustomSpeedPreset> list = _cfg.CustomSpeedPresets ?? new List<CustomSpeedPreset>();
        _customPresetsEmptyLabel.Visible = list.Count == 0;
        _customPresetsFlow.Visible = list.Count > 0;
        Color accent = Hud.ThemeAccent;
        for (int i = 0; i < list.Count; i++)
        {
            CustomSpeedPreset preset = list[i];
            HBoxContainer chip = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            chip.AddThemeConstantOverride("separation", Math.Max(1, (int)(2 * _scale)));
            _customPresetsFlow.AddChild(chip);

            Button applyBtn = MakeButton(chip, preset.Name, 12, new Color(accent, 0.12f), new Color(accent, 0.55f), Hud.Cream);
            applyBtn.TooltipText = Labels.T(
                $"点击应用「{preset.Name}」\n出牌 {preset.AutoplayDelayCombatCardMs}ms · 结束 {preset.AutoplayDelayCombatEndTurnMs}ms · 选牌 {preset.AutoplayDelayCardSelectMs}ms\n地图 {preset.AutoplayDelayMapMs}ms · 商店/事件 {preset.AutoplayDelayMacroMs}ms · 扫描 {preset.ScanIntervalMs}ms",
                $"Click to apply '{preset.Name}'\nCard {preset.AutoplayDelayCombatCardMs}ms · EndTurn {preset.AutoplayDelayCombatEndTurnMs}ms · Select {preset.AutoplayDelayCardSelectMs}ms\nMap {preset.AutoplayDelayMapMs}ms · Macro {preset.AutoplayDelayMacroMs}ms · Scan {preset.ScanIntervalMs}ms",
                $"클릭하여 '{preset.Name}' 적용\n카드 {preset.AutoplayDelayCombatCardMs}ms · 턴 종료 {preset.AutoplayDelayCombatEndTurnMs}ms · 선택 {preset.AutoplayDelayCardSelectMs}ms\n지도 {preset.AutoplayDelayMapMs}ms · 상점/이벤트 {preset.AutoplayDelayMacroMs}ms · 스캔 {preset.ScanIntervalMs}ms");
            applyBtn.Pressed += () =>
            {
                _cfg.ApplyCustomSpeedPreset(preset);
                _presetNameInput.Text = preset.Name;
                RefreshFromConfig();
                NotifyChanged(immediateSave: true);
                ShowToast(Labels.T($"✓ 已应用模板「{preset.Name}」", $"✓ Applied preset '{preset.Name}'", $"✓ 템플릿 '{preset.Name}' 적용됨"), Hud.Good);
            };

            Button delBtn = MakeButton(chip, "✕", 11, new Color(Hud.Bad, 0.12f), new Color(Hud.Bad, 0.50f), Hud.Muted);
            delBtn.TooltipText = Labels.T($"删除模板「{preset.Name}」", $"Delete preset '{preset.Name}'", $"템플릿 '{preset.Name}' 삭제");
            delBtn.CustomMinimumSize = new Vector2(22 * _scale, 0);
            string delName = preset.Name;
            delBtn.Pressed += () =>
            {
                if (_cfg.DeleteCustomSpeedPreset(delName))
                {
                    RebuildCustomPresetsUi();
                    NotifyChanged(immediateSave: true);
                    ShowToast(Labels.T($"已删除模板「{delName}」", $"Deleted preset '{delName}'", $"템플릿 '{delName}' 삭제됨"), Hud.Mid);
                }
            };
        }
    }

    public void Toggle()
    {
        if (Visible) Hide();
        else Show();
    }

    public void Show()
    {
        RefreshFromConfig();
        RefreshModelsRequested?.Invoke();
        FitToViewport();
        _layer.Visible = true;
        BindEsc();
        _panel.GrabFocus();
    }

    public void SetModelState(
        IReadOnlyList<ModelOption> models,
        string selectionMode,
        string selectedModel,
        string activeModelFile,
        string activeModelChar,
        string runChar,
        bool switching,
        string? warningText,
        bool warningSevere,
        int activeModelVersion = 0,
        string? protocolTag = null)
    {
        bool isAuto = !string.Equals(selectionMode, "manual", StringComparison.OrdinalIgnoreCase);

        if (switching)
        {
            _modelInfoLabel.Text = Labels.T("⏳ 正在切换并加载模型，请稍候…", "⏳ Switching & loading model…", "⏳ 모델 전환 및 로딩 중…");
            _modelInfoLabel.AddThemeColorOverride("font_color", Hud.Mid);
        }
        else if (!string.IsNullOrEmpty(activeModelFile))
        {
            string charTag = string.IsNullOrEmpty(activeModelChar)
                ? Labels.T("未识别角色", "Unknown role", "알 수 없는 캐릭터")
                : Labels.CharacterName(activeModelChar);
            string modeTag = isAuto ? Labels.T("自动匹配", "Auto", "자동 매칭") : Labels.T("手动固定", "Manual", "수동 고정");
            string fullModel = Labels.FormatModelVersion(activeModelFile, activeModelVersion, protocolTag);
            _modelInfoLabel.Text = Labels.T(
                $"当前: {fullModel} · [{charTag}] · {modeTag}",
                $"Active: {fullModel} · [{charTag}] · {modeTag}",
                $"현재: {fullModel} · [{charTag}] · {modeTag}");
            _modelInfoLabel.TooltipText = _modelInfoLabel.Text;
            _modelInfoLabel.AddThemeColorOverride("font_color", isAuto ? Hud.Good : Hud.ThemeAccent);
        }
        else
        {
            _modelInfoLabel.Text = Labels.T("当前: 未连接推理服务", "Active: server not connected", "현재: 추론 서버 미연결");
            _modelInfoLabel.TooltipText = "";
            _modelInfoLabel.AddThemeColorOverride("font_color", Hud.Muted);
        }

        bool hasWarn = !string.IsNullOrEmpty(warningText);
        _modelWarnLabel.Visible = hasWarn;
        if (hasWarn)
        {
            _modelWarnLabel.Text = warningText!;
            _modelWarnLabel.AddThemeColorOverride("font_color", warningSevere ? Hud.Bad : Hud.Mid);
        }

        System.Text.StringBuilder sig = new System.Text.StringBuilder(256);
        sig.Append(isAuto ? 'A' : 'M').Append('|').Append(selectedModel).Append('|').Append(activeModelFile).Append('|').Append(activeModelVersion).Append('|').Append(protocolTag ?? "").Append('|').Append(runChar).Append('|').Append(switching ? '1' : '0');
        for (int i = 0; i < models.Count; i++)
        {
            sig.Append('|').Append(models[i].Id).Append(':').Append(models[i].File).Append(':').Append(models[i].Character).Append(':').Append(models[i].Active ? '1' : '0').Append(models[i].Failed ? 'F' : 'O').Append(models[i].IsDread ? 'D' : 'S');
        }
        string sigStr = sig.ToString();
        if (sigStr == _modelUiSig)
        {
            return;
        }
        _modelUiSig = sigStr;

        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;
        int totalRows = 1 + models.Count;
        while (_modelBtns.Count < totalRows)
        {
            int idx = _modelBtns.Count;
            Button b = MakeButton(_modelListBox, "", 12, new Color(1f, 1f, 1f, 0.05f), new Color(accentDim, 0.40f), Hud.Cream);
            b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            b.Alignment = HorizontalAlignment.Left;
            b.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            b.Pressed += () =>
            {
                if (_suppressCallbacks || idx < 0 || idx >= _modelTargets.Count) return;
                string target = _modelTargets[idx];
                _cfg.SelectedModel = target;
                NotifyChanged(immediateSave: true);
                SelectModelRequested?.Invoke(target);
            };
            _modelBtns.Add(b);
        }
        _modelTargets.Clear();

        // Row 0: Auto mode
        Button autoBtn = _modelBtns[0];
        autoBtn.Visible = true;
        autoBtn.Disabled = switching;
        _modelTargets.Add("auto");
        autoBtn.Text = isAuto
            ? Labels.T("★ 自动按角色匹配  ● 当前启用", "★ Auto-Match by Character  ● Active", "★ 캐릭터별 자동 매칭  ● 사용 중")
            : Labels.T("☆ 切换回自动按角色匹配", "☆ Switch to Auto-Match by Character", "☆ 캐릭터별 자동 매칭으로 전환");
        autoBtn.TooltipText = autoBtn.Text;
        autoBtn.AddThemeColorOverride("font_color", isAuto ? Hud.Good : Hud.Cream);
        autoBtn.AddThemeStyleboxOverride("normal", isAuto ? _modelAutoActiveStyle : _modelIdleStyle);
        autoBtn.AddThemeStyleboxOverride("hover", _modelHoverStyle);
        autoBtn.AddThemeStyleboxOverride("pressed", _modelHoverStyle);

        // Rows 1..N: Individual .pt checkpoints (full untruncated filename + step)
        for (int i = 0; i < models.Count; i++)
        {
            ModelOption m = models[i];
            Button btn = _modelBtns[i + 1];
            btn.Visible = true;
            btn.Disabled = switching;
            _modelTargets.Add(m.Id);

            bool isPinnedHere = !isAuto && (string.Equals(selectedModel, m.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(selectedModel, m.File, StringComparison.OrdinalIgnoreCase));
            bool isMismatchActive = m.Active && !string.IsNullOrEmpty(runChar) && !string.IsNullOrEmpty(m.Character)
                && !string.Equals(runChar, m.Character, StringComparison.OrdinalIgnoreCase);

            string roleTag = string.IsNullOrEmpty(m.Character)
                ? Labels.T("[未识别]", "[?]", "[미확인]")
                : "[" + Labels.CharacterName(m.Character) + "]";
            string prefix = m.Active ? "▶ " : "   ";
            string suffix = m.Failed
                ? Labels.T("  [加载失败]", "  [Failed]", "  [로드 실패]")
                : isPinnedHere
                    ? Labels.T("  [已手动固定]", "  [Pinned]", "  [수동 고정됨]")
                    : m.Active
                        ? Labels.T("  [当前运行]", "  [Active]", "  [실행 중]")
                        : "";
            string displayName = string.Equals(m.Id, m.File, StringComparison.Ordinal) ? m.File : m.Id;
            if (m.Active && activeModelVersion > 0)
            {
                displayName = Labels.FormatModelVersion(displayName, activeModelVersion, protocolTag);
            }
            bool mentionsDread = displayName.Contains("dread", StringComparison.OrdinalIgnoreCase) || displayName.Contains("恐惧");
            string dreadTag = m.IsDread && !mentionsDread ? Labels.T(" [恐惧]", " [Dread]", " [공포]") : "";
            btn.Text = $"{prefix}{roleTag} {displayName}{dreadTag}{suffix}";
            btn.TooltipText = btn.Text;

            if (m.Failed)
            {
                btn.AddThemeColorOverride("font_color", Hud.Bad);
                btn.AddThemeStyleboxOverride("normal", _modelFailedStyle);
            }
            else if (isMismatchActive)
            {
                btn.AddThemeColorOverride("font_color", Hud.Bad);
                btn.AddThemeStyleboxOverride("normal", _modelMismatchActiveStyle);
            }
            else if (isPinnedHere)
            {
                btn.AddThemeColorOverride("font_color", accent);
                btn.AddThemeStyleboxOverride("normal", _modelManualActiveStyle);
            }
            else if (m.Active)
            {
                btn.AddThemeColorOverride("font_color", Hud.Good);
                btn.AddThemeStyleboxOverride("normal", _modelAutoActiveStyle);
            }
            else
            {
                btn.AddThemeColorOverride("font_color", Hud.Cream);
                btn.AddThemeStyleboxOverride("normal", _modelIdleStyle);
            }
            btn.AddThemeStyleboxOverride("hover", _modelHoverStyle);
            btn.AddThemeStyleboxOverride("pressed", _modelHoverStyle);
        }

        for (int i = totalRows; i < _modelBtns.Count; i++)
        {
            _modelBtns[i].Visible = false;
        }
        _modelEmptyLabel.Visible = models.Count == 0;
    }

    public void Hide() => Hide(fromEsc: false);

    private void Hide(bool fromEsc)
    {
        bool wasVisible = _layer.Visible;
        FlushSaveNow();
        _layer.Visible = false;
        _dragging = false;
        if (_panel.HasFocus())
        {
            _panel.ReleaseFocus();
        }
        UnbindEscPressed();
        if (fromEsc)
        {
            // Keep one-shot released handler and blocking screen bound until Esc key-up
            // so releasing Esc never opens STS2's Pause Menu. _layer is a CanvasLayer (not CanvasItem),
            // so NHotkeyManager.CanFire(_layer, _layer) still returns true while _layer.Visible == false.
            double now = _lastTickMs > 0 ? _lastTickMs : Time.GetTicksMsec();
            _escReleaseMinCleanupMs = now + 250;
            _escReleaseCleanupAtMs = now + 1500;
        }
        else
        {
            UnbindEscAll();
        }
        if (wasVisible)
        {
            Closed?.Invoke();
        }
    }

    private void BindEsc()
    {
        NHotkeyManager? hm = NHotkeyManager.Instance;
        if (hm == null)
        {
            return;
        }
        _escReleaseMinCleanupMs = 0;
        _escReleaseCleanupAtMs = 0;
        hm.RemoveBlockingScreen(_layer);
        hm.AddBlockingScreen(_layer);
        _escBlocking = true;
        if (_escPressedBound)
        {
            hm.RemoveHotkeyPressedBinding(MegaInput.pauseAndBack, _layer, _onEscPressed);
        }
        hm.PushHotkeyPressedBinding(MegaInput.pauseAndBack, _layer, _onEscPressed);
        _escPressedBound = true;
        if (_escReleasedBound)
        {
            hm.RemoveHotkeyReleasedBinding(MegaInput.pauseAndBack, _layer, _onEscReleased);
        }
        hm.PushHotkeyReleasedBinding(MegaInput.pauseAndBack, _layer, _onEscReleased);
        _escReleasedBound = true;
    }

    private void UnbindEscPressed()
    {
        if (!_escPressedBound)
        {
            return;
        }
        _escPressedBound = false;
        NHotkeyManager.Instance?.RemoveHotkeyPressedBinding(MegaInput.pauseAndBack, _layer, _onEscPressed);
    }

    private void UnbindEscAll()
    {
        _escReleaseMinCleanupMs = 0;
        _escReleaseCleanupAtMs = 0;
        UnbindEscPressed();
        if (_escReleasedBound)
        {
            _escReleasedBound = false;
            NHotkeyManager.Instance?.RemoveHotkeyReleasedBinding(MegaInput.pauseAndBack, _layer, _onEscReleased);
        }
        if (_escBlocking)
        {
            _escBlocking = false;
            NHotkeyManager.Instance?.RemoveBlockingScreen(_layer);
        }
    }

    public void RefreshFromConfig()
    {
        _suppressCallbacks = true;
        try
        {
            foreach (Action refresh in _refreshers)
            {
                refresh();
            }
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void Tick(double nowMs)
    {
        _lastTickMs = nowMs;
        if ((_escReleasedBound || _escBlocking) && !Visible && _escReleaseCleanupAtMs > 0
            && (nowMs >= _escReleaseCleanupAtMs || (nowMs >= _escReleaseMinCleanupMs && !Input.IsKeyPressed(Key.Escape))))
        {
            UnbindEscAll();
        }
        if (_saveDirty && nowMs >= _saveDueMs)
        {
            FlushSaveNow();
        }
        if (_savedToastUntilMs > 0 && nowMs >= _savedToastUntilMs)
        {
            _savedToastUntilMs = 0;
            _statusLabel.Text = DefaultStatusText();
            _statusLabel.AddThemeColorOverride("font_color", Hud.Muted);
        }
    }

    private void FitToViewport()
    {
        Vector2 vp = _panel.GetViewportRect().Size;
        if (vp.X <= 0 || vp.Y <= 0)
        {
            vp = new Vector2(1920, 1080);
        }
        float panelW = Math.Clamp(660f * _scale, 420f, Math.Max(420f, vp.X - 28f));
        float scrollH = Math.Clamp(vp.Y * 0.80f - 175f * _scale, 220f, 660f * _scale);
        _panel.CustomMinimumSize = new Vector2(panelW, 0);
        _scroll.CustomMinimumSize = new Vector2(panelW - 32f * _scale, scrollH);
        _panel.ResetSize();

        Vector2 size = _panel.Size;
        if (size.X < panelW) size.X = panelW;
        if (!_positionedOnce)
        {
            _positionedOnce = true;
            _panel.Position = new Vector2(
                Math.Max(14f, (vp.X - size.X) * 0.5f),
                Math.Max(14f, (vp.Y - size.Y) * 0.5f));
        }
        else
        {
            Vector2 p = _panel.Position;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 60));
            _panel.Position = p;
        }
    }

    private void AddChoicePill(Control parent, string label, Func<bool> isSelected, Action onSelect)
    {
        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;
        Button b = MakeButton(parent, label, 12, new Color(1f, 1f, 1f, 0.05f), new Color(accentDim, 0.45f), Hud.Cream);

        StyleBoxFlat onNormal = MakeStyle(new Color(accent, 0.22f), new Color(accent, 0.90f), 6, 8, 3);
        StyleBoxFlat onHover = MakeStyle(new Color(accent, 0.30f), accent, 6, 8, 3);
        StyleBoxFlat offNormal = MakeStyle(new Color(1f, 1f, 1f, 0.05f), new Color(accentDim, 0.45f), 6, 8, 3);
        StyleBoxFlat offHover = MakeStyle(new Color(1f, 1f, 1f, 0.12f), new Color(accent, 0.70f), 6, 8, 3);

        void Sync()
        {
            bool sel = isSelected();
            b.AddThemeColorOverride("font_color", sel ? accent : Hud.Muted);
            b.AddThemeColorOverride("font_hover_color", Hud.Cream);
            b.AddThemeStyleboxOverride("normal", sel ? onNormal : offNormal);
            b.AddThemeStyleboxOverride("hover", sel ? onHover : offHover);
            b.AddThemeStyleboxOverride("pressed", sel ? onHover : offHover);
        }

        b.Pressed += () =>
        {
            if (_suppressCallbacks) return;
            onSelect();
            RefreshFromConfig();
        };
        _refreshers.Add(Sync);
    }

    private void AddScaleRow(Control parent, string label)
    {
        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", (int)(6 * _scale));
        parent.AddChild(row);

        Label name = MakeLabel(row, label, 13, Hud.Cream);
        name.CustomMinimumSize = new Vector2(140 * _scale, 0);

        Button minus = MakeButton(row, "−", 13, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), Hud.Cream);
        minus.CustomMinimumSize = new Vector2(26 * _scale, 24 * _scale);

        HSlider slider = new HSlider
        {
            MinValue = 65,
            MaxValue = 180,
            Step = 5,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        StyleBoxFlat track = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.14f) };
        track.SetCornerRadiusAll(Math.Max(2, (int)(3 * _scale)));
        track.ContentMarginTop = 3 * _scale;
        track.ContentMarginBottom = 3 * _scale;
        StyleBoxFlat fill = new StyleBoxFlat { BgColor = new Color(accent, 0.85f) };
        fill.SetCornerRadiusAll(Math.Max(2, (int)(3 * _scale)));
        fill.ContentMarginTop = 3 * _scale;
        fill.ContentMarginBottom = 3 * _scale;
        slider.AddThemeStyleboxOverride("slider", track);
        slider.AddThemeStyleboxOverride("grabber_area", fill);
        slider.AddThemeStyleboxOverride("grabber_area_highlight", fill);
        row.AddChild(slider);

        Button plus = MakeButton(row, "+", 13, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), Hud.Cream);
        plus.CustomMinimumSize = new Vector2(26 * _scale, 24 * _scale);

        Label valLbl = MakeLabel(row, "", 13, accent);
        valLbl.CustomMinimumSize = new Vector2(66 * _scale, 0);
        valLbl.HorizontalAlignment = HorizontalAlignment.Right;

        void UpdateVisual(float s)
        {
            int pct = (int)Math.Round(Math.Clamp(s, 0.65f, 1.80f) * 100f);
            slider.Value = pct;
            valLbl.Text = $"{pct}%";
        }

        void CommitScale(int pct)
        {
            float clamped = Math.Clamp(pct / 100f, 0.65f, 1.80f);
            if (Math.Abs(_cfg.HudScale - clamped) < 0.005f)
            {
                return;
            }
            _cfg.HudScale = clamped;
            NotifyChanged(immediateSave: true);
            UiRebuildRequested?.Invoke();
        }

        slider.ValueChanged += (double raw) =>
        {
            if (_suppressCallbacks) return;
            valLbl.Text = $"{(int)Math.Round(raw)}%";
        };
        slider.DragEnded += (bool changed) =>
        {
            if (changed)
            {
                CommitScale((int)Math.Round(slider.Value));
            }
        };
        minus.Pressed += () => CommitScale((int)Math.Round(_cfg.HudScale * 100f) - 5);
        plus.Pressed += () => CommitScale((int)Math.Round(_cfg.HudScale * 100f) + 5);

        _refreshers.Add(() => UpdateVisual(_cfg.HudScale));
    }

    private void AddPresetButton(
        Control parent,
        string label,
        int combat,
        int endTurn,
        int cardSel,
        int map,
        int macro,
        int shopOpen,
        int autoProc,
        int gameOver,
        int menuStart)
    {
        Color accent = Hud.ThemeAccent;
        Button b = MakeButton(parent, label, 12, new Color(accent, 0.10f), new Color(accent, 0.45f), Hud.Cream);
        b.Pressed += () =>
        {
            _cfg.AutoplayDelayCombatCardMs = combat;
            _cfg.AutoplayDelayCombatEndTurnMs = endTurn;
            _cfg.AutoplayDelayCardSelectMs = cardSel;
            _cfg.AutoplayDelayMapMs = map;
            _cfg.AutoplayDelayMacroMs = macro;
            _cfg.AutoplayDelayShopOpenMs = shopOpen;
            _cfg.AutoplayDelayAutoProceedMs = autoProc;
            _cfg.AutoplayDelayGameOverMs = gameOver;
            _cfg.AutoplayDelayMenuStartMs = menuStart;
            _cfg.ClampTimings();
            RefreshFromConfig();
            NotifyChanged(immediateSave: true);
        };
    }

    private void AddTogglePill(Control parent, string label, Func<bool> getter, Action<bool> setter, bool expand = true)
    {
        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;
        Button b = MakeButton(parent, label, 12, new Color(1f, 1f, 1f, 0.06f), new Color(accent, 0.35f), Hud.Cream);
        if (expand)
        {
            b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        }

        StyleBoxFlat onNormal = MakeStyle(new Color(Hud.Good, 0.20f), new Color(Hud.Good, 0.80f), 6, 8, 4);
        StyleBoxFlat onHover = MakeStyle(new Color(Hud.Good, 0.30f), Hud.Good, 6, 8, 4);
        StyleBoxFlat offNormal = MakeStyle(new Color(1f, 1f, 1f, 0.05f), new Color(accentDim, 0.45f), 6, 8, 4);
        StyleBoxFlat offHover = MakeStyle(new Color(1f, 1f, 1f, 0.12f), new Color(accent, 0.70f), 6, 8, 4);

        void Sync()
        {
            bool on = getter();
            string state = on ? Labels.T("● 开", "● ON", "● 켜짐") : Labels.T("○ 关", "○ OFF", "○ 꺼짐");
            b.Text = $"{label}  {state}";
            b.AddThemeColorOverride("font_color", on ? Hud.Good : Hud.Muted);
            b.AddThemeColorOverride("font_hover_color", on ? Hud.Good : Hud.Cream);
            b.AddThemeStyleboxOverride("normal", on ? onNormal : offNormal);
            b.AddThemeStyleboxOverride("hover", on ? onHover : offHover);
            b.AddThemeStyleboxOverride("pressed", on ? onHover : offHover);
        }

        b.Pressed += () =>
        {
            if (_suppressCallbacks) return;
            setter(!getter());
            Sync();
        };
        _refreshers.Add(Sync);
    }

    private void AddCycleSelector(
        Control parent,
        string label,
        int count,
        Func<int> getIndex,
        Action<int> setIndex,
        Func<int, string> formatIndex,
        bool compact = false)
    {
        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;
        HBoxContainer wrap = new HBoxContainer
        {
            SizeFlagsHorizontal = compact ? Control.SizeFlags.ShrinkBegin : Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        wrap.AddThemeConstantOverride("separation", (int)(4 * _scale));
        parent.AddChild(wrap);

        Label title = MakeLabel(wrap, label, 12, Hud.Muted);
        if (!compact)
        {
            title.CustomMinimumSize = new Vector2(68 * _scale, 0);
        }

        Button prev = MakeButton(wrap, "◀", 11, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), Hud.Cream);
        prev.CustomMinimumSize = new Vector2(24 * _scale, 24 * _scale);

        Button valBtn = MakeButton(wrap, "", 12, new Color(accent, 0.12f), new Color(accent, 0.50f), accent);
        valBtn.CustomMinimumSize = new Vector2(compact ? 74 * _scale : 0, 0);
        if (!compact)
        {
            valBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        }

        Button next = MakeButton(wrap, "▶", 11, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), Hud.Cream);
        next.CustomMinimumSize = new Vector2(24 * _scale, 24 * _scale);

        void Sync()
        {
            int idx = ((getIndex() % count) + count) % count;
            valBtn.Text = formatIndex(idx);
            valBtn.AddThemeColorOverride("font_color", idx == 0 ? Hud.Good : accent);
        }

        void Step(int delta)
        {
            if (_suppressCallbacks) return;
            int idx = (((getIndex() + delta) % count) + count) % count;
            setIndex(idx);
            Sync();
        }

        prev.Pressed += () => Step(-1);
        next.Pressed += () => Step(1);
        valBtn.Pressed += () => Step(1);
        _refreshers.Add(Sync);
    }

    private void AddTimerRow(
        Control parent,
        string label,
        int minMs,
        int sliderMaxMs,
        int hardMaxMs,
        int stepMs,
        Func<int> getter,
        Action<int> setter,
        string? zeroLabel = null)
    {
        Color accent = Hud.ThemeAccent;
        Color accentDim = Hud.ThemeAccentDim;
        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", (int)(6 * _scale));
        parent.AddChild(row);

        Label name = MakeLabel(row, label, 13, Hud.Cream);
        name.CustomMinimumSize = new Vector2(185 * _scale, 0);
        name.ClipText = true;
        name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        name.TooltipText = label;

        Button minus = MakeButton(row, "−", 13, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), Hud.Cream);
        minus.CustomMinimumSize = new Vector2(26 * _scale, 24 * _scale);

        HSlider slider = new HSlider
        {
            MinValue = minMs,
            MaxValue = sliderMaxMs,
            Step = stepMs,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        StyleBoxFlat track = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.14f) };
        track.SetCornerRadiusAll(Math.Max(2, (int)(3 * _scale)));
        track.ContentMarginTop = 3 * _scale;
        track.ContentMarginBottom = 3 * _scale;
        StyleBoxFlat fill = new StyleBoxFlat { BgColor = new Color(accent, 0.85f) };
        fill.SetCornerRadiusAll(Math.Max(2, (int)(3 * _scale)));
        fill.ContentMarginTop = 3 * _scale;
        fill.ContentMarginBottom = 3 * _scale;
        slider.AddThemeStyleboxOverride("slider", track);
        slider.AddThemeStyleboxOverride("grabber_area", fill);
        slider.AddThemeStyleboxOverride("grabber_area_highlight", fill);
        row.AddChild(slider);

        Button plus = MakeButton(row, "+", 13, new Color(1f, 1f, 1f, 0.06f), new Color(accentDim, 0.55f), Hud.Cream);
        plus.CustomMinimumSize = new Vector2(26 * _scale, 24 * _scale);

        Label valLbl = MakeLabel(row, "", 13, accent);
        valLbl.CustomMinimumSize = new Vector2(102 * _scale, 0);
        valLbl.HorizontalAlignment = HorizontalAlignment.Right;

        void UpdateVisual(int v)
        {
            if (v > slider.MaxValue)
            {
                slider.MaxValue = Math.Min(hardMaxMs, v);
            }
            slider.Value = v;
            valLbl.Text = FormatMs(v, zeroLabel);
            valLbl.AddThemeColorOverride("font_color", v == 0 && zeroLabel != null ? Hud.Muted : accent);
        }

        void Apply(int next, bool immediateSave)
        {
            int clamped = Math.Clamp(next, minMs, hardMaxMs);
            setter(clamped);
            _suppressCallbacks = true;
            try
            {
                UpdateVisual(clamped);
            }
            finally
            {
                _suppressCallbacks = false;
            }
            NotifyChanged(immediateSave);
        }

        slider.ValueChanged += (double raw) =>
        {
            if (_suppressCallbacks) return;
            Apply((int)Math.Round(raw), immediateSave: false);
        };
        slider.DragEnded += (bool changed) =>
        {
            if (changed)
            {
                FlushSaveNow();
            }
        };
        minus.Pressed += () => Apply(getter() - stepMs, immediateSave: true);
        plus.Pressed += () => Apply(getter() + stepMs, immediateSave: true);

        _refreshers.Add(() =>
        {
            int v = Math.Clamp(getter(), minMs, hardMaxMs);
            slider.MaxValue = Math.Max(sliderMaxMs, v);
            UpdateVisual(v);
        });
    }

    private static string FormatMs(int ms, string? zeroLabel)
    {
        if (ms == 0 && zeroLabel != null)
        {
            return zeroLabel;
        }
        if (ms >= 1000)
        {
            double sec = ms / 1000.0;
            return $"{ms} ms ({sec:0.##}s)";
        }
        return $"{ms} ms";
    }

    private void ResetDefaults()
    {
        float oldScale = _cfg.HudScale;
        string oldLang = Config.NormalizeLanguage(_cfg.Language);
        _cfg.ResetSettingsToDefaults();
        RefreshFromConfig();
        NotifyChanged(immediateSave: true);
        SelectModelRequested?.Invoke(_cfg.SelectedModel);
        bool needRebuild = Math.Abs(oldScale - _cfg.HudScale) >= 0.005f
            || !string.Equals(oldLang, Config.NormalizeLanguage(_cfg.Language), StringComparison.OrdinalIgnoreCase);
        if (needRebuild)
        {
            UiRebuildRequested?.Invoke();
            return;
        }
        ShowToast(
            Labels.T("✓ 已恢复默认设置并保存（自定义模板已保留）", "✓ Defaults restored & saved (custom presets kept)", "✓ 기본값 복원·저장됨 (사용자 템플릿 유지)"),
            Hud.Good,
            2400);
    }

    private void NotifyChanged(bool immediateSave)
    {
        Changed?.Invoke();
        if (immediateSave)
        {
            _saveDirty = true;
            FlushSaveNow();
        }
        else
        {
            _saveDirty = true;
            _saveDueMs = _lastTickMs + 250;
        }
    }

    private void FlushSaveNow()
    {
        if (!_saveDirty)
        {
            return;
        }
        _saveDirty = false;
        try
        {
            _cfg.ClampTimings();
            _cfg.Save(_configPath);
            ShowToast(Labels.T("✓ 设置已实时生效并保存", "✓ Settings applied & saved", "✓ 설정이 적용·저장됨"), Hud.Good, 2000);
        }
        catch (Exception e)
        {
            Log.Warn("settings save failed: " + e.Message);
            _statusLabel.Text = Labels.T("保存失败: ", "Save failed: ", "저장 실패: ") + e.Message;
            _statusLabel.AddThemeColorOverride("font_color", Hud.Bad);
        }
    }

    private void AddSectionHeader(Control parent, string text)
    {
        Color accent = Hud.ThemeAccent;
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(8 * _scale));
        parent.AddChild(h);
        Label l = MakeLabel(h, "▸ " + text, 13, accent, bold: true);
        l.CustomMinimumSize = new Vector2(0, 22 * _scale);
        HSeparator sep = new HSeparator
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        sep.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = new Color(accent, 0.25f), Thickness = Math.Max(1, (int)_scale) });
        h.AddChild(sep);
    }

    private void AddSeparator(Control parent)
    {
        HSeparator sep = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        sep.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = new Color(Hud.ThemeAccent, 0.35f), Thickness = Math.Max(1, (int)_scale) });
        parent.AddChild(sep);
    }

    private Label MakeLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        Font? font = bold ? Hud.BoldFont ?? Hud.BodyFont : Hud.BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(size * _scale)));
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        l.AddThemeConstantOverride("outline_size", Math.Max(1, (int)(2 * _scale)));
        parent.AddChild(l);
        return l;
    }

    private StyleBoxFlat MakeStyle(Color bg, Color border, int radius, float padH, float padV)
    {
        StyleBoxFlat sb = new StyleBoxFlat { BgColor = bg, BorderColor = border };
        sb.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
        sb.SetCornerRadiusAll(Math.Max(2, (int)(radius * _scale)));
        sb.ContentMarginLeft = padH * _scale;
        sb.ContentMarginRight = padH * _scale;
        sb.ContentMarginTop = padV * _scale;
        sb.ContentMarginBottom = padV * _scale;
        return sb;
    }

    private Button MakeButton(Control parent, string text, int size, Color bg, Color border, Color textColor)
    {
        Button b = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        if (Hud.BodyFont != null)
        {
            b.AddThemeFontOverride("font", Hud.BodyFont);
        }
        b.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(size * _scale)));
        b.AddThemeColorOverride("font_color", textColor);
        b.AddThemeColorOverride("font_hover_color", Hud.Cream);
        b.AddThemeColorOverride("font_pressed_color", Hud.ThemeAccent);
        b.AddThemeStyleboxOverride("normal", MakeStyle(bg, border, 5, 7, 3));
        b.AddThemeStyleboxOverride("hover", MakeStyle(new Color(border, 0.28f), new Color(border, 0.95f), 5, 7, 3));
        b.AddThemeStyleboxOverride("pressed", MakeStyle(new Color(border, 0.40f), border, 5, 7, 3));
        parent.AddChild(b);
        return b;
    }

    private void OnGuiInput(InputEvent e)
    {
        if (e is InputEventKey key && key.Keycode == Key.Escape)
        {
            if (Visible && key.Pressed && !key.Echo)
            {
                Hide(fromEsc: true);
            }
            _panel.AcceptEvent();
            _panel.GetViewport()?.SetInputAsHandled();
            return;
        }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _dragging = true;
                _dragOffset = mb.GlobalPosition - _panel.Position;
            }
            else if (_dragging)
            {
                _dragging = false;
            }
            _panel.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _dragging)
        {
            Vector2 vp = _panel.GetViewportRect().Size;
            Vector2 p = mm.GlobalPosition - _dragOffset;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - _panel.Size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 60));
            _panel.Position = p;
            _panel.AcceptEvent();
        }
    }
}
