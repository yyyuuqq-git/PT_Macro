using System.Text.Json;

namespace PT_Macro;

public sealed class BuffSkillSlot
{
    public bool Enabled { get; set; } = false;
    public string KeyName { get; set; } = "F2";
    public double IntervalSec { get; set; } = 180.0;
}

public sealed class MacroSettings
{
    // 1. Key Hold Settings
    public bool EnableKeyHold { get; set; } = true;
    public string HoldKeyName { get; set; } = "A";
    public int HoldMode { get; set; } = 0;
    public int HoldRefreshMs { get; set; } = 25;

    // 2. Random Right-Click Settings
    public bool EnableRightClick { get; set; } = true;
    public double RightClickMinSec { get; set; } = 3.0;
    public double RightClickMaxSec { get; set; } = 10.0;
    public int MouseClickHoldMs { get; set; } = 60;

    // 2-B. Periodic Buff Skill Cast & Attack Key Restore Settings
    public bool EnableAutoBuff { get; set; } = false;
    public string MainAttackKeyName { get; set; } = "F1";
    public double BuffCastDelaySec { get; set; } = 1.3;
    public bool CastBuffsOnStart { get; set; } = true;
    public List<BuffSkillSlot> BuffSlots { get; set; } = new();

    // 3. Image Template & OCR Left-Click Settings
    public bool EnableOcrLeftClick { get; set; } = true;

    /// <summary>
    /// 0 = 등록된 이미지만 포착 (6개 이미지 전용 - 초고속·권장)
    /// 1 = 등록된 이미지 + 글자(OCR) 함께 사용
    /// 2 = 글자 인식(OCR)만 사용
    /// </summary>
    public int DetectionStrategy { get; set; } = 0;

    public int ImageMatchThresholdPercent { get; set; } = 88;
    public bool ShowBackgroundRemovedPreview { get; set; } = true;
    public List<ImageTemplateEntry> ImageTemplates { get; set; } = new();

    public string TargetKeywords { get; set; } = "마력 얼음, 이데타스 조각, 기력약(특)";
    public bool AllowPartialMatch { get; set; } = true;

    public bool EnableGoldCoinPickup { get; set; } = true;
    public int GoldClickTargetMode { get; set; } = 0;

    public int OcrIntervalMs { get; set; } = 120;
    public int LeftClickCooldownMs { get; set; } = 180;
    public double UpscaleFactor { get; set; } = 2.5;
    public int PreprocessMode { get; set; } = 0;
    public bool EnablePreClickVerification { get; set; } = true;
    public bool ReturnCursorAfterClick { get; set; } = false;

    // Return-to-Origin After Moving for Item Pickup
    public bool EnableReturnToOrigin { get; set; } = true;
    public int ReturnMinMoveDistancePx { get; set; } = 75;
    public int ReturnDistanceRatioPercent { get; set; } = 100;
    public double ReturnExtraWaitSec { get; set; } = 0.3;

    // Capture Region
    public bool AutoTrackGameWindow { get; set; } = true;
    public bool UseCustomRegion { get; set; } = false;
    public int RegionX { get; set; } = 0;
    public int RegionY { get; set; } = 0;
    public int RegionWidth { get; set; } = 1920;
    public int RegionHeight { get; set; } = 1080;

    // 4. Global Hotkeys
    public string ToggleHotkey { get; set; } = "F8";
    public string EmergencyStopHotkey { get; set; } = "F9";
    public string TestOcrHotkey { get; set; } = "F7";

    public static string ExeDirectory
    {
        get
        {
            string? procPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(procPath) &&
                !string.Equals(Path.GetFileNameWithoutExtension(procPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(procPath);
                if (!string.IsNullOrEmpty(dir))
                    return dir;
            }
            return AppContext.BaseDirectory;
        }
    }

    public static string AppStorageDirectory
    {
        get
        {
            string exeDir = ExeDirectory;
            if (!exeDir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase) &&
                !exeDir.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase) &&
                !exeDir.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase))
            {
                return exeDir;
            }

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PT_Macro");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SettingsFilePath =>
        Path.Combine(AppStorageDirectory, "settings.json");

    public string[] GetParsedKeywords()
    {
        if (string.IsNullOrWhiteSpace(TargetKeywords))
            return Array.Empty<string>();

        return TargetKeywords
            .Split(new[] { ',', ';', '/', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct()
            .ToArray();
    }

    public void EnsureDefaultTemplatesPopulated()
    {
        if (ImageTemplates == null || ImageTemplates.Count == 0)
        {
            ImageTemplates = ImageTemplateMatcher.CreateDefaultSixEntries();
        }

        BuffSlots ??= new List<BuffSkillSlot>();
        string[] defaultBuffKeys = { "F2", "F3", "F4", "F5" };
        double[] defaultIntervals = { 180.0, 180.0, 300.0, 300.0 };
        while (BuffSlots.Count < 4)
        {
            int idx = BuffSlots.Count;
            BuffSlots.Add(new BuffSkillSlot
            {
                Enabled = idx == 0,
                KeyName = defaultBuffKeys[idx],
                IntervalSec = defaultIntervals[idx]
            });
        }
    }

    public static MacroSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<MacroSettings>(json);
                if (loaded != null)
                {
                    loaded.EnsureDefaultTemplatesPopulated();
                    return loaded;
                }
            }
        }
        catch
        {
        }

        var fresh = new MacroSettings();
        fresh.EnsureDefaultTemplatesPopulated();
        return fresh;
    }

    public void Save()
    {
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(this, options);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
        }
    }
}
