using System.IO;
using System.Text.Json;

namespace PixelWatch.Models;

/// <summary>
/// 사용자 설정. %AppData%\PixelWatch\settings.json 에 저장/복원한다.
/// </summary>
public sealed class AppSettings
{
    public string BotToken { get; set; } = "";
    public string ChatId { get; set; } = "";

    public int IntervalMs { get; set; } = 800;
    public double SensitivityPercent { get; set; } = 1.0;
    public int PixelThreshold { get; set; } = 30;
    public int CooldownSeconds { get; set; } = 15;

    /// <summary>
    /// 변화가 "기준과 다르면서 정지 상태"로 연속 유지되어야 하는 프레임 수.
    /// 값이 클수록 커서 통과 같은 순간적 변화를 무시한다.
    /// </summary>
    public int ConfirmFrames { get; set; } = 2;

    /// <summary>변화 시 Windows 토스트(트레이 알림) 표시 여부.</summary>
    public bool ToastEnabled { get; set; } = true;

    /// <summary>텔레그램 원격 명령 수신(예: /shot 전체화면) 사용 여부.</summary>
    public bool CommandReceiving { get; set; } = false;

    /// <summary>다중 감시 영역 목록.</summary>
    public List<WatchRegionData> Regions { get; set; } = new();
    public bool SendScreenshot { get; set; } = true;
    public bool KeepAwake { get; set; } = true;

    public int RegionX { get; set; }
    public int RegionY { get; set; }
    public int RegionWidth { get; set; }
    public int RegionHeight { get; set; }

    public CaptureRegion ToRegion() => new(RegionX, RegionY, RegionWidth, RegionHeight);

    public void ApplyRegion(CaptureRegion r)
    {
        RegionX = r.X;
        RegionY = r.Y;
        RegionWidth = r.Width;
        RegionHeight = r.Height;
    }

    // ----- 영속화 -----
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string SettingsPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PixelWatch");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            var path = SettingsPath;
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var s = JsonSerializer.Deserialize<AppSettings>(json);
                if (s is not null) return s;
            }
        }
        catch
        {
            // 손상된 설정 파일은 무시하고 기본값 사용
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch
        {
            // 저장 실패는 치명적이지 않으므로 무시
        }
    }
}
