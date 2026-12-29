using System.Diagnostics;
using System.Drawing.Imaging;
using System.Security.Principal;

namespace PT_Macro;

public sealed class MainForm : Form
{
    private const int HOTKEY_ID_TOGGLE = 9001;
    private const int HOTKEY_ID_STOP = 9002;
    private const int HOTKEY_ID_TEST = 9003;

    private readonly MacroSettings _settings;
    private readonly OcrScanner _ocrScanner;
    private readonly SemaphoreSlim _mouseLock = new(1, 1);
    private readonly System.Windows.Forms.Timer _hotkeyTimer;

    private CancellationTokenSource? _macroCts;
    private bool _isRunning;
    private bool _isTestingOcr;
    private bool _suppressListCheckEvent;
    private volatile bool _pauseHoldKey;
    private volatile bool _isSynthesizingSkillKey;
    private IntPtr _ownHandle;
    private long _lastHotkeyActionTick;

    private bool _prevToggleDown;
    private bool _prevStopDown;
    private bool _prevTestDown;

    // Top bar controls
    private Label _lblStatus = null!;
    private Button _btnStart = null!;
    private Button _btnStop = null!;
    private Button _btnTestOcr = null!;
    private Button _btnAdmin = null!;
    private CheckBox _chkTopMost = null!;

    // Section 1: Key Hold
    private CheckBox _chkEnableKeyHold = null!;
    private ComboBox _cmbHoldKey = null!;
    private ComboBox _cmbHoldMode = null!;
    private NumericUpDown _numHoldRefreshMs = null!;

    // Section 2: Random Right Click
    private CheckBox _chkEnableRightClick = null!;
    private NumericUpDown _numRightMinSec = null!;
    private NumericUpDown _numRightMaxSec = null!;
    private NumericUpDown _numClickHoldMs = null!;
    private Label _lblNextRightClick = null!;

    // Section 3: Periodic Buff Skill & Main Attack Key Restore
    private CheckBox _chkEnableAutoBuff = null!;
    private ComboBox _cmbMainAttackKey = null!;
    private NumericUpDown _numBuffCastDelaySec = null!;
    private CheckBox _chkCastBuffsOnStart = null!;
    private Label _lblBuffStatus = null!;
    private readonly CheckBox[] _chkBuffSlots = new CheckBox[4];
    private readonly ComboBox[] _cmbBuffKeys = new ComboBox[4];
    private readonly NumericUpDown[] _numBuffIntervals = new NumericUpDown[4];

    // Section 4: Image Capture & OCR Pickup + Return to Origin
    private CheckBox _chkEnableOcr = null!;
    private ComboBox _cmbStrategy = null!;
    private NumericUpDown _numThreshold = null!;
    private ListView _lvTemplates = null!;
    private PictureBox _picPreview = null!;
    private Label _lblPreviewTitle = null!;
    private CheckBox _chkBgRemovedPreview = null!;
    private Button _btnAddSnipTemplate = null!;
    private Button _btnAddFileTemplate = null!;
    private Button _btnDeleteTemplate = null!;
    private Button _btnRestoreSix = null!;

    private ComboBox _cmbGoldClickTarget = null!;
    private NumericUpDown _numOcrIntervalMs = null!;
    private NumericUpDown _numLeftCooldownMs = null!;
    private CheckBox _chkPreClickVerify = null!;
    private CheckBox _chkReturnCursor = null!;

    private CheckBox _chkReturnToOrigin = null!;
    private NumericUpDown _numReturnMinDistPx = null!;
    private NumericUpDown _numReturnRatioPct = null!;
    private NumericUpDown _numReturnExtraWaitSec = null!;

    private TextBox _txtKeywords = null!;
    private CheckBox _chkAllowPartial = null!;
    private CheckBox _chkAutoTrackGame = null!;
    private Button _btnAutoFindGame = null!;
    private Button _btnSelectRegion = null!;
    private Button _btnResetFullScreen = null!;
    private Label _lblRegionInfo = null!;

    // Section 4: Hotkeys & Logs
    private ComboBox _cmbToggleHotkey = null!;
    private ComboBox _cmbStopHotkey = null!;
    private ComboBox _cmbTestHotkey = null!;
    private Button _btnSaveSettings = null!;
    private Button _btnClearLog = null!;
    private TextBox _txtLog = null!;

    private static readonly string[] SupportedHoldKeys =
    {
        "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M",
        "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
        "D0", "D1", "D2", "D3", "D4", "D5", "D6", "D7", "D8", "D9",
        "Space", "LShiftKey", "LControlKey", "Tab",
        "F1", "F2", "F3", "F4", "F5", "F6"
    };

    private static readonly string[] SupportedSkillKeys =
    {
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "D1", "D2", "D3", "D4", "D5", "D6", "D7", "D8", "D9", "D0"
    };

    private static readonly string[] SupportedFunctionHotkeys =
    {
        "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12", "End", "Home", "Insert", "Pause", "PageUp", "PageDown"
    };

    public MainForm()
    {
        _settings = MacroSettings.Load();
        _ocrScanner = new OcrScanner();
        _ocrScanner.ReloadTemplates(_settings);

        InitializeResponsiveLayout();
        ValidateCrossPcRegionOnStartup();
        LoadSettingsToControls();
        UpdateAdminButtonState();

        HandleCreated += (_, _) =>
        {
            _ownHandle = Handle;
            RefreshRegisteredHotkeys();
        };

        _hotkeyTimer = new System.Windows.Forms.Timer { Interval = 35 };
        _hotkeyTimer.Tick += OnHotkeyTimerTick;
        _hotkeyTimer.Start();

        Rectangle vs = SystemInformation.VirtualScreen;
        double dpiPercent = Math.Round(DeviceDpi / 96.0 * 100.0);
        AppendLog($"프로그램 준비 완료 | 현재 해상도: {vs.Width}x{vs.Height} | 배율: {dpiPercent}% (모든 PC·해상도 자동 호환)");
        AppendLog($"엔진: {_ocrScanner.ActiveLanguage}");
        AppendLog($"단축키 -> 시작/정지: [{_settings.ToggleHotkey}] | 긴급 정지: [{_settings.EmergencyStopHotkey}] | 화면 테스트: [{_settings.TestOcrHotkey}]");
        if (!IsRunningAsAdministrator())
        {
            AppendLog("⚠️ 현재 일반 권한입니다. 게임 내 단축키 및 클릭 동작을 위해 우측 상단 [🛡️ 관리자 권한 재실행]을 눌러주세요.");
        }
    }

