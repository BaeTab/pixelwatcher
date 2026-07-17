using System.Collections.ObjectModel;
using System.Drawing;
using System.Reflection;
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
    private readonly UpdateService _updateService = new();
    private readonly OcrService _ocr = new();
    private readonly AppSettings _settings;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    // 영역 선택 오버레이가 감시 화면을 가려 오탐되는 것을 막기 위한 일시정지/재기준 플래그
    private volatile bool _monitorPaused;
    private volatile bool _rebaseline;

    private CancellationTokenSource? _cmdCts;
    private Task? _cmdTask;
    private long _cmdOffset;
    private string _lastSeenChatId = "";

    private bool _ready;

    /// <summary>변화/업데이트 시 Windows 토스트를 띄워달라고 View에 요청.</summary>
    public event Action<string, string>? ToastRequested;

    /// <summary>업데이트 발견 시 View에 확인 대화상자를 요청.</summary>
    public event Action<UpdateService.UpdateInfo>? UpdateAvailable;

    public MainViewModel()
    {
        _settings = AppSettings.Load();

        // 봇 토큰/Chat ID는 소스에 하드코딩하지 않고 로컬 설정에서만 불러온다.
        BotToken = _settings.BotToken;
        ChatId = _settings.ChatId;
        KeepAwake = _settings.KeepAwake;
        ToastEnabled = _settings.ToastEnabled;
        CommandReceiving = _settings.CommandReceiving;

        // 저장된 영역 로드 + 구버전 단일 영역 마이그레이션
        foreach (var d in _settings.Regions)
            Regions.Add(WatchRegion.FromData(d));
        if (Regions.Count == 0 && _settings.RegionWidth > 0)
            Regions.Add(WatchRegion.From("영역 1", _settings.ToRegion(), _settings));

        Log("PixelWatch 준비 완료. '＋ 영역 추가'로 감시할 영역을 지정하세요.");
    }

    /// <summary>창 로드 후 호출: 명령 수신/자동 업데이트 확인 시작.</summary>
    public void OnLoaded()
    {
        _ready = true;
        if (CommandReceiving) StartCommandLoop();
        _ = AutoCheckUpdateAsync();
    }

    // ---------------- 전역 바인딩 속성 ----------------
    [ObservableProperty] private string _botToken = "";
    [ObservableProperty] private string _chatId = "";
    [ObservableProperty] private bool _keepAwake;
    [ObservableProperty] private bool _toastEnabled;
    [ObservableProperty] private bool _commandReceiving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isMonitoring;

    public string StatusText => IsMonitoring ? "● 감시 중" : "■ 정지됨";

    public string CurrentVersion =>
        (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0)).ToString(3);

    public ObservableCollection<WatchRegion> Regions { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();

    // ---------------- 영역 명령 ----------------
    [RelayCommand]
    private void AddRegion()
    {
        // 선택 오버레이가 감시 영역을 어둡게 덮어 오탐되는 것을 막기 위해 감시를 잠시 멈춘다.
        _monitorPaused = true;
        try
        {
            using var form = new RegionSelectorForm();
            if (form.ShowDialog() == System.Windows.Forms.DialogResult.OK && form.SelectedRegion.IsValid)
            {
                var wr = WatchRegion.From($"영역 {Regions.Count + 1}", form.SelectedRegion, _settings);
                Regions.Add(wr);
                Log($"영역 추가됨 → {wr.Name} ({wr.CoordText})");

                var bmp = _capture.Capture(wr.ToRegion());
                if (bmp is not null)
                    using (bmp) wr.Preview = ImageHelper.ToBitmapSource(bmp);
            }
        }
        catch (Exception ex)
        {
            Log($"영역 추가 오류: {ex.Message}");
        }
        finally
        {
            // 오버레이가 화면에서 완전히 사라진 뒤, 기준 프레임을 새로 잡으며 감시 재개
            _ = ResumeMonitoringAsync();
        }
    }

    private async Task ResumeMonitoringAsync()
    {
        await Task.Delay(400);   // 오버레이가 완전히 닫힐 여유
        _rebaseline = true;      // 재개 직후 첫 프레임을 새 기준으로 삼아 오탐 방지
        _monitorPaused = false;
    }

    [RelayCommand]
    private void RemoveRegion(WatchRegion? region)
    {
        if (region is null) return;
        Regions.Remove(region);
        Log($"영역 삭제됨 → {region.Name}");
    }

    // ---------------- 텔레그램 명령 ----------------
    [RelayCommand]
    private async Task DetectChatId()
    {
        // 명령 수신 중이면 getUpdates 충돌(409)을 피하려고 캐시된 값을 사용
        if (CommandReceiving)
        {
            if (!string.IsNullOrEmpty(_lastSeenChatId))
            {
                ChatId = _lastSeenChatId;
                Log($"Chat ID 감지(명령 수신 중): {_lastSeenChatId}");
            }
            else
            {
                Log("명령 수신 중 — 봇에게 아무 메시지나 보내면 Chat ID가 자동 입력됩니다.");
            }
            return;
        }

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

    // ---------------- 감시 시작/정지 ----------------
    [RelayCommand]
    private async Task ToggleMonitor()
    {
        if (IsMonitoring) await StopAsync();
        else Start();
    }

    private void Start()
    {
        if (!Regions.Any(r => r.Enabled && r.ToRegion().IsValid))
        {
            Log("먼저 '＋ 영역 추가'로 감시할 영역을 하나 이상 지정하세요.");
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
        int active = Regions.Count(r => r.Enabled);
        Log($"감시 시작 — 활성 영역 {active}개 (영역별 옵션 적용).");

        // 키워드를 쓰는 영역이 있으면 OCR 언어를 알려 준다(한국어팩 미설치 조기 발견용).
        if (Regions.Any(r => r.Enabled && r.KeywordList().Length > 0))
            Log(_ocr.Available
                ? $"OCR 준비됨 — 인식 언어: {_ocr.EngineLanguage}"
                : "OCR 언어팩 미설치 — 키워드 필터 없이 모든 변화를 알립니다.");
        _loopTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
    }

    private async Task StopAsync()
    {
        try
        {
            _cts?.Cancel();
            if (_loopTask is not null) await _loopTask;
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

    /// <summary>영역별 런타임 상태(기준/직전 프레임, 연속 카운트, 다음 캡처 시각, 마지막 알림 시각).</summary>
    private sealed class RegionRuntime
    {
        public Bitmap? Baseline;
        public Bitmap? Prev;
        public int Streak;
        public DateTime NextDue = DateTime.MinValue;
        public DateTime LastNotify = DateTime.MinValue;
        public void Dispose() { Baseline?.Dispose(); Prev?.Dispose(); }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        var runtimes = new Dictionary<WatchRegion, RegionRuntime>();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // 영역 선택 오버레이가 떠 있는 동안은 캡처/비교를 멈춘다(오탐 방지).
                if (_monitorPaused)
                {
                    await Task.Delay(200, ct);
                    continue;
                }

                // 재개 직후: 모든 영역의 기준 프레임을 새로 잡는다.
                if (_rebaseline)
                {
                    foreach (var rt in runtimes.Values) rt.Dispose();
                    runtimes.Clear();
                    _rebaseline = false;
                }

                var regions = SnapshotEnabledRegions();

                // 제거/비활성된 영역의 런타임 정리
                foreach (var key in runtimes.Keys.Where(k => !regions.Contains(k)).ToList())
                {
                    runtimes[key].Dispose();
                    runtimes.Remove(key);
                }

                DateTime now = DateTime.Now;
                int minInterval = regions.Count > 0
                    ? regions.Min(r => Math.Max(100, r.IntervalMs))
                    : 500;

                foreach (var region in regions)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!runtimes.TryGetValue(region, out var rt))
                    {
                        rt = new RegionRuntime();
                        runtimes[region] = rt;
                    }

                    if (now < rt.NextDue) continue;   // 이 영역의 다음 캡처 시각 전이면 건너뜀
                    rt.NextDue = now.AddMilliseconds(Math.Max(100, region.IntervalMs));

                    await ProcessRegionAsync(region, rt, ct);
                }

                await Task.Delay(Math.Clamp(minInterval, 100, 2000), ct);
            }
        }
        catch (OperationCanceledException) { /* 정상 종료 */ }
        catch (Exception ex)
        {
            Ui(() => Log($"감시 루프 오류: {ex.Message}"));
        }
        finally
        {
            foreach (var rt in runtimes.Values) rt.Dispose();
        }
    }

    private async Task ProcessRegionAsync(WatchRegion region, RegionRuntime rt, CancellationToken ct)
    {
        int pixelTh = Math.Clamp(region.PixelThreshold, 0, 255);
        double triggerRatio = Math.Max(0.0, region.SensitivityPercent) / 100.0;
        int confirm = Math.Max(1, region.ConfirmFrames);
        double settleRatio = triggerRatio * 0.5;

        Bitmap? current = _capture.Capture(region.ToRegion());
        if (current is null) return;

        try
        {
            if (rt.Baseline is null)
            {
                rt.Baseline = (Bitmap)current.Clone();
                UpdateRegionPreview(region, current);
                rt.Prev?.Dispose();
                rt.Prev = current;
                current = null;   // 소유권 이전
                return;
            }

            double dBase = _detector.Compare(rt.Baseline, current, pixelTh).ChangedRatio;
            double dPrev = rt.Prev is null ? 0.0 : _detector.Compare(rt.Prev, current, pixelTh).ChangedRatio;
            double pct = dBase * 100.0;
            var r = region;
            Ui(() => r.LastChangeText = $"{pct:0.00}%");

            bool changed = triggerRatio > 0 && dBase >= triggerRatio;
            bool settled = dPrev <= settleRatio;

            if (changed && settled)
            {
                rt.Streak++;
                if (rt.Streak >= confirm)
                {
                    if ((DateTime.Now - rt.LastNotify).TotalSeconds >= Math.Max(0, region.CooldownSeconds))
                    {
                        var keywords = region.KeywordList();
                        bool pass = true;
                        if (keywords.Length > 0)
                        {
                            var (res, ocrText) = await _ocr.ContainsAnyAsync(current, keywords);
                            pass = res != OcrKeywordResult.NotMatched;   // 키워드 미발견일 때만 억제
                            switch (res)
                            {
                                case OcrKeywordResult.NotMatched:
                                    string seen = OcrSnippet(ocrText);
                                    Ui(() => Log($"[{region.Name}] 변화 {pct:0.0}% — 키워드 미발견, 알림 생략 · OCR:「{seen}」"));
                                    break;
                                case OcrKeywordResult.Unreadable:
                                    Ui(() => Log($"[{region.Name}] 변화 {pct:0.0}% — OCR가 글자를 못 읽음(글씨가 작을 수 있음) · 필터 없이 알림"));
                                    break;
                                case OcrKeywordResult.EngineMissing:
                                    Ui(() => Log($"[{region.Name}] OCR 언어팩 미설치 — 키워드 필터 없이 알림"));
                                    break;
                                // Matched / NoFilter → 정상 통과(별도 로그 없음)
                            }
                        }

                        if (pass)
                        {
                            rt.LastNotify = DateTime.Now;
                            await NotifyChangeAsync(region, current, pct, ct);
                        }
                    }
                    rt.Baseline.Dispose();
                    rt.Baseline = (Bitmap)current.Clone();
                    rt.Streak = 0;
                }
            }
            else
            {
                rt.Streak = 0;
            }

            UpdateRegionPreview(region, current);
            rt.Prev?.Dispose();
            rt.Prev = current;
            current = null;   // 소유권 이전
        }
        finally
        {
            current?.Dispose();
        }
    }

    private List<WatchRegion> SnapshotEnabledRegions()
    {
        List<WatchRegion> list = new();
        Ui(() => list = Regions.Where(r => r.Enabled && r.ToRegion().IsValid).ToList());
        return list;
    }

    private async Task NotifyChangeAsync(WatchRegion region, Bitmap frame, double pct, CancellationToken ct)
    {
        string caption = $"🔔 [{region.Name}] 화면 변화 ({pct:0.0}%)\n{region.CoordText}\n{DateTime.Now:yyyy-MM-dd HH:mm:ss}";

        Ui(() =>
        {
            Log($"[{region.Name}] 변화 {pct:0.0}% 감지");
            RaiseToast($"화면 변화 감지: {region.Name}", $"{pct:0.0}% 변화 — {DateTime.Now:HH:mm:ss}");
        });

        string token = BotToken.Trim();
        string chat = ChatId.Trim();
        if (token.Length == 0 || chat.Length == 0)
        {
            Ui(() => Log("텔레그램 미설정 — 토스트만 표시."));
            return;
        }

        (bool ok, string msg) result = region.SendScreenshot
            ? await _telegram.SendPhotoAsync(token, chat, ImageHelper.ToPngBytes(frame), caption, ct)
            : await _telegram.SendMessageAsync(token, chat, caption, ct);

        Ui(() => Log(result.ok ? $"[{region.Name}] 텔레그램 전송 성공" : $"[{region.Name}] 전송 실패: {result.msg}"));
    }

    private void UpdateRegionPreview(WatchRegion region, Bitmap frame)
    {
        var src = ImageHelper.ToBitmapSource(frame);
        Ui(() => region.Preview = src);
    }

    /// <summary>키워드 미발견 진단용: OCR이 실제로 읽은 텍스트를 한 줄로 축약한다.</summary>
    private static string OcrSnippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(빈 텍스트)";
        string oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (oneLine.Contains("  ")) oneLine = oneLine.Replace("  ", " ");
        return oneLine.Length <= 60 ? oneLine : oneLine[..60] + "…";
    }

    // ---------------- 텔레그램 명령 수신 루프 ----------------
    partial void OnCommandReceivingChanged(bool value)
    {
        if (!_ready) return;
        if (value) StartCommandLoop();
        else _ = StopCommandLoopAsync();
    }

    private void StartCommandLoop()
    {
        if (_cmdTask is not null) return;
        if (string.IsNullOrWhiteSpace(BotToken))
        {
            Log("텔레그램 명령 수신: 봇 토큰이 필요합니다.");
            CommandReceiving = false;
            return;
        }
        _cmdCts = new CancellationTokenSource();
        Log("텔레그램 명령 수신 시작. (봇에게 /help 를 보내보세요)");
        _cmdTask = Task.Run(() => CommandLoopAsync(_cmdCts.Token));
    }

    private async Task StopCommandLoopAsync()
    {
        if (_cmdCts is null && _cmdTask is null) return;   // 실행 중이 아니면 조용히 반환
        try
        {
            _cmdCts?.Cancel();
            if (_cmdTask is not null) await _cmdTask;
        }
        catch { /* 무시 */ }
        finally
        {
            _cmdCts?.Dispose();
            _cmdCts = null;
            _cmdTask = null;
            Log("텔레그램 명령 수신 중지.");
        }
    }

    private async Task CommandLoopAsync(CancellationToken ct)
    {
        string token = BotToken.Trim();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (ok, updates, msg) = await _telegram.GetUpdatesAsync(token, _cmdOffset, 25, ct);
                if (!ok)
                {
                    Ui(() => Log($"명령 수신 대기... ({msg})"));
                    await Task.Delay(3000, ct);
                    continue;
                }

                foreach (var u in updates)
                {
                    _cmdOffset = u.UpdateId + 1;
                    if (string.IsNullOrEmpty(u.ChatId)) continue;

                    _lastSeenChatId = u.ChatId;

                    string configured = "";
                    Ui(() =>
                    {
                        if (string.IsNullOrWhiteSpace(ChatId)) ChatId = u.ChatId;  // 최초 자동 채움
                        configured = ChatId.Trim();
                    });

                    // 보안: 설정된 Chat ID 외 발신자는 무시
                    if (!string.IsNullOrEmpty(configured) && u.ChatId != configured) continue;

                    await HandleCommandAsync(token, u.ChatId, u.Text.Trim(), ct);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Ui(() => Log($"명령 루프 오류: {ex.Message}"));
                await Task.Delay(3000, ct);
            }
        }
    }

    private async Task HandleCommandAsync(string token, string chatId, string text, CancellationToken ct)
    {
        string cmd = text.ToLowerInvariant();
        int at = cmd.IndexOf('@');            // /shot@MyBot 형태 정리
        if (at >= 0) cmd = cmd[..at];

        if (cmd.StartsWith("/shot") || cmd.StartsWith("/full") || cmd.StartsWith("/screen"))
        {
            Ui(() => Log("원격 명령 /shot — 전체 모니터 캡처 전송"));
            var bmp = _capture.CaptureVirtualScreen();
            if (bmp is null)
            {
                await _telegram.SendMessageAsync(token, chatId, "전체 화면 캡처에 실패했습니다.", ct);
                return;
            }
            using (bmp)
            {
                byte[] png = ImageHelper.ToPngBytes(bmp);
                var (ok, msg) = await _telegram.SendPhotoAsync(token, chatId,
                    png, $"🖥 전체 화면 ({bmp.Width}×{bmp.Height})\n{DateTime.Now:yyyy-MM-dd HH:mm:ss}", ct);
                Ui(() => Log(ok ? "전체 화면 전송 성공" : $"전체 화면 전송 실패: {msg}"));
            }
        }
        else if (cmd.StartsWith("/status"))
        {
            bool mon = false; int cnt = 0;
            Ui(() => { mon = IsMonitoring; cnt = Regions.Count(r => r.Enabled); });
            await _telegram.SendMessageAsync(token, chatId,
                $"상태: {(mon ? "감시 중" : "정지")}\n활성 영역: {cnt}개\n버전: v{CurrentVersion}", ct);
        }
        else if (cmd.StartsWith("/go") || cmd.StartsWith("/watch"))
        {
            Ui(() => { if (!IsMonitoring) ToggleMonitorCommand.Execute(null); });
            await _telegram.SendMessageAsync(token, chatId, "감시를 시작했습니다.", ct);
        }
        else if (cmd.StartsWith("/stop"))
        {
            Ui(() => { if (IsMonitoring) ToggleMonitorCommand.Execute(null); });
            await _telegram.SendMessageAsync(token, chatId, "감시를 정지했습니다.", ct);
        }
        else if (cmd.StartsWith("/start") || cmd.StartsWith("/help"))
        {
            await _telegram.SendMessageAsync(token, chatId,
                "PixelWatch 원격 명령\n" +
                "/shot - 전체 모니터 스크린샷\n" +
                "/status - 현재 상태\n" +
                "/go - 감시 시작\n" +
                "/stop - 감시 정지\n" +
                "/help - 도움말", ct);
        }
        // 알 수 없는 명령은 무시
    }

    // ---------------- 자동 업데이트 ----------------
    [RelayCommand]
    private async Task CheckUpdate()
    {
        Log("업데이트 확인 중...");
        try
        {
            var cur = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            var info = await _updateService.CheckAsync(cur);
            if (info.Available)
            {
                Log($"새 버전 {info.LatestVersion} 발견 (현재 {info.CurrentVersion}).");
                Ui(() => UpdateAvailable?.Invoke(info));
            }
            else
            {
                Log($"최신 버전입니다 (현재 v{info.CurrentVersion}).");
            }
        }
        catch (Exception ex)
        {
            Log($"업데이트 확인 실패: {ex.Message}");
        }
    }

    private async Task AutoCheckUpdateAsync()
    {
        try
        {
            var cur = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            var info = await _updateService.CheckAsync(cur);
            if (info.Available)
            {
                Ui(() =>
                {
                    Log($"새 버전 {info.LatestVersion} 사용 가능.");
                    RaiseToast("PixelWatch 업데이트", $"새 버전 {info.LatestVersion} 사용 가능");
                    UpdateAvailable?.Invoke(info);
                });
            }
        }
        catch { /* 자동 확인 실패는 조용히 무시 */ }
    }

    public async Task ApplyUpdateAsync(UpdateService.UpdateInfo info)
    {
        if (IsMonitoring) await StopAsync();
        await StopCommandLoopAsync();
        PersistSettings();
        await _updateService.DownloadAndApplyAsync(info.DownloadUrl, m => Ui(() => Log(m)));
        Log("업데이트 적용을 위해 종료합니다...");
    }

    // ---------------- 유틸 ----------------
    private void RaiseToast(string title, string message)
    {
        if (ToastEnabled) ToastRequested?.Invoke(title, message);
    }

    public void PersistSettings()
    {
        _settings.BotToken = BotToken.Trim();
        _settings.ChatId = ChatId.Trim();
        _settings.KeepAwake = KeepAwake;
        _settings.ToastEnabled = ToastEnabled;
        _settings.CommandReceiving = CommandReceiving;
        _settings.Regions = Regions.Select(r => r.ToData()).ToList();
        _settings.Save();
    }

    public async Task ShutdownAsync()
    {
        if (IsMonitoring) await StopAsync();
        await StopCommandLoopAsync();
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
