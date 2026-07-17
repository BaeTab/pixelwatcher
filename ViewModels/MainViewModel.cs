using System.Collections.ObjectModel;
using System.Drawing;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PixelWatch.Helpers;
using PixelWatch.Models;
using PixelWatch.Services;
using PixelWatch.Views;

namespace PixelWatch.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ScreenCaptureService _capture = new();
    private readonly ChangeDetector _detector = new();
    private readonly TelegramService _telegram = new();
    private readonly KeepAwakeService _keepAwakeService = new();
    private readonly AppSettings _settings;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private CaptureRegion _region;

    public MainViewModel()
    {
        _settings = AppSettings.Load();

        // 봇 토큰/Chat ID는 소스에 하드코딩하지 않는다.
        // 로컬 설정(%AppData%\PixelWatch\settings.json)에서만 불러온다.
        BotToken = _settings.BotToken;
        ChatId = _settings.ChatId;
        IntervalMs = _settings.IntervalMs;
        SensitivityPercent = _settings.SensitivityPercent;
        PixelThreshold = _settings.PixelThreshold;
        CooldownSeconds = _settings.CooldownSeconds;
        ConfirmFrames = _settings.ConfirmFrames;
        SendScreenshot = _settings.SendScreenshot;
        KeepAwake = _settings.KeepAwake;

        _region = _settings.ToRegion();
        RegionDisplay = _region.ToString();

        Log("PixelWatch 준비 완료. 감시 영역을 지정하세요.");
    }

    // ---------------- 바인딩 속성 ----------------
    [ObservableProperty] private string _botToken = "";
    [ObservableProperty] private string _chatId = "";
    [ObservableProperty] private int _intervalMs;
    [ObservableProperty] private double _sensitivityPercent;
    [ObservableProperty] private int _pixelThreshold;
    [ObservableProperty] private int _cooldownSeconds;
    [ObservableProperty] private int _confirmFrames;
    [ObservableProperty] private bool _sendScreenshot;
    [ObservableProperty] private bool _keepAwake;

    [ObservableProperty] private string _regionDisplay = "(미지정)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isMonitoring;

    [ObservableProperty] private BitmapSource? _previewImage;
    [ObservableProperty] private string _lastChangeText = "-";

    public string StatusText => IsMonitoring ? "● 감시 중" : "■ 정지됨";

    public ObservableCollection<string> Logs { get; } = new();

    // ---------------- 명령 ----------------
    [RelayCommand]
    private void SelectRegion()
    {
        try
        {
            using var form = new RegionSelectorForm();
            if (form.ShowDialog() == System.Windows.Forms.DialogResult.OK && form.SelectedRegion.IsValid)
            {
                _region = form.SelectedRegion;
                RegionDisplay = _region.ToString();
                Log($"영역 지정됨 → {_region}");
                UpdatePreview();
            }
        }
        catch (Exception ex)
        {
            Log($"영역 선택 오류: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ToggleMonitor()
    {
        if (IsMonitoring)
            await StopAsync();
        else
            Start();
    }

    [RelayCommand]
    private async Task DetectChatId()
    {
        Log("Chat ID 자동 감지 중... (텔레그램에서 봇에게 /start 를 먼저 보내세요)");
        var (ok, chatId, msg) = await _telegram.DetectChatIdAsync(BotToken.Trim());
        if (ok)
        {
            ChatId = chatId;
            Log($"Chat ID 감지 성공: {chatId}");
        }
        else
        {
            Log($"Chat ID 감지 실패: {msg}");
        }
    }

    [RelayCommand]
    private async Task TestNotify()
    {
        Log("테스트 알림 전송 중...");
        var (ok, msg) = await _telegram.SendMessageAsync(
            BotToken.Trim(), ChatId.Trim(),
            $"✅ PixelWatch 테스트 알림 ({DateTime.Now:HH:mm:ss})");
        Log(ok ? "테스트 알림 전송 성공" : $"테스트 알림 실패: {msg}");
    }

    [RelayCommand]
    private void ClearLog() => Logs.Clear();

    // ---------------- 감시 루프 ----------------
    private void Start()
    {
        if (!_region.IsValid)
        {
            Log("먼저 감시 영역을 지정하세요.");
            return;
        }

        PersistSettings();

        if (KeepAwake)
        {
            _keepAwakeService.Prevent();
            Log("절전/화면 꺼짐 방지 활성화.");
        }

        _cts = new CancellationTokenSource();
        IsMonitoring = true;
        Log($"감시 시작 (간격 {IntervalMs}ms · 감도 {SensitivityPercent:0.##}% · 픽셀임계 {PixelThreshold} · 확인 {ConfirmFrames}프레임).");
        _loopTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
    }

    private async Task StopAsync()
    {
        try
        {
            _cts?.Cancel();
            if (_loopTask is not null)
                await _loopTask;
        }
        catch { /* 취소 예외 무시 */ }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _keepAwakeService.Reset();
            IsMonitoring = false;
            Log("감시 정지.");
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        Bitmap? prev = null;         // 직전 프레임 (현재 화면이 '움직이는 중'인지 판단)
        Bitmap? baseline = null;     // 기준 프레임 (마지막으로 안정된/알림 보낸 상태)
        int stableStreak = 0;        // 기준과 다르면서 '정지' 상태가 연속된 횟수
        DateTime lastNotify = DateTime.MinValue;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int interval = Math.Max(100, IntervalMs);
                int pixelTh = Math.Clamp(PixelThreshold, 0, 255);
                double triggerRatio = Math.Max(0.0, SensitivityPercent) / 100.0;
                int confirm = Math.Max(1, ConfirmFrames);
                // '정지'로 볼 프레임간 변화 임계값. 트리거의 절반 이하이면 화면이 멈춘 것으로 본다.
                double settleRatio = triggerRatio * 0.5;

                Bitmap? current = _capture.Capture(_region);
                if (current is null)
                {
                    Ui(() => Log("화면 캡처 실패 (영역 확인 필요)."));
                    await Task.Delay(interval, ct);
                    continue;
                }

                if (baseline is null)
                {
                    // 첫 프레임: 기준으로 삼고 미리보기만 갱신
                    baseline = (Bitmap)current.Clone();
                    UpdatePreviewFrom(current);
                    prev?.Dispose();
                    prev = current;
                    await Task.Delay(interval, ct);
                    continue;
                }

                double dBase = _detector.Compare(baseline, current, pixelTh).ChangedRatio;
                double dPrev = prev is null ? 0.0 : _detector.Compare(prev, current, pixelTh).ChangedRatio;
                double pct = dBase * 100.0;
                Ui(() => LastChangeText = $"{pct:0.00}% 변화");

                bool changed = triggerRatio > 0 && dBase >= triggerRatio;   // 기준과 의미있게 다름
                bool settled = dPrev <= settleRatio;                        // 지금 화면이 정지 상태(커서 이동 등 아님)

                if (changed && settled)
                {
                    // 변화가 '정지된 상태로' 연속 유지될 때만 카운트 → 순간적 변화 무시
                    stableStreak++;
                    if (stableStreak >= confirm)
                    {
                        bool cooled = (DateTime.Now - lastNotify).TotalSeconds >= Math.Max(0, CooldownSeconds);
                        if (cooled)
                        {
                            lastNotify = DateTime.Now;
                            await NotifyChangeAsync(current, pct, ct);
                        }
                        // 알림 여부와 무관하게 새 상태를 기준으로 채택(반복 알림 방지)
                        baseline.Dispose();
                        baseline = (Bitmap)current.Clone();
                        stableStreak = 0;
                    }
                }
                else
                {
                    // 기준으로 복귀(일시적 변화가 사라짐) 또는 아직 움직이는 중 → 확정 보류
                    stableStreak = 0;
                }

                UpdatePreviewFrom(current);
                prev?.Dispose();
                prev = current;

                await Task.Delay(interval, ct);
            }
        }
        catch (OperationCanceledException) { /* 정상 종료 */ }
        catch (Exception ex)
        {
            Ui(() => Log($"감시 루프 오류: {ex.Message}"));
        }
        finally
        {
            prev?.Dispose();
            baseline?.Dispose();
        }
    }

    private async Task NotifyChangeAsync(Bitmap frame, double pct, CancellationToken ct)
    {
        string token = BotToken.Trim();
        string chat = ChatId.Trim();
        string caption = $"🔔 화면 변화 감지 ({pct:0.0}%)\n영역 {_region}\n{DateTime.Now:yyyy-MM-dd HH:mm:ss}";

        Ui(() => Log($"변화 감지 {pct:0.0}% → 텔레그램 전송"));

        (bool ok, string msg) result;
        if (SendScreenshot)
        {
            byte[] png = ImageHelper.ToPngBytes(frame);
            result = await _telegram.SendPhotoAsync(token, chat, png, caption, ct);
        }
        else
        {
            result = await _telegram.SendMessageAsync(token, chat, caption, ct);
        }

        Ui(() => Log(result.ok ? "텔레그램 전송 성공" : $"텔레그램 전송 실패: {result.msg}"));
    }

    // ---------------- 미리보기 ----------------
    private void UpdatePreview()
    {
        var bmp = _capture.Capture(_region);
        if (bmp is null) return;
        using (bmp)
        {
            var src = ImageHelper.ToBitmapSource(bmp);
            Ui(() => PreviewImage = src);
        }
    }

    private void UpdatePreviewFrom(Bitmap frame)
    {
        var src = ImageHelper.ToBitmapSource(frame);
        Ui(() => PreviewImage = src);
    }

    // ---------------- 유틸 ----------------
    public void PersistSettings()
    {
        _settings.BotToken = BotToken.Trim();
        _settings.ChatId = ChatId.Trim();
        _settings.IntervalMs = IntervalMs;
        _settings.SensitivityPercent = SensitivityPercent;
        _settings.PixelThreshold = PixelThreshold;
        _settings.CooldownSeconds = CooldownSeconds;
        _settings.ConfirmFrames = ConfirmFrames;
        _settings.SendScreenshot = SendScreenshot;
        _settings.KeepAwake = KeepAwake;
        _settings.ApplyRegion(_region);
        _settings.Save();
    }

    public async Task ShutdownAsync()
    {
        if (IsMonitoring) await StopAsync();
        _keepAwakeService.Reset();
        PersistSettings();
    }

    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Logs.Insert(0, line);
        while (Logs.Count > 500) Logs.RemoveAt(Logs.Count - 1);
    }

    private static void Ui(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }
}