    private void InitializeResponsiveLayout()
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Rectangle wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1020);
        double dpiScale = Math.Max(1.0, DeviceDpi / 96.0);
        int maxLogicalW = Math.Max(640, (int)Math.Floor((wa.Width - 16) / dpiScale));
        int maxLogicalH = Math.Max(520, (int)Math.Floor((wa.Height - 16) / dpiScale));
        int initW = Math.Clamp(900, Math.Min(640, maxLogicalW), maxLogicalW);
        int initH = Math.Clamp(780, Math.Min(520, maxLogicalH), maxLogicalH);

        Text = "PT 자동 플레이 매크로 (호버 후 좌클릭 직전 2차 재검증 · 모든 PC·해상도 자동 호환)";
        Font = new Font("맑은 고딕", 9.0f, FontStyle.Regular);
        Size = new Size(initW, initH);
        MinimumSize = new Size(Math.Min(660, maxLogicalW), Math.Min(520, maxLogicalH));
        AutoScroll = true;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(243, 245, 249);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 7,
            Padding = new Padding(10, 8, 10, 8)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Row 0: Top Banner
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Row 1: Key Hold
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Row 2: Right Click
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Row 3: Periodic Buff Skills
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Row 4: Image & OCR + Return to Origin
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Row 5: Hotkeys
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // Row 6: Log Box

        // --- Row 0: Compact Responsive Top Control Banner ---
        var topCard = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.White,
            Padding = new Padding(12, 6, 12, 6),
            Margin = new Padding(0, 0, 0, 4)
        };
        topCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        topCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var statusStack = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 12, 0)
        };

        _lblStatus = new Label
        {
            Text = "⏹ 대기 중",
            Font = new Font("맑은 고딕", 12.0f, FontStyle.Bold),
            ForeColor = Color.FromArgb(90, 98, 110),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 2)
        };

        _chkTopMost = new CheckBox
        {
            Text = "창 항상 위 고정",
            AutoSize = true,
            Margin = new Padding(2, 0, 0, 0)
        };
        _chkTopMost.CheckedChanged += (_, _) => TopMost = _chkTopMost.Checked;
        statusStack.Controls.AddRange(new Control[] { _lblStatus, _chkTopMost });

        var topButtonsFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0)
        };

        _btnStart = MakeButton("▶ 매크로 시작 (F8)", Color.FromArgb(22, 163, 74), Color.White, bold: true);
        _btnStart.Click += (_, _) => StartMacro();

        _btnStop = MakeButton("⏹ 정지 (F9)", Color.FromArgb(220, 38, 38), Color.White, bold: true);
        _btnStop.Enabled = false;
        _btnStop.Click += (_, _) => StopMacro("정지 버튼 클릭");

        _btnTestOcr = MakeButton("🔍 화면 테스트 (F7)", Color.FromArgb(37, 99, 235), Color.White, bold: true);
        _btnTestOcr.Click += async (_, _) => await RunOcrDiagnosticTestAsync();

        _btnAdmin = MakeButton("🛡️ 관리자 권한 재실행", Color.FromArgb(245, 158, 11), Color.White, bold: true);
        _btnAdmin.Margin = new Padding(0, 2, 0, 2);
        _btnAdmin.Click += (_, _) => RestartAsAdministrator();

        topButtonsFlow.Controls.AddRange(new Control[] { _btnStart, _btnStop, _btnTestOcr, _btnAdmin });

        topCard.Controls.Add(statusStack, 0, 0);
        topCard.Controls.Add(topButtonsFlow, 1, 0);
        root.Controls.Add(topCard, 0, 0);

        // --- Row 1: Section 1 (Key Hold) ---
        var grpKey = MakeResponsiveGroup("1. 키보드 항상 누르기 설정 (기본: A키 유지 - 바닥 아이템 이름 표시)");
        var keyFlow = MakeWrapRow();

        _chkEnableKeyHold = new CheckBox
        {
            Text = "활성화",
            AutoSize = true,
            Checked = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 14, 4)
        };

        _cmbHoldKey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 84 };
        _cmbHoldKey.Items.AddRange(SupportedHoldKeys);

        _cmbHoldMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250 };
        _cmbHoldMode.Items.AddRange(new object[]
        {
            "누름 유지 (주기적 KeyDown - 권장)",
            "단일 KeyDown 유지",
            "빠른 연타 (KeyDown + KeyUp)"
        });

        _numHoldRefreshMs = new NumericUpDown
        {
            Minimum = 20, Maximum = 2000, Increment = 25, Value = 25, Width = 74
        };

        keyFlow.Controls.Add(_chkEnableKeyHold);
        keyFlow.Controls.Add(MakeField("대상 키:", _cmbHoldKey));
        keyFlow.Controls.Add(MakeField("유지 방식:", _cmbHoldMode));
        keyFlow.Controls.Add(MakeField("주기(ms):", _numHoldRefreshMs));
        grpKey.Controls.Add(keyFlow);
        root.Controls.Add(grpKey, 0, 1);

        // --- Row 2: Section 2 (Random Right Click) ---
        var grpRight = MakeResponsiveGroup("2. 랜덤 마우스 우클릭 설정 (기본: 3~10초 사이 랜덤 1회 클릭)");
        var rightFlow = MakeWrapRow();

        _chkEnableRightClick = new CheckBox
        {
            Text = "활성화",
            AutoSize = true,
            Checked = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 14, 4)
        };

        _numRightMinSec = new NumericUpDown
        {
            Minimum = 0.2M, Maximum = 300M, DecimalPlaces = 1, Increment = 0.5M, Value = 3.0M, Width = 70
        };
        _numRightMaxSec = new NumericUpDown
        {
            Minimum = 0.5M, Maximum = 600M, DecimalPlaces = 1, Increment = 0.5M, Value = 10.0M, Width = 70
        };
        _numClickHoldMs = new NumericUpDown
        {
            Minimum = 15, Maximum = 300, Increment = 10, Value = 50, Width = 68
        };
        _lblNextRightClick = new Label
        {
            Text = "다음 우클릭: 대기 중",
            AutoSize = true,
            ForeColor = Color.FromArgb(37, 99, 235),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(6, 6, 4, 4)
        };

        rightFlow.Controls.Add(_chkEnableRightClick);
        rightFlow.Controls.Add(MakeField("최소(초):", _numRightMinSec));
        rightFlow.Controls.Add(MakeField("~ 최대(초):", _numRightMaxSec));
        rightFlow.Controls.Add(MakeField("클릭 유지(ms):", _numClickHoldMs));
        rightFlow.Controls.Add(_lblNextRightClick);
        grpRight.Controls.Add(rightFlow);
        root.Controls.Add(grpRight, 0, 2);

        // --- Row 3: Section 3 (Periodic Buff Skill Cast & Main Attack Key Restore) ---
        var grpBuff = MakeResponsiveGroup("3. 주기적 버프 스킬 사용 후 원래 공격 단축키 복귀 설정 (버프키 → 시전 대기 → 우클릭 → 공격키 복귀)");
        var buffLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2
        };
        buffLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        buffLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        buffLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var buffHeaderFlow = MakeWrapRow();
        _chkEnableAutoBuff = new CheckBox
        {
            Text = "활성화",
            AutoSize = true,
            Checked = false,
            Font = new Font("맑은 고딕", 9.0f, FontStyle.Bold),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 14, 4)
        };
        _cmbMainAttackKey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 76 };
        _cmbMainAttackKey.Items.AddRange(SupportedSkillKeys);

        _numBuffCastDelaySec = new NumericUpDown
        {
            Minimum = 0.3M, Maximum = 10.0M, DecimalPlaces = 1, Increment = 0.1M, Value = 1.3M, Width = 64
        };

        _chkCastBuffsOnStart = new CheckBox
        {
            Text = "시작 시 즉시 버프 시전",
            AutoSize = true,
            Checked = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(2, 4, 12, 4)
        };

        _lblBuffStatus = new Label
        {
            Text = "다음 버프: 대기 중",
            AutoSize = true,
            ForeColor = Color.FromArgb(124, 58, 237),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(4, 6, 4, 4)
        };

        buffHeaderFlow.Controls.Add(_chkEnableAutoBuff);
        buffHeaderFlow.Controls.Add(MakeField("원래 공격 단축키:", _cmbMainAttackKey));
        buffHeaderFlow.Controls.Add(MakeField("버프키 후 시전 대기(초):", _numBuffCastDelaySec));
        buffHeaderFlow.Controls.Add(_chkCastBuffsOnStart);
        buffHeaderFlow.Controls.Add(_lblBuffStatus);
        buffLayout.Controls.Add(buffHeaderFlow, 0, 0);

        var buffSlotsFlow = MakeWrapRow();
        string[] defaultSlotKeys = { "F2", "F3", "F4", "F5" };
        decimal[] defaultSlotSecs = { 180M, 180M, 300M, 300M };
        for (int i = 0; i < 4; i++)
        {
            var slotPanel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding(4, 2, 6, 2),
                Margin = new Padding(0, 2, 10, 2)
            };

            _chkBuffSlots[i] = new CheckBox
            {
                Text = $"버프{i + 1}:",
                AutoSize = true,
                Checked = i == 0,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 2, 2, 2)
            };

            _cmbBuffKeys[i] = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 64, Anchor = AnchorStyles.Left };
            _cmbBuffKeys[i].Items.AddRange(SupportedSkillKeys);
            SelectComboItem(_cmbBuffKeys[i], defaultSlotKeys[i], defaultSlotKeys[i]);

            _numBuffIntervals[i] = new NumericUpDown
            {
                Minimum = 5M, Maximum = 3600M, DecimalPlaces = 0, Increment = 10M, Value = defaultSlotSecs[i], Width = 62,
                Anchor = AnchorStyles.Left, Margin = new Padding(4, 0, 2, 0)
            };

            var lblSec = new Label { Text = "초", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 2, 0, 2) };
            slotPanel.Controls.AddRange(new Control[] { _chkBuffSlots[i], _cmbBuffKeys[i], _numBuffIntervals[i], lblSec });
            buffSlotsFlow.Controls.Add(slotPanel);
        }
        buffLayout.Controls.Add(buffSlotsFlow, 0, 1);
        grpBuff.Controls.Add(buffLayout);
        root.Controls.Add(grpBuff, 0, 3);

        // --- Row 4: Section 4 (Image Capture & OCR Pickup + Return to Origin) ---
        var grpOcr = MakeResponsiveGroup("4. 지정 이미지 포착 자동 좌클릭 습득 및 원위치 복귀 (모든 PC·해상도 자동 호환)");
        var ocrLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6
        };
        ocrLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int r = 0; r < 6; r++)
            ocrLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 3-A: Strategy & Threshold Row
        var stratFlow = MakeWrapRow();
        _chkEnableOcr = new CheckBox
        {
            Text = "활성화",
            AutoSize = true,
            Checked = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 14, 4)
        };
        _cmbStrategy = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
        _cmbStrategy.Items.AddRange(new object[]
        {
            "🖼️ 등록된 이미지만 포착 (체크된 항목만 습득 - 권장)",
            "🖼️+🔤 등록 이미지 + 추가 글자(OCR) 함께 사용",
            "🔤 글자 인식(OCR)만 사용"
        });
        _cmbStrategy.SelectedIndexChanged += (_, _) => UpdateStrategyControlVisibility();

        _numThreshold = new NumericUpDown
        {
            Minimum = 70, Maximum = 99, Increment = 1, Value = 88, Width = 66
        };

        stratFlow.Controls.Add(_chkEnableOcr);
        stratFlow.Controls.Add(MakeField("포착 방식:", _cmbStrategy));
        stratFlow.Controls.Add(MakeField("일치율(%):", _numThreshold));
        ocrLayout.Controls.Add(stratFlow, 0, 0);

        // 3-B: Responsive 2-Column Split (ListView 58% | Preview & Buttons 42%)
        var splitGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            MinimumSize = new Size(0, 152),
            Margin = new Padding(0, 3, 0, 4)
        };
        splitGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));
        splitGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));
        splitGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lvTemplates = new ListView
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(240, 148),
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
            Margin = new Padding(0, 0, 8, 0)
        };
        _lvTemplates.Columns.Add("습득할 아이템 (체크 시 습득)", 210);
        _lvTemplates.Columns.Add("판별 모드", 220);
        _lvTemplates.SelectedIndexChanged += (_, _) => UpdateSelectedTemplatePreview();
        _lvTemplates.ItemChecked += OnTemplateItemChecked;
        _lvTemplates.SizeChanged += (_, _) => FitListViewColumns();

        var previewCard = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.FromArgb(31, 41, 55),
            Padding = new Padding(8),
            Margin = new Padding(0)
        };
        previewCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        previewCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewCard.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        previewCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var previewHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 4)
        };
        previewHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        previewHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _lblPreviewTitle = new Label
        {
            Text = "배경제거 마스크",
            ForeColor = Color.FromArgb(229, 231, 235),
            Font = new Font("맑은 고딕", 8.5f, FontStyle.Bold),
            AutoSize = true,
            Anchor = AnchorStyles.Left
        };

        _chkBgRemovedPreview = new CheckBox
        {
            Text = "배경제거 뷰",
            ForeColor = Color.FromArgb(167, 243, 208),
            Font = new Font("맑은 고딕", 8.2f, FontStyle.Regular),
            AutoSize = true,
            Checked = true,
            Anchor = AnchorStyles.Right
        };
        _chkBgRemovedPreview.CheckedChanged += (_, _) =>
        {
            _settings.ShowBackgroundRemovedPreview = _chkBgRemovedPreview.Checked;
            UpdateSelectedTemplatePreview();
        };
        previewHeader.Controls.Add(_lblPreviewTitle, 0, 0);
        previewHeader.Controls.Add(_chkBgRemovedPreview, 1, 0);

        var previewBody = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 6)
        };
        previewBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        previewBody.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

        _picPreview = new PictureBox
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(110, 96),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.FromArgb(17, 24, 39),
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 0, 6, 0)
        };

        var btnStack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            Margin = new Padding(0)
        };
        btnStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int r = 0; r < 3; r++)
            btnStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnAddSnipTemplate = MakeSmallCardButton("➕ 화면 캡처 추가", Color.FromArgb(37, 99, 235));
        _btnAddSnipTemplate.Click += (_, _) => CaptureNewTemplateFromScreen();

        _btnAddFileTemplate = MakeSmallCardButton("📂 이미지 파일 추가", Color.FromArgb(75, 85, 99));
        _btnAddFileTemplate.Click += (_, _) => AddTemplateFromFile();

        _btnDeleteTemplate = MakeSmallCardButton("🗑️ 선택 항목 삭제", Color.FromArgb(185, 28, 28));
        _btnDeleteTemplate.Click += (_, _) => DeleteSelectedTemplate();

        btnStack.Controls.Add(_btnAddSnipTemplate, 0, 0);
        btnStack.Controls.Add(_btnAddFileTemplate, 0, 1);
        btnStack.Controls.Add(_btnDeleteTemplate, 0, 2);

        previewBody.Controls.Add(_picPreview, 0, 0);
        previewBody.Controls.Add(btnStack, 1, 0);

        _btnRestoreSix = MakeSmallCardButton("🔄 기본 6개 이미지 복원", Color.FromArgb(55, 65, 81));
        _btnRestoreSix.Margin = new Padding(0);
        _btnRestoreSix.Click += (_, _) => RestoreDefaultSixTemplates();

        previewCard.Controls.Add(previewHeader, 0, 0);
        previewCard.Controls.Add(previewBody, 0, 1);
        previewCard.Controls.Add(_btnRestoreSix, 0, 2);

        splitGrid.Controls.Add(_lvTemplates, 0, 0);
        splitGrid.Controls.Add(previewCard, 1, 0);
        ocrLayout.Controls.Add(splitGrid, 0, 1);

        // 3-C: Timing & Gold Click Row
        var timingFlow = MakeWrapRow();
        _numOcrIntervalMs = new NumericUpDown
        {
            Minimum = 40, Maximum = 5000, Increment = 20, Value = 80, Width = 72
        };
        _numLeftCooldownMs = new NumericUpDown
        {
            Minimum = 50, Maximum = 5000, Increment = 20, Value = 180, Width = 72
        };
        _cmbGoldClickTarget = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
        _cmbGoldClickTarget.Items.AddRange(new object[]
        {
            "[XX원] 이름표 박스 클릭 (권장)",
            "노란 동전 아이콘 직접 클릭"
        });
        _chkPreClickVerify = new CheckBox
        {
            Text = "클릭 전 호버 재검증(권장)",
            AutoSize = true,
            Checked = true,
            Font = new Font("맑은 고딕", 8.8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 64, 175),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(4, 4, 8, 4)
        };
        _chkReturnCursor = new CheckBox
        {
            Text = "클릭 후 커서 원위치",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(2, 4, 8, 4)
        };

        timingFlow.Controls.Add(MakeField("스캔 주기(ms):", _numOcrIntervalMs));
        timingFlow.Controls.Add(MakeField("클릭 쿨타임(ms):", _numLeftCooldownMs));
        timingFlow.Controls.Add(MakeField("골드 클릭:", _cmbGoldClickTarget));
        timingFlow.Controls.Add(_chkPreClickVerify);
        timingFlow.Controls.Add(_chkReturnCursor);
        ocrLayout.Controls.Add(timingFlow, 0, 2);

        // 4-D: Return to Original Position After Moving for Item Pickup Row
        var returnFlow = MakeWrapRow();
        _chkReturnToOrigin = new CheckBox
        {
            Text = "이동 습득 시 원래 위치로 복귀",
            AutoSize = true,
            Checked = true,
            Font = new Font("맑은 고딕", 8.8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(180, 83, 9),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 12, 4)
        };
        _numReturnMinDistPx = new NumericUpDown
        {
            Minimum = 25, Maximum = 400, Increment = 5, Value = 75, Width = 64
        };
        _numReturnRatioPct = new NumericUpDown
        {
            Minimum = 40, Maximum = 150, Increment = 5, Value = 100, Width = 64
        };
        _numReturnExtraWaitSec = new NumericUpDown
        {
            Minimum = 0.1M, Maximum = 3.0M, DecimalPlaces = 1, Increment = 0.1M, Value = 0.3M, Width = 60
        };

        returnFlow.Controls.Add(_chkReturnToOrigin);
        returnFlow.Controls.Add(MakeField("이동 판정 거리(px):", _numReturnMinDistPx));
        returnFlow.Controls.Add(MakeField("복귀 거리 비율(%):", _numReturnRatioPct));
        returnFlow.Controls.Add(MakeField("줍기 대기 보정(초):", _numReturnExtraWaitSec));
        ocrLayout.Controls.Add(returnFlow, 0, 3);

        // 3-D: Region Buttons & Optional OCR Keywords Row
        var regionFlow = MakeWrapRow();
        _chkAutoTrackGame = new CheckBox
        {
            Text = "게임 창/해상도 자동 추적 (권장)",
            AutoSize = true,
            Checked = true,
            Font = new Font("맑은 고딕", 8.8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(22, 101, 52),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 10, 4)
        };
        _chkAutoTrackGame.CheckedChanged += (_, _) =>
        {
            _settings.AutoTrackGameWindow = _chkAutoTrackGame.Checked;
            UpdateRegionLabel();
        };

        _btnAutoFindGame = MakeButton("🎯 게임 창 자동 맞춤", Color.FromArgb(220, 252, 231), Color.FromArgb(22, 101, 52), bold: true);
        _btnAutoFindGame.Click += (_, _) => AutoDetectPristonWindow();

        _btnSelectRegion = MakeButton("📐 영역 드래그 지정", Color.FromArgb(238, 242, 255), Color.FromArgb(30, 58, 138));
        _btnSelectRegion.Click += (_, _) => SelectCustomCaptureRegion();

        _btnResetFullScreen = MakeButton("전체 화면 초기화", Color.FromArgb(243, 244, 246), Color.FromArgb(31, 41, 55));
        _btnResetFullScreen.Click += (_, _) => ResetToFullScreen();

        _txtKeywords = new TextBox
        {
            Text = "마력 얼음, 이데타스 조각, 기력약(특)",
            Width = 170
        };
        _chkAllowPartial = new CheckBox
        {
            Text = "포함글자 허용",
            AutoSize = true,
            Checked = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(2, 4, 8, 4)
        };

        regionFlow.Controls.Add(_chkAutoTrackGame);
        regionFlow.Controls.Add(_btnAutoFindGame);
        regionFlow.Controls.Add(_btnSelectRegion);
        regionFlow.Controls.Add(_btnResetFullScreen);
        regionFlow.Controls.Add(MakeField("추가 OCR글자:", _txtKeywords));
        regionFlow.Controls.Add(_chkAllowPartial);
        ocrLayout.Controls.Add(regionFlow, 0, 4);

        // 4-F: Region Status Label
        _lblRegionInfo = new Label
        {
            Text = "현재 캡처 범위: 전체 화면",
            AutoSize = true,
            ForeColor = Color.FromArgb(22, 101, 52),
            Margin = new Padding(2, 4, 2, 2)
        };
        ocrLayout.Controls.Add(_lblRegionInfo, 0, 5);

        grpOcr.Controls.Add(ocrLayout);
        root.Controls.Add(grpOcr, 0, 4);

        // --- Row 5: Section 5 (Hotkeys & Save) ---
        var grpHotkeys = MakeResponsiveGroup("5. 전역 단축키 및 설정 관리 (인게임 스킬키 F1~F8과 겹치지 않는 키 권장)");
        var hkFlow = MakeWrapRow();

        _cmbToggleHotkey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 84 };
        _cmbToggleHotkey.Items.AddRange(SupportedFunctionHotkeys);
        _cmbToggleHotkey.SelectedIndexChanged += (_, _) =>
        {
            UpdateButtonHotkeyLabels();
            RefreshRegisteredHotkeys();
        };

        _cmbStopHotkey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 84 };
        _cmbStopHotkey.Items.AddRange(SupportedFunctionHotkeys);
        _cmbStopHotkey.SelectedIndexChanged += (_, _) =>
        {
            UpdateButtonHotkeyLabels();
            RefreshRegisteredHotkeys();
        };

        _cmbTestHotkey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 84 };
        _cmbTestHotkey.Items.AddRange(SupportedFunctionHotkeys);
        _cmbTestHotkey.SelectedIndexChanged += (_, _) =>
        {
            UpdateButtonHotkeyLabels();
            RefreshRegisteredHotkeys();
        };

        _btnSaveSettings = MakeButton("💾 설정 저장", Color.FromArgb(229, 231, 235), Color.FromArgb(17, 24, 39), bold: true);
        _btnSaveSettings.Click += (_, _) =>
        {
            SyncControlsToSettings();
            _settings.Save();
            AppendLog($"💾 설정 저장 완료: {MacroSettings.SettingsFilePath}");
        };

        _btnClearLog = MakeButton("로그 지우기", Color.FromArgb(243, 244, 246), Color.FromArgb(55, 65, 81));
        _btnClearLog.Click += (_, _) => _txtLog.Clear();

        hkFlow.Controls.Add(MakeField("시작/정지 토글:", _cmbToggleHotkey));
        hkFlow.Controls.Add(MakeField("긴급 정지:", _cmbStopHotkey));
        hkFlow.Controls.Add(MakeField("화면 테스트:", _cmbTestHotkey));
        hkFlow.Controls.Add(_btnSaveSettings);
        hkFlow.Controls.Add(_btnClearLog);
        grpHotkeys.Controls.Add(hkFlow);
        root.Controls.Add(grpHotkeys, 0, 5);

        // --- Row 6: Real-time Log Box ---
        var grpLog = new GroupBox
        {
            Text = "실시간 동작 및 이미지 포착 습득 로그",
            Dock = DockStyle.Fill,
            MinimumSize = new Size(200, 96),
            Padding = new Padding(8)
        };

        _txtLog = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(17, 24, 39),
            ForeColor = Color.FromArgb(229, 231, 235),
            Font = new Font("Consolas", 9.2f, FontStyle.Regular)
        };

        grpLog.Controls.Add(_txtLog);
        root.Controls.Add(grpLog, 0, 6);

        Controls.Add(root);
    }

    private static GroupBox MakeResponsiveGroup(string title)
    {
        return new GroupBox
        {
            Text = title,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 6)
        };
    }

    private static FlowLayoutPanel MakeWrapRow()
    {
        return new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0)
        };
    }

    private static FlowLayoutPanel MakeField(string labelText, Control input)
    {
        var pair = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 2, 14, 2)
        };

        var lbl = new Label
        {
            Text = labelText,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 4, 0)
        };

        input.Anchor = AnchorStyles.Left;
        input.Margin = new Padding(0);

        pair.Controls.Add(lbl);
        pair.Controls.Add(input);
        return pair;
    }

    private Button MakeButton(string text, Color backColor, Color foreColor, bool bold = false)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 32),
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(0, 2, 8, 2),
            BackColor = backColor,
            ForeColor = foreColor,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("맑은 고딕", 9.0f, bold ? FontStyle.Bold : FontStyle.Regular),
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        btn.FlatAppearance.BorderSize = backColor.GetBrightness() > 0.85f ? 1 : 0;
        return btn;
    }

    private static Button MakeSmallCardButton(string text, Color backColor)
    {
        var btn = new Button
        {
            Text = text,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 28),
            Padding = new Padding(4, 2, 4, 2),
            Margin = new Padding(0, 0, 0, 4),
            BackColor = backColor,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("맑은 고딕", 8.3f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 0;
        return btn;
    }

    private void FitListViewColumns()
    {
        if (_lvTemplates.Columns.Count < 2 || _lvTemplates.ClientSize.Width < 120)
            return;

        int totalW = _lvTemplates.ClientSize.Width - 6;
        int col0 = (int)(totalW * 0.48);
        int col1 = Math.Max(100, totalW - col0);
        _lvTemplates.Columns[0].Width = col0;
        _lvTemplates.Columns[1].Width = col1;
    }

    private void ValidateCrossPcRegionOnStartup()
    {
        if (!_settings.UseCustomRegion)
            return;

        Rectangle vs = SystemInformation.VirtualScreen;
        var saved = new Rectangle(_settings.RegionX, _settings.RegionY, _settings.RegionWidth, _settings.RegionHeight);
        Rectangle intersect = Rectangle.Intersect(vs, saved);

        // If copied or run after changing resolution (e.g. X=447, W=1027 on a 1024x768 laptop screen -> Right=1474 > 1024!):
        if (intersect.Width < (int)(saved.Width * 0.85) || intersect.Height < (int)(saved.Height * 0.85))
        {
            _settings.AutoTrackGameWindow = true;
            if (NativeInput.TryFindGameWindowBounds(IntPtr.Zero, out Rectangle gameRect, out _))
            {
                _settings.RegionX = gameRect.X;
                _settings.RegionY = gameRect.Y;
                _settings.RegionWidth = gameRect.Width;
                _settings.RegionHeight = gameRect.Height;
            }
            else
            {
                _settings.UseCustomRegion = false;
            }
            _settings.Save();
        }
    }

    private void AutoDetectPristonWindow()
    {
        _settings.AutoTrackGameWindow = true;
        _chkAutoTrackGame.Checked = true;
        if (NativeInput.TryFindGameWindowBounds(Handle, out Rectangle gameRect, out string title))
        {
            _settings.UseCustomRegion = true;
            _settings.RegionX = gameRect.X;
            _settings.RegionY = gameRect.Y;
            _settings.RegionWidth = gameRect.Width;
            _settings.RegionHeight = gameRect.Height;
            _settings.Save();
            UpdateRegionLabel();
            AppendLog($"🎯 게임 창 자동 감지 및 실시간 추적 활성화: '{title}' -> X={gameRect.X}, Y={gameRect.Y}, 크기={gameRect.Width}x{gameRect.Height}");
        }
        else
        {
            _settings.UseCustomRegion = false;
            _settings.Save();
            UpdateRegionLabel();
            AppendLog("ℹ️ 현재 실행 중인 '프리스톤 테일' 창이 없어 전체 화면 자동 추적 모드로 설정되었습니다. 게임을 켜면 자동으로 창/해상도를 인식합니다.");
        }
    }

    private void RefreshRegisteredHotkeys()
    {
        if (!IsHandleCreated)
            return;

        NativeInput.UnregisterHotKey(Handle, HOTKEY_ID_TOGGLE);
        NativeInput.UnregisterHotKey(Handle, HOTKEY_ID_STOP);
        NativeInput.UnregisterHotKey(Handle, HOTKEY_ID_TEST);

        Keys toggleKey = ParseKeyOrDefault(_cmbToggleHotkey?.SelectedItem?.ToString() ?? _settings.ToggleHotkey, Keys.F8);
        Keys stopKey = ParseKeyOrDefault(_cmbStopHotkey?.SelectedItem?.ToString() ?? _settings.EmergencyStopHotkey, Keys.F9);
        Keys testKey = ParseKeyOrDefault(_cmbTestHotkey?.SelectedItem?.ToString() ?? _settings.TestOcrHotkey, Keys.F7);

        NativeInput.RegisterHotKey(Handle, HOTKEY_ID_TOGGLE, 0, (uint)toggleKey);
        if (stopKey != toggleKey)
            NativeInput.RegisterHotKey(Handle, HOTKEY_ID_STOP, 0, (uint)stopKey);
        if (testKey != toggleKey && testKey != stopKey)
            NativeInput.RegisterHotKey(Handle, HOTKEY_ID_TEST, 0, (uint)testKey);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeInput.WM_HOTKEY && !_isSynthesizingSkillKey)
        {
            int id = m.WParam.ToInt32();
            long now = Environment.TickCount64;
            if (now - _lastHotkeyActionTick >= 200)
            {
                _lastHotkeyActionTick = now;
                if (id == HOTKEY_ID_STOP)
                {
                    if (_isRunning)
                        StopMacro("전역 단축키 긴급 정지");
                }
                else if (id == HOTKEY_ID_TOGGLE)
                {
                    if (_isRunning)
                        StopMacro("전역 단축키 정지");
                    else
                        StartMacro();
                }
                else if (id == HOTKEY_ID_TEST && !_isRunning && !_isTestingOcr)
                {
                    _ = RunOcrDiagnosticTestAsync();
                }
            }
        }
        base.WndProc(ref m);
    }

    private void PopulateTemplateListView()
    {
        _suppressListCheckEvent = true;
        try
        {
            _lvTemplates.Items.Clear();
            foreach (ImageTemplateEntry entry in _settings.ImageTemplates)
            {
                string modeDesc = _ocrScanner.TemplateMatcher.GetTemplateModeDescription(entry.FileName);
                var item = new ListViewItem(entry.Name)
                {
                    Checked = entry.Enabled,
                    Tag = entry
                };
                item.SubItems.Add(modeDesc);
                _lvTemplates.Items.Add(item);
            }

            FitListViewColumns();

            if (_lvTemplates.Items.Count > 0)
            {
                _lvTemplates.Items[0].Selected = true;
            }
            else
            {
                ClearPreviewImage();
            }
        }
        finally
        {
            _suppressListCheckEvent = false;
        }
    }

    private void OnTemplateItemChecked(object? sender, ItemCheckedEventArgs e)
    {
        if (_suppressListCheckEvent) return;
        if (e.Item.Tag is ImageTemplateEntry entry)
        {
            entry.Enabled = e.Item.Checked;
            _ocrScanner.ReloadTemplates(_settings);
            _settings.Save();
        }
    }

    private void UpdateSelectedTemplatePreview()
    {
        if (_lvTemplates.SelectedItems.Count == 0 ||
            _lvTemplates.SelectedItems[0].Tag is not ImageTemplateEntry entry)
        {
            ClearPreviewImage();
            return;
        }

        string path = Path.Combine(ImageTemplateMatcher.TemplatesDirectory, entry.FileName);
        if (!File.Exists(path))
        {
            ClearPreviewImage();
            _lblPreviewTitle.Text = $"{entry.Name} (파일 없음)";
            return;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var tmp = new Bitmap(fs);
            Image? old = _picPreview.Image;
            _picPreview.Image = _chkBgRemovedPreview.Checked
                ? ImageTemplateMatcher.CreateBackgroundRemovedPreview(tmp)
                : new Bitmap(tmp);
            old?.Dispose();
            _lblPreviewTitle.Text = _chkBgRemovedPreview.Checked ? "배경제거 마스크" : "원본 이미지";
        }
        catch
        {
            ClearPreviewImage();
        }
    }

    private void ClearPreviewImage()
    {
        Image? old = _picPreview.Image;
        _picPreview.Image = null;
        old?.Dispose();
        _lblPreviewTitle.Text = "선택 이미지 미리보기";
    }

    private void CaptureNewTemplateFromScreen()
    {
        if (_isRunning)
            StopMacro("이미지 캡처 추가를 위해 일시 정지");

        Hide();
        Thread.Sleep(150);

        Rectangle selected = Rectangle.Empty;
        try
        {
            using var selector = new RegionSelectorForm();
            if (selector.ShowDialog() == DialogResult.OK)
            {
                selected = selector.SelectedScreenRegion;
            }
        }
        finally
        {
            Show();
            Activate();
        }

        if (selected.Width < 8 || selected.Height < 8)
            return;

        using var captured = new Bitmap(selected.Width, selected.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(captured))
        {
            g.CopyFromScreen(selected.Left, selected.Top, 0, 0, selected.Size, CopyPixelOperation.SourceCopy);
        }

        string? inputName = PromptTemplateName($"추가아이템_{_settings.ImageTemplates.Count + 1}");
        if (string.IsNullOrWhiteSpace(inputName))
            return;

        Directory.CreateDirectory(ImageTemplateMatcher.TemplatesDirectory);
        string safeFile = $"custom_{DateTime.Now:HHmmss}_{SanitizeFileName(inputName)}.png";
        string fullPath = Path.Combine(ImageTemplateMatcher.TemplatesDirectory, safeFile);
        captured.Save(fullPath, ImageFormat.Png);

        _settings.ImageTemplates.Add(new ImageTemplateEntry
        {
            Name = inputName.Trim(),
            FileName = safeFile,
            Enabled = true,
            IsGoldCurrency = false
        });
        _ocrScanner.ReloadTemplates(_settings);
        _settings.Save();
        PopulateTemplateListView();
        AppendLog($"➕ 새 습득 이미지 등록 완료: '{inputName.Trim()}' ({selected.Width}x{selected.Height})");
    }

    private void AddTemplateFromFile()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "습득할 아이템 이미지 선택",
            Filter = "이미지 파일 (*.png;*.bmp;*.jpg;*.jpeg)|*.png;*.bmp;*.jpg;*.jpeg"
        };

        if (ofd.ShowDialog() != DialogResult.OK)
            return;

        string defaultName = Path.GetFileNameWithoutExtension(ofd.FileName);
        string? inputName = PromptTemplateName(defaultName);
        if (string.IsNullOrWhiteSpace(inputName))
            return;

        Directory.CreateDirectory(ImageTemplateMatcher.TemplatesDirectory);
        string safeFile = $"file_{DateTime.Now:HHmmss}_{SanitizeFileName(inputName)}.png";
        string dstPath = Path.Combine(ImageTemplateMatcher.TemplatesDirectory, safeFile);

        using (var srcBmp = new Bitmap(ofd.FileName))
        {
            srcBmp.Save(dstPath, ImageFormat.Png);
        }

        _settings.ImageTemplates.Add(new ImageTemplateEntry
        {
            Name = inputName.Trim(),
            FileName = safeFile,
            Enabled = true,
            IsGoldCurrency = false
        });
        _ocrScanner.ReloadTemplates(_settings);
        _settings.Save();
        PopulateTemplateListView();
        AppendLog($"📂 이미지 파일 추가 완료: '{inputName.Trim()}'");
    }

    private void DeleteSelectedTemplate()
    {
        if (_lvTemplates.SelectedItems.Count == 0 ||
            _lvTemplates.SelectedItems[0].Tag is not ImageTemplateEntry entry)
        {
            return;
        }

        _settings.ImageTemplates.Remove(entry);
        _ocrScanner.ReloadTemplates(_settings);
        _settings.Save();
        PopulateTemplateListView();
        AppendLog($"🗑️ 이미지 목록에서 제거됨: '{entry.Name}'");
    }

    private void RestoreDefaultSixTemplates()
    {
        ImageTemplateMatcher.EnsureDefaultTemplatesExtracted();
        _settings.ImageTemplates = ImageTemplateMatcher.CreateDefaultSixEntries();
        _ocrScanner.ReloadTemplates(_settings);
        _settings.Save();
        PopulateTemplateListView();
        AppendLog("🔄 기본 6개 이미지(마력 얼음, 이데타스 조각, 골드, 기력약(특)/x2/x3)로 복원되었습니다.");
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private string? PromptTemplateName(string defaultValue)
    {
        using var dlg = new Form
        {
            AutoScaleDimensions = new SizeF(96F, 96F),
            AutoScaleMode = AutoScaleMode.Dpi,
            Text = "습득 이미지 이름 입력",
            Size = new Size(380, 170),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            Font = Font
        };

        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 1,
            RowCount = 3
        };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var lbl = new Label { Text = "목록에 표시할 아이템 이름:", AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
        var txt = new TextBox { Text = defaultValue, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 10) };

        var btnFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true
        };
        var btnCancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        var btnOk = new Button { Text = "확인", DialogResult = DialogResult.OK, AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        btnFlow.Controls.AddRange(new Control[] { btnCancel, btnOk });

        panel.Controls.Add(lbl, 0, 0);
        panel.Controls.Add(txt, 0, 1);
        panel.Controls.Add(btnFlow, 0, 2);
        dlg.Controls.Add(panel);
        dlg.AcceptButton = btnOk;
        dlg.CancelButton = btnCancel;

        return dlg.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
    }

    private void UpdateStrategyControlVisibility()
    {
        int strat = Math.Max(0, _cmbStrategy.SelectedIndex);
        bool ocrUsed = strat is 1 or 2;
        _txtKeywords.Enabled = !_isRunning && ocrUsed;
        _chkAllowPartial.Enabled = !_isRunning && ocrUsed;
    }

    private void LoadSettingsToControls()
    {
        _chkEnableKeyHold.Checked = _settings.EnableKeyHold;
        SelectComboItem(_cmbHoldKey, _settings.HoldKeyName, "A");
        _cmbHoldMode.SelectedIndex = Math.Clamp(_settings.HoldMode, 0, 2);
        _numHoldRefreshMs.Value = Math.Clamp(_settings.HoldRefreshMs, 20, 2000);

        _chkEnableRightClick.Checked = _settings.EnableRightClick;
        _numRightMinSec.Value = (decimal)Math.Clamp(_settings.RightClickMinSec, 0.2, 300.0);
        _numRightMaxSec.Value = (decimal)Math.Clamp(_settings.RightClickMaxSec, 0.5, 600.0);
        _numClickHoldMs.Value = Math.Clamp(_settings.MouseClickHoldMs, 15, 300);

        _settings.EnsureDefaultTemplatesPopulated();
        _chkEnableAutoBuff.Checked = _settings.EnableAutoBuff;
        SelectComboItem(_cmbMainAttackKey, _settings.MainAttackKeyName, "F1");
        _numBuffCastDelaySec.Value = (decimal)Math.Clamp(_settings.BuffCastDelaySec, 0.3, 10.0);
        _chkCastBuffsOnStart.Checked = _settings.CastBuffsOnStart;
        for (int i = 0; i < 4; i++)
        {
            BuffSkillSlot slot = _settings.BuffSlots[i];
            _chkBuffSlots[i].Checked = slot.Enabled;
            SelectComboItem(_cmbBuffKeys[i], slot.KeyName, $"F{i + 2}");
            _numBuffIntervals[i].Value = (decimal)Math.Clamp(slot.IntervalSec, 5.0, 3600.0);
        }

        _chkEnableOcr.Checked = _settings.EnableOcrLeftClick;
        _cmbStrategy.SelectedIndex = Math.Clamp(_settings.DetectionStrategy, 0, 2);
        _numThreshold.Value = Math.Clamp(_settings.ImageMatchThresholdPercent, 70, 99);
        _chkBgRemovedPreview.Checked = _settings.ShowBackgroundRemovedPreview;
        _cmbGoldClickTarget.SelectedIndex = Math.Clamp(_settings.GoldClickTargetMode, 0, 1);

        _numOcrIntervalMs.Value = Math.Clamp(_settings.OcrIntervalMs, 40, 5000);
        _numLeftCooldownMs.Value = Math.Clamp(_settings.LeftClickCooldownMs, 50, 5000);
        _chkPreClickVerify.Checked = _settings.EnablePreClickVerification;
        _chkReturnCursor.Checked = _settings.ReturnCursorAfterClick;

        _chkReturnToOrigin.Checked = _settings.EnableReturnToOrigin;
        _numReturnMinDistPx.Value = Math.Clamp(_settings.ReturnMinMoveDistancePx, 25, 400);
        _numReturnRatioPct.Value = Math.Clamp(_settings.ReturnDistanceRatioPercent, 40, 150);
        _numReturnExtraWaitSec.Value = (decimal)Math.Clamp(_settings.ReturnExtraWaitSec, 0.1, 3.0);

        _txtKeywords.Text = _settings.TargetKeywords;
        _chkAllowPartial.Checked = _settings.AllowPartialMatch;
        _chkAutoTrackGame.Checked = _settings.AutoTrackGameWindow;

        SelectComboItem(_cmbToggleHotkey, _settings.ToggleHotkey, "F8");
        SelectComboItem(_cmbStopHotkey, _settings.EmergencyStopHotkey, "F9");
        SelectComboItem(_cmbTestHotkey, _settings.TestOcrHotkey, "F7");

        PopulateTemplateListView();
        UpdateStrategyControlVisibility();
        UpdateRegionLabel();
        UpdateButtonHotkeyLabels();
        RefreshRegisteredHotkeys();
    }

    private void SyncControlsToSettings()
    {
        _settings.EnableKeyHold = _chkEnableKeyHold.Checked;
        _settings.HoldKeyName = _cmbHoldKey.SelectedItem?.ToString() ?? "A";
        _settings.HoldMode = Math.Max(0, _cmbHoldMode.SelectedIndex);
        _settings.HoldRefreshMs = (int)_numHoldRefreshMs.Value;

        _settings.EnableRightClick = _chkEnableRightClick.Checked;
        double minSec = (double)_numRightMinSec.Value;
        double maxSec = (double)_numRightMaxSec.Value;
        if (maxSec < minSec)
        {
            maxSec = minSec;
            _numRightMaxSec.Value = (decimal)maxSec;
        }
        _settings.RightClickMinSec = minSec;
        _settings.RightClickMaxSec = maxSec;
        _settings.MouseClickHoldMs = (int)_numClickHoldMs.Value;

        _settings.EnsureDefaultTemplatesPopulated();
        _settings.EnableAutoBuff = _chkEnableAutoBuff.Checked;
        _settings.MainAttackKeyName = _cmbMainAttackKey.SelectedItem?.ToString() ?? "F1";
        _settings.BuffCastDelaySec = (double)_numBuffCastDelaySec.Value;
        _settings.CastBuffsOnStart = _chkCastBuffsOnStart.Checked;
        for (int i = 0; i < 4; i++)
        {
            _settings.BuffSlots[i].Enabled = _chkBuffSlots[i].Checked;
            _settings.BuffSlots[i].KeyName = _cmbBuffKeys[i].SelectedItem?.ToString() ?? $"F{i + 2}";
            _settings.BuffSlots[i].IntervalSec = (double)_numBuffIntervals[i].Value;
        }

        _settings.EnableOcrLeftClick = _chkEnableOcr.Checked;
        _settings.DetectionStrategy = Math.Max(0, _cmbStrategy.SelectedIndex);
        _settings.ImageMatchThresholdPercent = (int)_numThreshold.Value;
        _settings.GoldClickTargetMode = Math.Max(0, _cmbGoldClickTarget.SelectedIndex);
        _settings.OcrIntervalMs = (int)_numOcrIntervalMs.Value;
        _settings.LeftClickCooldownMs = (int)_numLeftCooldownMs.Value;
        _settings.EnablePreClickVerification = _chkPreClickVerify.Checked;
        _settings.ReturnCursorAfterClick = _chkReturnCursor.Checked;

        _settings.EnableReturnToOrigin = _chkReturnToOrigin.Checked;
        _settings.ReturnMinMoveDistancePx = (int)_numReturnMinDistPx.Value;
        _settings.ReturnDistanceRatioPercent = (int)_numReturnRatioPct.Value;
        _settings.ReturnExtraWaitSec = (double)_numReturnExtraWaitSec.Value;

        _settings.TargetKeywords = _txtKeywords.Text.Trim();
        _settings.AllowPartialMatch = _chkAllowPartial.Checked;
        _settings.AutoTrackGameWindow = _chkAutoTrackGame.Checked;

        _settings.ToggleHotkey = _cmbToggleHotkey.SelectedItem?.ToString() ?? "F8";
        _settings.EmergencyStopHotkey = _cmbStopHotkey.SelectedItem?.ToString() ?? "F9";
        _settings.TestOcrHotkey = _cmbTestHotkey.SelectedItem?.ToString() ?? "F7";

        _ocrScanner.ReloadTemplates(_settings);
    }

    private static void SelectComboItem(ComboBox combo, string value, string fallback)
    {
        int idx = combo.Items.IndexOf(value);
        if (idx >= 0)
            combo.SelectedIndex = idx;
        else
        {
            int fbIdx = combo.Items.IndexOf(fallback);
            combo.SelectedIndex = Math.Max(0, fbIdx);
        }
    }

    private void UpdateButtonHotkeyLabels()
    {
        string toggle = _cmbToggleHotkey?.SelectedItem?.ToString() ?? "F8";
        string stop = _cmbStopHotkey?.SelectedItem?.ToString() ?? "F9";
        string test = _cmbTestHotkey?.SelectedItem?.ToString() ?? "F7";

        if (_btnStart != null) _btnStart.Text = $"▶ 매크로 시작 ({toggle})";
        if (_btnStop != null) _btnStop.Text = $"⏹ 정지 ({stop})";
        if (_btnTestOcr != null) _btnTestOcr.Text = $"🔍 화면 테스트 ({test})";
    }

    private void UpdateRegionLabel()
    {
        IntPtr hwnd = IsHandleCreated ? Handle : IntPtr.Zero;
        Rectangle resolved = OcrScanner.ResolveCaptureBounds(_settings, hwnd, out _, out string sourceDesc);
        _lblRegionInfo.Text = $"현재 캡처 범위: {sourceDesc} (실제 스캔 좌표 X:{resolved.X}, Y:{resolved.Y})";
        _lblRegionInfo.ForeColor = _settings.AutoTrackGameWindow || _settings.UseCustomRegion
            ? Color.FromArgb(22, 101, 52)
            : Color.FromArgb(75, 85, 99);
    }

    private void SelectCustomCaptureRegion()
    {
        if (_isRunning)
        {
            StopMacro("영역 지정을 위해 일시 정지");
        }

        Hide();
        Thread.Sleep(150);

        try
        {
            using var selector = new RegionSelectorForm();
            if (selector.ShowDialog() == DialogResult.OK)
            {
                Rectangle r = selector.SelectedScreenRegion;
                _settings.AutoTrackGameWindow = false;
                _chkAutoTrackGame.Checked = false;
                _settings.UseCustomRegion = true;
                _settings.RegionX = r.X;
                _settings.RegionY = r.Y;
                _settings.RegionWidth = r.Width;
                _settings.RegionHeight = r.Height;
                _settings.Save();
                UpdateRegionLabel();
                AppendLog($"📐 수동 캡처 영역 지정 완료: X={r.X}, Y={r.Y}, {r.Width}x{r.Height}");
            }
        }
        finally
        {
            Show();
            Activate();
        }
    }

    private void ResetToFullScreen()
    {
        _settings.UseCustomRegion = false;
        _settings.AutoTrackGameWindow = true;
        _chkAutoTrackGame.Checked = true;
        _settings.Save();
        UpdateRegionLabel();
        AppendLog("🖥️ 캡처 범위가 자동(게임 창 자동 추적 / 전체 화면) 모드로 초기화되었습니다.");
    }

    private static Keys ParseKeyOrDefault(string name, Keys fallback)
    {
        return Enum.TryParse<Keys>(name, ignoreCase: true, out Keys parsed) ? parsed : fallback;
    }

    private void OnHotkeyTimerTick(object? sender, EventArgs e)
    {
        if (_isSynthesizingSkillKey)
            return;

        Keys toggleKey = ParseKeyOrDefault(_cmbToggleHotkey.SelectedItem?.ToString() ?? "F8", Keys.F8);
        Keys stopKey = ParseKeyOrDefault(_cmbStopHotkey.SelectedItem?.ToString() ?? "F9", Keys.F9);
        Keys testKey = ParseKeyOrDefault(_cmbTestHotkey.SelectedItem?.ToString() ?? "F7", Keys.F7);

        bool toggleDown = NativeInput.IsKeyPhysicallyDown(toggleKey);
        bool stopDown = NativeInput.IsKeyPhysicallyDown(stopKey);
        bool testDown = NativeInput.IsKeyPhysicallyDown(testKey);

        long now = Environment.TickCount64;
        if (now - _lastHotkeyActionTick >= 200)
        {
            if (stopDown && !_prevStopDown)
            {
                _lastHotkeyActionTick = now;
                if (_isRunning)
                    StopMacro($"단축키 [{stopKey}] 긴급 정지");
            }
            else if (toggleDown && !_prevToggleDown)
            {
                _lastHotkeyActionTick = now;
                if (_isRunning)
                    StopMacro($"단축키 [{toggleKey}] 정지");
                else
                    StartMacro();
            }
            else if (testDown && !_prevTestDown && !_isRunning && !_isTestingOcr)
            {
                _lastHotkeyActionTick = now;
                _ = RunOcrDiagnosticTestAsync();
            }
        }

        _prevToggleDown = toggleDown;
        _prevStopDown = stopDown;
        _prevTestDown = testDown;
    }

    private void StartMacro()
    {
        if (_isRunning) return;

        SyncControlsToSettings();
        _settings.Save();

        if (!_settings.EnableKeyHold && !_settings.EnableRightClick && !_settings.EnableAutoBuff && !_settings.EnableOcrLeftClick)
        {
            AppendLog("⚠️ 활성화된 기능이 없습니다. 최소 한 가지 기능을 체크해주세요.");
            return;
        }

        if (_settings.EnableAutoBuff)
        {
            var macroHotkeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                _settings.ToggleHotkey,
                _settings.EmergencyStopHotkey,
                _settings.TestOcrHotkey
            };
            var usedSkillKeys = _settings.BuffSlots.Where(b => b.Enabled).Select(b => b.KeyName)
                .Append(_settings.MainAttackKeyName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(k => macroHotkeys.Contains(k))
                .ToArray();

            if (usedSkillKeys.Length > 0)
            {
                AppendLog($"⚠️ 참고: 버프/공격 단축키({string.Join(", ", usedSkillKeys)})가 매크로 제어 단축키와 겹칩니다. (자동 시전 중 오작동은 방지되나, 5번 항목에서 제어 단축키를 F9~F12/End 등으로 바꾸시면 더 편리합니다)");
            }
        }

        _pauseHoldKey = false;
        _isSynthesizingSkillKey = false;
        _isRunning = true;
        _macroCts = new CancellationTokenSource();
        CancellationToken ct = _macroCts.Token;

        SetControlsEnabledState(running: true);
        _lblStatus.Text = "▶ 매크로 실행 중";
        _lblStatus.ForeColor = Color.FromArgb(22, 163, 74);

        int activeImgCount = _settings.ImageTemplates.Count(t => t.Enabled);
        string modeText = _settings.DetectionStrategy switch
        {
            0 => $"이미지만({activeImgCount}개)",
            1 => $"이미지({activeImgCount}개)+OCR",
            _ => "OCR만"
        };
        int activeBuffCount = _settings.EnableAutoBuff ? _settings.BuffSlots.Count(b => b.Enabled) : 0;

        AppendLog($"▶ 매크로 시작 | 키유지:{(_settings.EnableKeyHold ? _settings.HoldKeyName : "OFF")} | " +
                  $"우클릭:{(_settings.EnableRightClick ? $"{_settings.RightClickMinSec:F1}~{_settings.RightClickMaxSec:F1}초" : "OFF")} | " +
                  $"자동버프:{(activeBuffCount > 0 ? $"{activeBuffCount}개→{_settings.MainAttackKeyName}복귀" : "OFF")} | " +
                  $"습득:{(_settings.EnableOcrLeftClick ? modeText : "OFF")}" +
                  $"{(_settings.EnableOcrLeftClick && _settings.EnableReturnToOrigin ? "+원위치복귀" : "")}");

        if (_settings.EnableKeyHold)
            _ = RunKeyHoldLoopAsync(ct);

        if (_settings.EnableRightClick)
            _ = RunRandomRightClickLoopAsync(ct);

        if (_settings.EnableAutoBuff && activeBuffCount > 0)
            _ = RunPeriodicBuffLoopAsync(ct);

        if (_settings.EnableOcrLeftClick)
            _ = RunOcrLeftClickLoopAsync(ct);
    }

    private void StopMacro(string reason)
    {
        if (!_isRunning) return;
        _isRunning = false;

        try
        {
            _macroCts?.Cancel();
            _macroCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _macroCts = null;
        }

        _pauseHoldKey = false;
        _isSynthesizingSkillKey = false;
        Keys holdKey = ParseKeyOrDefault(_settings.HoldKeyName, Keys.A);
        NativeInput.SendKeyUp(holdKey);

        SetControlsEnabledState(running: false);
        _lblStatus.Text = "⏹ 대기 중";
        _lblStatus.ForeColor = Color.FromArgb(90, 98, 110);
        _lblNextRightClick.Text = "다음 우클릭: 대기 중";
        _lblBuffStatus.Text = "다음 버프: 대기 중";

        AppendLog($"⏹ 매크로 정지 ({reason}) - '{holdKey}' 키 누름 해제 완료");
    }

    private void SetControlsEnabledState(bool running)
    {
        _btnStart.Enabled = !running;
        _btnStop.Enabled = running;
        _btnTestOcr.Enabled = !running;
        _chkAutoTrackGame.Enabled = !running;
        _btnAutoFindGame.Enabled = !running;
        _btnSelectRegion.Enabled = !running;
        _btnResetFullScreen.Enabled = !running;

        _chkEnableKeyHold.Enabled = !running;
        _cmbHoldKey.Enabled = !running;
        _cmbHoldMode.Enabled = !running;
        _numHoldRefreshMs.Enabled = !running;

        _chkEnableRightClick.Enabled = !running;
        _numRightMinSec.Enabled = !running;
        _numRightMaxSec.Enabled = !running;
        _numClickHoldMs.Enabled = !running;

        _chkEnableAutoBuff.Enabled = !running;
        _cmbMainAttackKey.Enabled = !running;
        _numBuffCastDelaySec.Enabled = !running;
        _chkCastBuffsOnStart.Enabled = !running;
        for (int i = 0; i < 4; i++)
        {
            _chkBuffSlots[i].Enabled = !running;
            _cmbBuffKeys[i].Enabled = !running;
            _numBuffIntervals[i].Enabled = !running;
        }

        _chkEnableOcr.Enabled = !running;
        _cmbStrategy.Enabled = !running;
        _numThreshold.Enabled = !running;
        _lvTemplates.Enabled = !running;
        _btnAddSnipTemplate.Enabled = !running;
        _btnAddFileTemplate.Enabled = !running;
        _btnDeleteTemplate.Enabled = !running;
        _btnRestoreSix.Enabled = !running;
        _cmbGoldClickTarget.Enabled = !running;
        _numOcrIntervalMs.Enabled = !running;
        _numLeftCooldownMs.Enabled = !running;
        _chkPreClickVerify.Enabled = !running;
        _chkReturnCursor.Enabled = !running;

        _chkReturnToOrigin.Enabled = !running;
        _numReturnMinDistPx.Enabled = !running;
        _numReturnRatioPct.Enabled = !running;
        _numReturnExtraWaitSec.Enabled = !running;

        UpdateStrategyControlVisibility();
    }

    private async Task RunKeyHoldLoopAsync(CancellationToken ct)
    {
        Keys holdKey = ParseKeyOrDefault(_settings.HoldKeyName, Keys.A);
        int mode = _settings.HoldMode;
        int refreshMs = Math.Clamp(_settings.HoldRefreshMs, 20, 2000);

        try
        {
            NativeInput.SendKeyDown(holdKey);

            if (mode == 1)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            else if (mode == 0)
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(refreshMs, ct);
                    if (!_pauseHoldKey)
                        NativeInput.SendKeyDown(holdKey);
                }
            }
            else
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!_pauseHoldKey)
                    {
                        NativeInput.SendKeyDown(holdKey);
                        await Task.Delay(25, ct);
                        NativeInput.SendKeyUp(holdKey);
                    }
                    await Task.Delay(refreshMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            NativeInput.SendKeyUp(holdKey);
        }
    }

    private async Task RunRandomRightClickLoopAsync(CancellationToken ct)
    {
        double minSec = Math.Max(0.2, _settings.RightClickMinSec);
        double maxSec = Math.Max(minSec, _settings.RightClickMaxSec);
        int holdMs = _settings.MouseClickHoldMs;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                double waitSec = minSec + Random.Shared.NextDouble() * (maxSec - minSec);
                var targetTime = DateTime.UtcNow.AddSeconds(waitSec);

                while (!ct.IsCancellationRequested)
                {
                    double remaining = (targetTime - DateTime.UtcNow).TotalSeconds;
                    if (remaining <= 0)
                        break;

                    UpdateRightClickCountdown($"다음 우클릭: {remaining:F1}초 후");
                    await Task.Delay((int)Math.Min(120, Math.Max(20, remaining * 1000)), ct);
                }

                if (ct.IsCancellationRequested)
                    break;

                await _mouseLock.WaitAsync(ct);
                try
                {
                    await NativeInput.RightClickAsync(holdMs, ct);
                }
                finally
                {
                    _mouseLock.Release();
                }

                AppendLog($"🖱️ 랜덤 우클릭 완료 (이번 대기: {waitSec:F1}초)");
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void UpdateBuffStatusLabel(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateBuffStatusLabel(text));
            return;
        }
        _lblBuffStatus.Text = text;
    }

    private async Task RunPeriodicBuffLoopAsync(CancellationToken ct)
    {
        var activeSlots = _settings.BuffSlots
            .Select((slot, idx) => (Index: idx, Slot: slot))
            .Where(x => x.Slot.Enabled)
            .ToArray();

        if (activeSlots.Length == 0)
            return;

        Keys mainAttackKey = ParseKeyOrDefault(_settings.MainAttackKeyName, Keys.F1);
        Keys holdKey = ParseKeyOrDefault(_settings.HoldKeyName, Keys.A);
        int castWaitMs = Math.Clamp((int)Math.Round(_settings.BuffCastDelaySec * 1000.0), 300, 10000);
        int clickHoldMs = Math.Max(65, _settings.MouseClickHoldMs);
        bool returnCursor = _settings.ReturnCursorAfterClick;

        var nextCastUtc = new Dictionary<int, DateTime>();
        DateTime startBase = DateTime.UtcNow;
        foreach (var (idx, slot) in activeSlots)
        {
            nextCastUtc[idx] = _settings.CastBuffsOnStart
                ? startBase.AddMilliseconds(350)
                : startBase.AddSeconds(Math.Max(5.0, slot.IntervalSec));
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                DateTime now = DateTime.UtcNow;
                var dueList = activeSlots
                    .Where(x => now >= nextCastUtc[x.Index])
                    .ToArray();

                if (dueList.Length == 0)
                {
                    var soonest = activeSlots
                        .Select(x => (x.Slot.KeyName, RemainSec: Math.Max(0.0, (nextCastUtc[x.Index] - now).TotalSeconds)))
                        .OrderBy(x => x.RemainSec)
                        .First();

                    UpdateBuffStatusLabel($"다음 버프: {soonest.KeyName} ({soonest.RemainSec:F0}초 후)");
                    await Task.Delay(150, ct);
                    continue;
                }

                await _mouseLock.WaitAsync(ct);
                try
                {
                    _pauseHoldKey = true;
                    _isSynthesizingSkillKey = true;
                    if (_settings.EnableKeyHold)
                        NativeInput.SendKeyUp(holdKey);

                    await Task.Delay(45, ct);

                    Point prevCursor = NativeInput.GetCurrentCursorPosition();
                    Rectangle capRect = OcrScanner.ResolveCaptureBounds(_settings, _ownHandle, out _, out _);
                    Point safeCastPt = OriginReturnTracker.GetSafeBuffCastScreenPoint(capRect);

                    foreach (var (idx, slot) in dueList)
                    {
                        if (ct.IsCancellationRequested)
                            break;

                        Keys buffKey = ParseKeyOrDefault(slot.KeyName, Keys.F2);
                        UpdateBuffStatusLabel($"버프 시전 중: [{slot.KeyName}]...");

                        // 1) Select buff skill key (twice 55ms apart for 100% DirectInput frame reliability)
                        await NativeInput.TapKeyAsync(buffKey, 50, ct);
                        await Task.Delay(55, ct);
                        await NativeInput.TapKeyAsync(buffKey, 45, ct);

                        // 2) Wait configured cast delay after switching to buff key before right-clicking
                        await Task.Delay(castWaitMs, ct);

                        // 3) Right-click on safe playfield center above character to cast the buff
                        await NativeInput.MoveAndRightClickAtAsync(safeCastPt.X, safeCastPt.Y, clickHoldMs, ct);

                        // 4) Schedule next cycle from cast moment and allow brief settle before next key
                        nextCastUtc[idx] = DateTime.UtcNow.AddSeconds(Math.Max(5.0, slot.IntervalSec));
                        AppendLog($"✨ [버프{idx + 1} 시전] '{slot.KeyName}' 선택 → {_settings.BuffCastDelaySec:F1}초 대기 → 우클릭 버프 발동 (다음 주기: {slot.IntervalSec:F0}초 후)");

                        await Task.Delay(85, ct);
                    }

                    // 4) Restore original main attack skill key (double-tap to guarantee recovery after cast motion)
                    if (!ct.IsCancellationRequested)
                    {
                        await NativeInput.TapKeyAsync(mainAttackKey, 50, ct);
                        await Task.Delay(65, ct);
                        await NativeInput.TapKeyAsync(mainAttackKey, 45, ct);
                        await Task.Delay(45, ct);

                        if (returnCursor)
                            NativeInput.MoveMouseTo(prevCursor.X, prevCursor.Y);

                        AppendLog($"⚔️ [공격키 복귀] 원래 공격 단축키 '{_settings.MainAttackKeyName}' 복귀 완료");
                    }
                }
                finally
                {
                    _isSynthesizingSkillKey = false;
                    _pauseHoldKey = false;
                    if (_settings.EnableKeyHold && !ct.IsCancellationRequested)
                        NativeInput.SendKeyDown(holdKey);

                    _mouseLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static Point ComputeHoverTargetPoint(OcrMatchResult m, MacroSettings settings)
    {
        if (m.ScreenBox.Width > 0 &&
            m.ScreenBox.Height >= 14 &&
            !m.PassName.Contains("겹침") &&
            !(m.IsGold && settings.GoldClickTargetMode == 1))
        {
            // Park cursor tip near the lower interior of the nameplate box so Priston Tale highlights the box
            // while the DirectX triangular cursor hangs below the text strokes (0% text occlusion during 2nd check!)
            int hoverY = Math.Min(m.ScreenBox.Bottom - 3, m.ScreenCenter.Y + Math.Max(3, m.ScreenBox.Height / 5));
            return new Point(m.ScreenCenter.X, hoverY);
        }

        return m.ScreenCenter;
    }

    private async Task RunOcrLeftClickLoopAsync(CancellationToken ct)
    {
        int intervalMs = Math.Clamp(_settings.OcrIntervalMs, 40, 5000);
        int cooldownMs = Math.Clamp(_settings.LeftClickCooldownMs, 50, 5000);
        int holdMs = _settings.MouseClickHoldMs;
        bool returnCursor = _settings.ReturnCursorAfterClick;
        bool preClickVerify = _settings.EnablePreClickVerification;
        Keys holdKey = ParseKeyOrDefault(_settings.HoldKeyName, Keys.A);

        var rejectedCooldownSpots = new List<(Point Spot, long ExpireTick)>();
        double accumMovedX = 0;
        double accumMovedY = 0;
        int chainedMovePickups = 0;
        Rectangle lastCaptureBounds = Rectangle.Empty;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                IntPtr ownHwnd = _ownHandle;
                long nowTick = Environment.TickCount64;
                rejectedCooldownSpots.RemoveAll(x => x.ExpireTick <= nowTick);
                Point[]? activeSkips = rejectedCooldownSpots.Count > 0
                    ? rejectedCooldownSpots.Select(x => x.Spot).ToArray()
                    : null;

                OcrScanReport report = await Task.Run(
                    () => _ocrScanner.ScanScreenAsync(_settings, ownHwnd, collectAllItems: false, buildDiagnosticSnapshot: false, temporarilyExcludedSpots: activeSkips),
                    ct);

                if (ct.IsCancellationRequested)
                    break;

                if (report.CaptureBounds.Width > 0)
                    lastCaptureBounds = report.CaptureBounds;

                if (report.ErrorMessage != null)
                {
                    AppendLog($"⚠️ 스캔 오류: {report.ErrorMessage}");
                    await Task.Delay(1000, ct);
                    continue;
                }

                // If character previously walked away from hunting spot to loot item(s),
                // return to original spot when no more nearby items remain (or after 3 chained pickups)!
                if (chainedMovePickups > 0 && _settings.EnableReturnToOrigin)
                {
                    bool shouldReturnNow = report.Match == null || chainedMovePickups >= 3;
                    if (!shouldReturnNow && report.Match != null && lastCaptureBounds.Width > 0)
                    {
                        var (_, _, nextDist, nextScale) = OriginReturnTracker.ComputeItemGroundVector(
                            lastCaptureBounds,
                            report.Match.ScreenCenter,
                            report.Match.IsGold && _settings.GoldClickTargetMode == 1);
                        if (nextDist > 210.0 * nextScale)
                            shouldReturnNow = true;
                    }

                    if (shouldReturnNow && lastCaptureBounds.Width > 0)
                    {
                        await ExecuteReturnToOriginAsync(lastCaptureBounds, accumMovedX, accumMovedY, holdMs, returnCursor, holdKey, ct);
                        accumMovedX = 0;
                        accumMovedY = 0;
                        chainedMovePickups = 0;

                        if (report.Match == null)
                        {
                            await Task.Delay(intervalMs, ct);
                            continue;
                        }
                        // Re-scan fresh coordinates from the restored origin spot!
                        continue;
                    }
                }

                if (report.Match != null)
                {
                    OcrMatchResult m = report.Match;
                    Point hoverPt = ComputeHoverTargetPoint(m, _settings);
                    bool isDirectCoin = m.IsGold && _settings.GoldClickTargetMode == 1 && !m.PassName.Contains("겹침");
                    var (itemDx, itemDy, itemDistPx, resScale) = OriginReturnTracker.ComputeItemGroundVector(
                        report.CaptureBounds,
                        hoverPt,
                        isDirectCoin);

                    bool trackMoveForReturn = _settings.EnableReturnToOrigin &&
                                              (itemDistPx > _settings.ReturnMinMoveDistancePx * resScale || chainedMovePickups > 0);

                    bool clicked = false;
                    PreClickVerifyReport? verifyReport = null;
                    double stepMovedX = 0, stepMovedY = 0;
                    bool didCharacterMove = false;

                    await _mouseLock.WaitAsync(ct);
                    try
                    {
                        Point prevPos = NativeInput.GetCurrentCursorPosition();

                        if (!preClickVerify)
                        {
                            OriginReturnTracker.PlayfieldTerrainThumb? preThumb = trackMoveForReturn
                                ? OriginReturnTracker.CaptureScreenTerrainThumb(report.CaptureBounds)
                                : null;

                            await NativeInput.MoveAndLeftClickAsync(hoverPt.X, hoverPt.Y, holdMs, returnCursor, ct);
                            clicked = true;

                            if (trackMoveForReturn)
                            {
                                (stepMovedX, stepMovedY, didCharacterMove) = await MeasureWalkToLootDisplacementAsync(
                                    report.CaptureBounds, preThumb, itemDx, itemDy, itemDistPx, resScale, ct);
                            }
                        }
                        else
                        {
                            // Two-Stage Verified Pickup:
                            // 1) Move mouse onto candidate item & wait 80ms for Priston Tale hover highlight
                            // 2) Re-capture & re-check match rate + hovered box BEFORE pressing Left-Click!
                            await NativeInput.HoverMouseAtAsync(hoverPt.X, hoverPt.Y, ct);

                            verifyReport = await Task.Run(
                                () => _ocrScanner.VerifyHoveredTargetBeforeClickAsync(_settings, hoverPt, m, ownHwnd),
                                ct);

                            if (verifyReport.IsVerified && !ct.IsCancellationRequested)
                            {
                                OriginReturnTracker.PlayfieldTerrainThumb? preThumb = trackMoveForReturn
                                    ? OriginReturnTracker.CaptureScreenTerrainThumb(report.CaptureBounds)
                                    : null;

                                await NativeInput.LeftClickAtCurrentCursorAsync(holdMs, returnCursor, prevPos, ct);
                                clicked = true;

                                if (trackMoveForReturn)
                                {
                                    (stepMovedX, stepMovedY, didCharacterMove) = await MeasureWalkToLootDisplacementAsync(
                                        report.CaptureBounds, preThumb, itemDx, itemDy, itemDistPx, resScale, ct);
                                }
                            }
                            else if (returnCursor && !ct.IsCancellationRequested)
                            {
                                NativeInput.MoveMouseTo(prevPos.X, prevPos.Y);
                            }
                        }
                    }
                    finally
                    {
                        _mouseLock.Release();
                    }

                    if (clicked)
                    {
                        if (didCharacterMove)
                        {
                            accumMovedX += stepMovedX;
                            accumMovedY += stepMovedY;
                            chainedMovePickups++;
                        }

                        if (!preClickVerify)
                        {
                            string icon = m.IsGold ? "🪙" : "🖼️";
                            AppendLog($"{icon} [{m.Keyword}] 포착 좌클릭! ({m.MatchedRawText}, {m.PassName}, {report.ElapsedMs}ms) -> ({hoverPt.X}, {hoverPt.Y})");
                        }
                        else if (verifyReport?.VerifiedMatch != null)
                        {
                            OcrMatchResult vm = verifyReport.VerifiedMatch;
                            string icon = vm.IsGold ? "🪙" : "✅";
                            string moveTag = didCharacterMove ? $" | 이동감지({stepMovedX:+0;-0;0},{stepMovedY:+0;-0;0}px)" : "";
                            AppendLog($"{icon} [{vm.Keyword}] 1차({m.MatchedRawText}) → 호버 2차검증({vm.MatchedRawText}, {verifyReport.ElapsedMs}ms) 좌클릭! -> ({hoverPt.X}, {hoverPt.Y}){moveTag}");
                        }

                        if (!didCharacterMove)
                            await Task.Delay(cooldownMs, ct);
                    }
                    else
                    {
                        rejectedCooldownSpots.Add((m.ScreenCenter, Environment.TickCount64 + 450));
                        AppendLog($"🛡️ [클릭 취소] [{m.Keyword}] 마우스 이동 후 2차 검증 미통과 ({verifyReport?.Reason ?? "검증 실패"}) -> ({hoverPt.X}, {hoverPt.Y})");
                        await Task.Delay(Math.Min(60, intervalMs), ct);
                    }
                }
                else
                {
                    await Task.Delay(intervalMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<(double MovedX, double MovedY, bool DidMove)> MeasureWalkToLootDisplacementAsync(
        Rectangle captureBounds,
        OriginReturnTracker.PlayfieldTerrainThumb? preThumb,
        double itemDx,
        double itemDy,
        double itemDistPx,
        double resScale,
        CancellationToken ct)
    {
        double pickupReachPx = 40.0 * resScale;
        double expectedWalkPx = Math.Max(0.0, itemDistPx - pickupReachPx);
        double expectedMoveX = itemDistPx > 1.0 ? itemDx * (expectedWalkPx / itemDistPx) : 0.0;
        double expectedMoveY = itemDistPx > 1.0 ? itemDy * (expectedWalkPx / itemDistPx) : 0.0;
        int extraWaitMs = Math.Clamp((int)Math.Round(_settings.ReturnExtraWaitSec * 1000.0), 100, 3000);

        if (expectedWalkPx > 14.0)
        {
            int estWalkMs = Math.Clamp((int)Math.Round((expectedWalkPx / resScale) * 3.4), 240, 2100);
            int elapsed = 0;
            const int stepMs = 130;

            await Task.Delay(Math.Min(240, estWalkMs), ct);
            elapsed += Math.Min(240, estWalkMs);

            OriginReturnTracker.PlayfieldTerrainThumb? prevPoll = OriginReturnTracker.CaptureScreenTerrainThumb(captureBounds);
            while (elapsed < estWalkMs && !ct.IsCancellationRequested)
            {
                await Task.Delay(stepMs, ct);
                elapsed += stepMs;
                OriginReturnTracker.PlayfieldTerrainThumb? currPoll = OriginReturnTracker.CaptureScreenTerrainThumb(captureBounds);
                if (OriginReturnTracker.HasTerrainMotionSettled(prevPoll, currPoll))
                    break;
                prevPoll = currPoll;
            }
        }

        await Task.Delay(extraWaitMs, ct);

        OriginReturnTracker.PlayfieldTerrainThumb? postThumb = OriginReturnTracker.CaptureScreenTerrainThumb(captureBounds);
        double finalMovedX = expectedMoveX;
        double finalMovedY = expectedMoveY;

        if (OriginReturnTracker.EstimateCharacterDisplacement(
                preThumb,
                postThumb,
                expectedMoveX,
                expectedMoveY,
                maxSearchCells: 26,
                out double measuredX,
                out double measuredY,
                out _))
        {
            finalMovedX = measuredX;
            finalMovedY = measuredY;
        }

        double movedDist = Math.Sqrt(finalMovedX * finalMovedX + finalMovedY * finalMovedY);
        bool didMove = movedDist >= 20.0 * resScale;
        return didMove ? (finalMovedX, finalMovedY, true) : (0.0, 0.0, false);
    }

    private async Task ExecuteReturnToOriginAsync(
        Rectangle captureBounds,
        double totalMovedX,
        double totalMovedY,
        int holdMs,
        bool returnCursor,
        Keys holdKey,
        CancellationToken ct)
    {
        List<Point> returnSteps = OriginReturnTracker.ComputeSafeReturnClickSteps(
            captureBounds,
            totalMovedX,
            totalMovedY,
            _settings.ReturnDistanceRatioPercent);

        if (returnSteps.Count == 0)
            return;

        double resScale = Math.Clamp(captureBounds.Width / 1024.0, 0.65, 3.5);
        Point charCenter = OriginReturnTracker.GetCharacterScreenCenter(captureBounds);

        await _mouseLock.WaitAsync(ct);
        try
        {
            // Temporarily release 'A' so ground trash item nameplates disappear during the walk-back ground click!
            _pauseHoldKey = true;
            if (_settings.EnableKeyHold)
                NativeInput.SendKeyUp(holdKey);

            await Task.Delay(55, ct);
            Point prevCursor = NativeInput.GetCurrentCursorPosition();

            foreach (Point stepPt in returnSteps)
            {
                if (ct.IsCancellationRequested)
                    break;

                NativeInput.MoveMouseTo(stepPt.X - 2, stepPt.Y);
                await Task.Delay(15, ct);
                NativeInput.MoveMouseTo(stepPt.X, stepPt.Y);
                await Task.Delay(30, ct);
                await NativeInput.LeftClickAtCurrentCursorAsync(holdMs, returnCursor: false, prevCursor, ct);

                double stepDist = Math.Sqrt(
                    (stepPt.X - charCenter.X) * (stepPt.X - charCenter.X) +
                    (stepPt.Y - charCenter.Y) * (stepPt.Y - charCenter.Y));
                int walkBackWaitMs = Math.Clamp((int)Math.Round((stepDist / resScale) * 3.2) + 180, 300, 1800);

                AppendLog($"↩️ [원위치 복귀] 아이템 이동 습득 완료 → 원래 사냥 위치({stepPt.X}, {stepPt.Y})로 복귀 이동 중...");
                await Task.Delay(walkBackWaitMs, ct);
            }

            if (returnCursor && !ct.IsCancellationRequested)
                NativeInput.MoveMouseTo(prevCursor.X, prevCursor.Y);
        }
        finally
        {
            _pauseHoldKey = false;
            if (_settings.EnableKeyHold && !ct.IsCancellationRequested)
                NativeInput.SendKeyDown(holdKey);

            _mouseLock.Release();
        }
    }

    private async Task RunOcrDiagnosticTestAsync()
    {
        if (_isTestingOcr || _isRunning) return;
        _isTestingOcr = true;
        _btnTestOcr.Enabled = false;
        bool temporarilyHidden = false;
        bool sentHoldKey = false;
        Keys holdKey = ParseKeyOrDefault(_settings.HoldKeyName, Keys.A);

        try
        {
            SyncControlsToSettings();
            UpdateRegionLabel();

            IntPtr ownHwnd = _ownHandle;
            Rectangle targetRect = OcrScanner.ResolveCaptureBounds(_settings, ownHwnd, out _, out string sourceDesc);
            Point targetCenter = new(targetRect.Left + targetRect.Width / 2, targetRect.Top + targetRect.Height / 2);

            // On single-screen 1024x768 laptops, clicking [🔍 화면 테스트] puts PT_Macro right over the game!
            // Temporarily hide PT_Macro for 150ms so we test the actual unobstructed game screen underneath!
            Rectangle overlap = Rectangle.Intersect(Bounds, targetRect);
            if (Visible && WindowState != FormWindowState.Minimized &&
                (NativeInput.IsPointCoveredByOwnWindow(ownHwnd, targetCenter) ||
                 (overlap.Width * overlap.Height) > (targetRect.Width * targetRect.Height) / 3))
            {
                temporarilyHidden = true;
                Opacity = 0.0;
                await Task.Delay(90);
            }

            if (_settings.EnableKeyHold)
            {
                sentHoldKey = true;
                NativeInput.SendKeyDown(holdKey);
                await Task.Delay(80);
            }

            AppendLog($"🔍 화면 포착 테스트 중... [{sourceDesc}] (모든 해상도·글꼴 자동 탐색, 클릭 안 함)");
            OcrScanReport report = await Task.Run(
                () => _ocrScanner.ScanScreenAsync(
                    _settings,
                    temporarilyHidden ? IntPtr.Zero : ownHwnd,
                    collectAllItems: true,
                    buildDiagnosticSnapshot: true));

            if (sentHoldKey)
            {
                NativeInput.SendKeyUp(holdKey);
                sentHoldKey = false;
            }
            if (temporarilyHidden)
            {
                Opacity = 1.0;
                temporarilyHidden = false;
            }

            if (report.DiagnosticSnapshot != null)
            {
                Image? old = _picPreview.Image;
                _picPreview.Image = report.DiagnosticSnapshot;
                old?.Dispose();
                _lblPreviewTitle.Text = $"캡처 결과 ({report.CaptureBounds.Width}x{report.CaptureBounds.Height})";
            }

            if (report.ErrorMessage != null)
            {
                AppendLog($"❌ 테스트 실패: {report.ErrorMessage}");
                return;
            }

            if (report.Match != null)
            {
                var m = report.Match;
                AppendLog($"✅ 포착 성공! 최우선 클릭 예정: [{m.Keyword}] ({m.MatchedRawText}, {m.PassName}) -> ({m.ScreenCenter.X}, {m.ScreenCenter.Y}) [{report.ElapsedMs}ms]");
            }
            else
            {
                AppendLog($"ℹ️ 현재 화면에서 체크된 습득 대상이 발견되지 않았습니다. (미리보기 박스에 캡처된 게임 화면과 'A'키 아이템 이름표 표시 여부를 확인해주세요) [{report.ElapsedMs}ms]");
            }

            if (report.DetectedItems.Count > 0)
            {
                string preview = string.Join(", ",
                    report.DetectedItems.Take(20)
                        .Select(i => $"{i.Text}@({i.ScreenCenter.X},{i.ScreenCenter.Y})"));
                string suffix = report.DetectedItems.Count > 20 ? $" 외 {report.DetectedItems.Count - 20}개" : "";
                AppendLog($"   포착된 전체 대상: {preview}{suffix}");
            }
        }
        finally
        {
            if (sentHoldKey)
                NativeInput.SendKeyUp(holdKey);
            if (temporarilyHidden)
                Opacity = 1.0;

            _isTestingOcr = false;
            if (!_isRunning)
                _btnTestOcr.Enabled = true;
        }
    }

    private void UpdateRightClickCountdown(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateRightClickCountdown(text));
            return;
        }
        _lblNextRightClick.Text = text;
    }

    private void AppendLog(string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(message));
            return;
        }

        string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        if (_txtLog.TextLength > 24000)
        {
            _txtLog.Text = _txtLog.Text[^12000..];
        }
        _txtLog.AppendText(line);
    }

    private static bool IsRunningAsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void UpdateAdminButtonState()
    {
        if (IsRunningAsAdministrator())
        {
            _btnAdmin.Text = "🛡️ 관리자 권한 실행 중";
            _btnAdmin.BackColor = Color.FromArgb(107, 114, 128);
            _btnAdmin.Enabled = false;
        }
    }

    private void RestartAsAdministrator()
    {
        if (IsRunningAsAdministrator()) return;

        try
        {
            SyncControlsToSettings();
            _settings.Save();

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return;

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            Close();
        }
        catch (Exception ex)
        {
            AppendLog($"⚠️ 관리자 권한 실행 취소됨: {ex.Message}");
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _hotkeyTimer.Stop();
        if (IsHandleCreated)
        {
            NativeInput.UnregisterHotKey(Handle, HOTKEY_ID_TOGGLE);
            NativeInput.UnregisterHotKey(Handle, HOTKEY_ID_STOP);
            NativeInput.UnregisterHotKey(Handle, HOTKEY_ID_TEST);
        }
        if (_isRunning)
        {
            StopMacro("프로그램 종료");
        }
        SyncControlsToSettings();
        _settings.Save();
        ClearPreviewImage();
        _ocrScanner.Dispose();
        base.OnFormClosing(e);
    }
}
