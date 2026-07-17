using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using PixelWatch.Services;
using PixelWatch.ViewModels;
using MessageBox = System.Windows.MessageBox;
using DrawingIcon = System.Drawing.Icon;

namespace PixelWatch;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private NotifyIcon? _tray;
    private bool _reallyExit;
    private bool _balloonShown;
    private bool _updatePrompting;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        _vm.ToastRequested += OnToastRequested;
        _vm.UpdateAvailable += OnUpdateAvailable;
        SetupTray();
        Loaded += (_, _) => _vm.OnLoaded();
        Closing += OnClosing;
    }

    // ---------------- 시스템 트레이 ----------------
    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("열기", null, (_, _) => ShowFromTray()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("종료", null, async (_, _) => await ExitAppAsync()));

        _tray = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "PixelWatch · 화면 변화 감시기",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    private static DrawingIcon LoadTrayIcon()
    {
        try
        {
            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(exe))
            {
                var ico = DrawingIcon.ExtractAssociatedIcon(exe);
                if (ico is not null) return ico;
            }
        }
        catch { /* 무시하고 기본 아이콘 사용 */ }
        return SystemIcons.Application;
    }

    private void OnToastRequested(string title, string message)
    {
        Dispatcher.Invoke(() => _tray?.ShowBalloonTip(4000, title, message, ToolTipIcon.Info));
    }

    private void ShowFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;   // 잠깐 최상단으로 끌어올려 포커스 확보
        Topmost = false;
    }

    private void HideToTray()
    {
        Hide();
        ShowInTaskbar = false;
        if (!_balloonShown && _tray is not null)
        {
            _balloonShown = true;
            _tray.BalloonTipTitle = "PixelWatch";
            _tray.BalloonTipText = "트레이에서 계속 실행 중입니다. 두 번 클릭하면 다시 열립니다.";
            _tray.ShowBalloonTip(2000);
        }
    }

    // ---------------- 자동 업데이트 ----------------
    private async void OnUpdateAvailable(UpdateService.UpdateInfo info)
    {
        if (_updatePrompting) return;   // 자동+수동 중복 방지
        _updatePrompting = true;
        try
        {
            string notes = string.IsNullOrWhiteSpace(info.Notes)
                ? ""
                : "\n\n" + (info.Notes.Length > 300 ? info.Notes[..300] + "..." : info.Notes);

            var r = MessageBox.Show(
                $"새 버전 v{info.LatestVersion} 이(가) 있습니다. (현재 v{info.CurrentVersion})\n지금 업데이트할까요?{notes}",
                "PixelWatch 업데이트", MessageBoxButton.YesNo, MessageBoxImage.Information);

            if (r != MessageBoxResult.Yes) return;

            await _vm.ApplyUpdateAsync(info);

            // 업데이트 배치가 종료를 기다렸다가 교체·재실행한다 → 앱 종료
            _reallyExit = true;
            if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"업데이트 실패: {ex.Message}", "PixelWatch",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _updatePrompting = false;
        }
    }

    // ---------------- 종료 처리 ----------------
    private async Task ExitAppAsync()
    {
        _reallyExit = true;
        await _vm.ShutdownAsync();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        System.Windows.Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_reallyExit) return;   // 트레이 '종료'/업데이트에서 온 실제 종료 → 그대로 닫힘

        // X 버튼: 종료하지 않고 트레이로 최소화
        e.Cancel = true;
        HideToTray();
    }
}
