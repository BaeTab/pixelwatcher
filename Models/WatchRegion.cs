using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PixelWatch.Models;

/// <summary>
/// UI/런타임용 감시 영역 항목. 이름·활성여부·좌표 + <b>영역별 감지 옵션</b> +
/// 실시간 미리보기/변화율. 저장은 <see cref="WatchRegionData"/> DTO로 변환한다.
/// </summary>
public sealed partial class WatchRegion : ObservableObject
{
    [ObservableProperty] private string _name = "영역";
    [ObservableProperty] private bool _enabled = true;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(CoordText))] private int _x;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CoordText))] private int _y;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CoordText))] private int _width;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CoordText))] private int _height;

    // ---- 영역별 감지 옵션 ----
    [ObservableProperty] private int _intervalMs = 800;
    [ObservableProperty] private double _sensitivityPercent = 1.0;
    [ObservableProperty] private int _pixelThreshold = 30;
    [ObservableProperty] private int _cooldownSeconds = 15;
    [ObservableProperty] private int _confirmFrames = 2;
    [ObservableProperty] private bool _sendScreenshot = true;

    /// <summary>알림 키워드(쉼표/공백 구분). 비어 있으면 모든 변화 알림, 지정 시 OCR로 해당 단어가 보일 때만 알림.</summary>
    [ObservableProperty] private string _keywords = "";

    // ---- 런타임 표시용(저장 안 함) ----
    [ObservableProperty] private BitmapSource? _preview;
    [ObservableProperty] private string _lastChangeText = "-";

    /// <summary>
    /// 모니터 전원 off·해제 등으로 이 영역이 현재 화면 밖에 있는 상태.
    /// true인 동안에는 캡처/비교를 건너뛴다(검은 화면 오탐 방지). 저장하지 않는다.
    /// </summary>
    [ObservableProperty] private bool _isOffScreen;

    public string CoordText => $"X:{X}  Y:{Y}  W:{Width}  H:{Height}";

    public CaptureRegion ToRegion() => new(X, Y, Width, Height);

    /// <summary>키워드 목록(공백/쉼표 구분, 빈 항목 제거).</summary>
    public string[] KeywordList() => string.IsNullOrWhiteSpace(Keywords)
        ? Array.Empty<string>()
        : Keywords.Split(new[] { ',', ' ', '\n', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static WatchRegion From(string name, CaptureRegion r, AppSettings? defaults = null) => new()
    {
        Name = name,
        X = r.X,
        Y = r.Y,
        Width = r.Width,
        Height = r.Height,
        IntervalMs = defaults?.IntervalMs ?? 800,
        SensitivityPercent = defaults?.SensitivityPercent ?? 1.0,
        PixelThreshold = defaults?.PixelThreshold ?? 30,
        CooldownSeconds = defaults?.CooldownSeconds ?? 15,
        ConfirmFrames = defaults?.ConfirmFrames ?? 2,
        SendScreenshot = defaults?.SendScreenshot ?? true,
    };

    public static WatchRegion FromData(WatchRegionData d) => new()
    {
        Name = d.Name,
        Enabled = d.Enabled,
        X = d.X,
        Y = d.Y,
        Width = d.Width,
        Height = d.Height,
        IntervalMs = d.IntervalMs,
        SensitivityPercent = d.SensitivityPercent,
        PixelThreshold = d.PixelThreshold,
        CooldownSeconds = d.CooldownSeconds,
        ConfirmFrames = d.ConfirmFrames,
        SendScreenshot = d.SendScreenshot,
        Keywords = d.Keywords,
    };

    public WatchRegionData ToData() => new()
    {
        Name = Name,
        Enabled = Enabled,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        IntervalMs = IntervalMs,
        SensitivityPercent = SensitivityPercent,
        PixelThreshold = PixelThreshold,
        CooldownSeconds = CooldownSeconds,
        ConfirmFrames = ConfirmFrames,
        SendScreenshot = SendScreenshot,
        Keywords = Keywords,
    };
}

/// <summary>settings.json 직렬화용 순수 DTO.</summary>
public sealed class WatchRegionData
{
    public string Name { get; set; } = "영역";
    public bool Enabled { get; set; } = true;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public int IntervalMs { get; set; } = 800;
    public double SensitivityPercent { get; set; } = 1.0;
    public int PixelThreshold { get; set; } = 30;
    public int CooldownSeconds { get; set; } = 15;
    public int ConfirmFrames { get; set; } = 2;
    public bool SendScreenshot { get; set; } = true;
    public string Keywords { get; set; } = "";
}
