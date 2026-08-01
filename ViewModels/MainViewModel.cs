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
    private readonly LogFileService _logFile = new();
    private readonly AppSettings _settings;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    // 영역 선택 오버레이가 감시 화면을 가려 오탐되는 것을 막기 위한 일시정지/재기준 플래그
    private volatile bool _monitorPaused;
    private volatile bool _rebaseline;

    // 모니터 구성 변경(전원 off/on, 해상도 변경) 처리용.
    // _monitorPaused와 별도로 둔다 — 영역 선택 중에 디스플레이가 바뀌어도 한쪽이
    // 다른 쪽의 일시정지를 먼저 해제해 버리지 않도록.
    private volatile bool _displayPaused;
    private volatile bool _displayDirty;
    private int _displayReconcileGate;
    private DisplayTopologyService.Snapshot _baseTopology = DisplayTopologyService.Snapshot.Empty;
    // 감시를 시작한 시점의 배치. _baseTopology는 판정할 때마다 갱신되므로,
    // "원래대로 돌아왔는지"는 이 값과 비교해야 정확하다.
    private DisplayTopologyService.Snapshot _topologyAtStart = DisplayTopologyService.Snapshot.Empty;
    private bool _displayHooked;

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
        HookDisplayChanges();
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

        // 지금의 모니터 배치를 기준으로 기록해 둔다. 나중에 구성이 바뀌었다가
        // 돌아왔을 때 "같은 배치인지"를 이 값과 비교해 판정한다.
        _baseTopology = DisplayTopologyService.Capture();
        _topologyAtStart = _baseTopology;
        _displayPaused = false;
        int offNow = RefreshRegionVisibility(_baseTopology.Monitors);

        _cts = new CancellationTokenSource();
        IsMonitoring = true;
        int active = Regions.Count(r => r.Enabled);
        Log($"감시 시작 — 활성 영역 {active}개 (영역별 옵션 적용).");
        Log($"모니터 배치 기록: {_baseTopology.Describe()}");
        if (offNow > 0)
            Log($"경고: 화면 밖 영역 {offNow}개는 건너뜁니다. 모니터가 모두 켜져 있는지 확인하세요.");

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
                // 영역 선택 오버레이가 떠 있거나(오탐 방지), 모니터 구성이 바뀌는
                // 중이면(검은 화면 오탐 방지) 캡처/비교를 멈춘다.
                if (_monitorPaused || _displayPaused)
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

        var target = region.ToRegion();

        // 모니터가 꺼져 영역이 화면 밖이면 캡처는 예외 없이 검은 이미지를 준다.
        // 그대로 비교하면 100% 변화로 읽히므로 아예 건너뛴다.
        if (!DisplayTopologyService.IsFullyVisible(target))
        {
            MarkOffScreen(region, true);
            return;
        }
        MarkOffScreen(region, false);

        Bitmap? current = _capture.Capture(target);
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

    // ---------------- 모니터 구성 변경 대응 ----------------
    private const string OffScreenText = "화면 밖";

    /// <summary>
    /// 모니터 전원 off/on, 해상도·배치 변경 감지를 등록한다.
    /// SystemEvents는 정적 이벤트라 구독이 강한 참조로 남으므로 종료 시 반드시 해제한다.
    /// </summary>
    private void HookDisplayChanges()
    {
        if (_displayHooked) return;
        try
        {
            // 감시 시작 전에 구성이 바뀌어도 비교 기준이 있도록 지금 배치를 먼저 기록한다.
            _baseTopology = DisplayTopologyService.Capture();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _displayHooked = true;
        }
        catch (Exception ex)
        {
            Log($"디스플레이 변경 감지 등록 실패: {ex.Message}");
        }
    }

    private void UnhookDisplayChanges()
    {
        if (!_displayHooked) return;
        try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; }
        catch { /* 종료 중 실패는 무시 */ }
        _displayHooked = false;
    }

    /// <summary>
    /// 디스플레이 변경 이벤트. 전용 스레드에서 호출되므로 여기서는 캡처를 즉시
    /// 멈추기만 하고, 실제 판정은 배치가 안정된 뒤 백그라운드에서 한다.
    /// </summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _displayPaused = true;
        _displayDirty = true;

        // 이미 처리 중이면 그 루프가 _displayDirty를 보고 최신 상태로 다시 판정한다.
        if (Interlocked.Exchange(ref _displayReconcileGate, 1) == 1) return;
        _ = ReconcileDisplayChangeAsync();
    }

    private async Task ReconcileDisplayChangeAsync()
    {
        try
        {
            Ui(() => Log("디스플레이 구성 변경 감지 — 캡처를 멈추고 배치가 안정될 때까지 기다립니다."));

            // 모니터 전원을 껐다 켜면 이벤트가 여러 번 연달아 온다.
            // 판정 도중 새 이벤트가 오면(_displayDirty) 한 번 더 돌린다.
            for (int pass = 0; pass < 5 && _displayDirty; pass++)
            {
                _displayDirty = false;
                await ReconcileOnceAsync();
            }
        }
        catch (Exception ex)
        {
            Ui(() => Log($"디스플레이 변경 처리 오류: {ex.Message}"));
        }
        finally
        {
            // 어떤 경우에도 감시가 영구히 멈춘 채로 남지 않게 한다.
            _rebaseline = true;
            _displayPaused = false;
            Interlocked.Exchange(ref _displayReconcileGate, 0);

            // 게이트를 놓기 직전에 들어온 이벤트는 위 루프가 놓친다. 다시 처리한다.
            // (핸들러는 Task를 새로 띄우므로 재귀로 쌓이지 않는다.)
            if (_displayDirty) OnDisplaySettingsChanged(null, EventArgs.Empty);
        }
    }

    /// <summary>배치가 안정될 때까지 기다린 뒤, 감시를 그대로 이어갈 수 있는지 판정한다.</summary>
    private async Task ReconcileOnceAsync()
    {
        var before = _baseTopology;
        bool everDiffered = false;
        string lastSig = "";
        int stable = 0;
        var settled = DisplayTopologyService.Snapshot.Empty;

        // 모니터를 오래 꺼 둘 수도 있으니 무한정 기다리지 않는다. 시한이 지나면 현재
        // 상태로 판정하고, 나중에 모니터가 돌아오면 새 이벤트가 다시 들어와 재판정한다.
        var deadline = DateTime.Now.AddMinutes(2);
        while (DateTime.Now < deadline)
        {
            await Task.Delay(1000);
            var now = DisplayTopologyService.Capture();
            settled = now;

            if (before.MonitorCount > 0 && now.Signature != before.Signature) everDiffered = true;

            if (now.MonitorCount > 0 && now.Signature == lastSig)
            {
                if (++stable >= 3) break;   // 3초 연속 동일 → 안정된 것으로 본다
            }
            else
            {
                stable = now.MonitorCount > 0 ? 1 : 0;
                lastSig = now.Signature;
            }
        }

        if (settled.MonitorCount > 0) _baseTopology = settled;

        // 꺼져 있던 동안의 화면과 비교하지 않도록, 복귀 후 첫 프레임을 새 기준으로 삼는다.
        _rebaseline = true;

        int offCount = RefreshRegionVisibility(settled.Monitors);
        string layout = settled.Describe();
        bool sameAsBefore = before.MonitorCount > 0 && settled.Signature == before.Signature;

        // "복구"는 직전 상태가 아니라 감시를 시작한 시점의 배치와 비교해야 한다.
        bool restoredToStart = _topologyAtStart.MonitorCount > 0
                               && settled.Signature == _topologyAtStart.Signature;

        if (offCount == 0)
        {
            string head = restoredToStart
                ? "모니터 구성이 감시 시작 시점 배치로 복구되었습니다"
                : "모니터 구성이 변경되었습니다";
            Ui(() => Log($"{head} — 기준 프레임을 새로 잡고 감시를 계속합니다. ({layout})"));

            if (everDiffered || !sameAsBefore)
                await NotifyDisplayAsync(
                    $"🖥 {head}.\n감시 영역이 모두 화면 안에 있어 그대로 이어서 감시합니다.\n배치: {layout}");
        }
        else
        {
            List<string> offNames = new();
            Ui(() => offNames = Regions.Where(r => r.Enabled && r.IsOffScreen).Select(r => r.Name).ToList());
            string names = string.Join(", ", offNames);

            Ui(() => Log($"화면 밖 영역 {offCount}개({names}) — 건너뛰고 나머지만 감시합니다. ({layout})"));
            await NotifyDisplayAsync(
                $"⚠️ 모니터 구성이 바뀌어 다음 영역이 화면 밖으로 벗어났습니다: {names}\n" +
                $"해당 영역은 건너뛰고 나머지는 계속 감시합니다. 모니터를 다시 켜면 자동으로 재개됩니다.\n배치: {layout}");
        }
    }

    /// <summary>모든 영역의 화면 밖 여부를 다시 계산한다. 반환값은 화면 밖 영역 수.</summary>
    private int RefreshRegionVisibility(IReadOnlyList<Rectangle> monitors)
    {
        int off = 0;
        Ui(() =>
        {
            foreach (var r in Regions)
            {
                if (!r.Enabled) { r.IsOffScreen = false; continue; }

                bool visible = DisplayTopologyService.IsFullyVisible(r.ToRegion(), monitors);
                r.IsOffScreen = !visible;

                if (!visible)
                {
                    off++;
                    r.LastChangeText = OffScreenText;
                }
                else if (r.LastChangeText == OffScreenText)
                {
                    r.LastChangeText = "-";
                }
            }
        });
        return off;
    }

    /// <summary>단일 영역의 화면 밖 상태를 갱신한다(값이 바뀔 때만 UI를 건드린다).</summary>
    private void MarkOffScreen(WatchRegion region, bool off)
    {
        if (region.IsOffScreen == off) return;
        var r = region;
        Ui(() =>
        {
            r.IsOffScreen = off;
            r.LastChangeText = off ? OffScreenText : "-";
        });
    }

    /// <summary>디스플레이 관련 상태 변화를 텔레그램으로 알린다(감시 중일 때만).</summary>
    private async Task NotifyDisplayAsync(string message)
    {
        if (!IsMonitoring) return;

        string token = BotToken.Trim();
        string chat = ChatId.Trim();
        if (token.Length == 0 || chat.Length == 0) return;

        try
        {
            var (ok, msg) = await _telegram.SendMessageAsync(token, chat, message);
            if (!ok) Ui(() => Log($"디스플레이 알림 전송 실패: {msg}"));
        }
        catch (Exception ex)
        {
            Ui(() => Log($"디스플레이 알림 전송 실패: {ex.Message}"));
        }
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
        UnhookDisplayChanges();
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

        // 화면 로그는 500줄까지만 남고 재시작하면 사라진다. 자리를 비운 사이의
        // 문제를 나중에 추적할 수 있도록 파일에도 남긴다.
        _logFile.Write(message);
    }

    private static void Ui(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }
}
