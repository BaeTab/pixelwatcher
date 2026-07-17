using System.Drawing;
using System.Windows.Forms;
using PixelWatch.Models;
using PixelWatch.Native;

namespace PixelWatch.Views;

/// <summary>
/// 전체 화면(모든 모니터)을 덮는 반투명 오버레이. 사용자가 드래그해서
/// 감시 영역을 지정한다. 좌표는 GetCursorPos(물리 픽셀)로만 다뤄 DPI 배율의
/// 영향을 받지 않는다.
///
/// 사용법:
///   using var form = new RegionSelectorForm();
///   if (form.ShowDialog() == DialogResult.OK) { var region = form.SelectedRegion; }
/// </summary>
public sealed class RegionSelectorForm : Form
{
    private int _vx, _vy, _vw, _vh;          // 가상 화면 원점/크기 (물리 픽셀)
    private bool _dragging;
    private Point _startPhys;                 // 드래그 시작 (물리)
    private Point _curPhys;                    // 현재 커서 (물리)

    public CaptureRegion SelectedRegion { get; private set; }

    public RegionSelectorForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Black;
        Opacity = 0.35;
        Cursor = Cursors.Cross;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;   // WinForms 자동 DPI 스케일 비활성화
        KeyPreview = true;
        Text = "감시 영역 선택";
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        // 가상 화면 전체를 물리 픽셀로 덮는다.
        _vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        _vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        _vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        _vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

        // WinForms의 DPI 재해석/기본 Bounds를 우회하기 위해 Win32로 정확한 물리 좌표에 배치.
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST,
            _vx, _vy, _vw, _vh,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        Focus();
    }

    private Point PhysToClient(Point phys) => new(phys.X - _vx, phys.Y - _vy);

    private static Point CursorPhys()
    {
        NativeMethods.GetCursorPos(out var p);
        return new Point(p.X, p.Y);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _dragging = true;
        _startPhys = _curPhys = CursorPhys();
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        _curPhys = CursorPhys();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_dragging) return;
        _dragging = false;
        _curPhys = CursorPhys();

        var rect = PhysRect();
        if (rect.Width >= 5 && rect.Height >= 5)
        {
            SelectedRegion = new CaptureRegion(rect.X, rect.Y, rect.Width, rect.Height);
            DialogResult = DialogResult.OK;
        }
        else
        {
            DialogResult = DialogResult.Cancel;
        }
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }

    private Rectangle PhysRect()
    {
        int x = Math.Min(_startPhys.X, _curPhys.X);
        int y = Math.Min(_startPhys.Y, _curPhys.Y);
        int w = Math.Abs(_startPhys.X - _curPhys.X);
        int h = Math.Abs(_startPhys.Y - _curPhys.Y);
        return new Rectangle(x, y, w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;

        // 안내 문구
        using var infoFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        const string guide = "감시할 영역을 드래그하세요 · ESC = 취소";
        var textSize = g.MeasureString(guide, infoFont);
        g.DrawString(guide, infoFont, Brushes.White,
            (_vw - textSize.Width) / 2f, 24f);

        if (!_dragging && SelectedRegion.Width == 0) return;

        var phys = PhysRect();
        var client = new Rectangle(PhysToClient(phys.Location), phys.Size);

        // 선택 영역 테두리
        using var pen = new Pen(Color.FromArgb(255, 255, 60, 60), 2f);
        g.DrawRectangle(pen, client);

        // 크기 표시
        string sizeText = $"{phys.Width} × {phys.Height}";
        using var szFont = new Font("Consolas", 10f, FontStyle.Bold);
        var sz = g.MeasureString(sizeText, szFont);
        float lx = client.X;
        float ly = client.Y - sz.Height - 4;
        if (ly < 0) ly = client.Y + 4;
        using var bg = new SolidBrush(Color.FromArgb(200, 0, 0, 0));
        g.FillRectangle(bg, lx, ly, sz.Width + 8, sz.Height + 2);
        g.DrawString(sizeText, szFont, Brushes.White, lx + 4, ly + 1);
    }
}
