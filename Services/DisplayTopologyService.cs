using System.Drawing;
using PixelWatch.Models;
using PixelWatch.Native;

namespace PixelWatch.Services;

/// <summary>
/// 현재 모니터 배치(개수·위치·해상도)를 스냅샷으로 읽고 비교한다.
///
/// 감시 영역 좌표는 가상 화면 기준 절대 물리 픽셀이라, 모니터 전원 off/on 같은
/// 핫플러그로 배치가 바뀌면 좌표가 통째로 무효화될 수 있다. 복귀 후 "감시를 그대로
/// 이어가도 되는 배치인지"를 판정하는 데 사용한다.
///
/// 좌표계는 <see cref="Views.RegionSelectorForm"/>·<see cref="ScreenCaptureService"/>와
/// 동일하게 Win32 물리 픽셀이다.
/// </summary>
public static class DisplayTopologyService
{
    /// <summary>모니터 배치 스냅샷. <see cref="Signature"/> 문자열 비교로 동일 배치인지 판정한다.</summary>
    public sealed record Snapshot(string Signature, Rectangle VirtualBounds, IReadOnlyList<Rectangle> Monitors)
    {
        public static Snapshot Empty { get; } = new("", Rectangle.Empty, Array.Empty<Rectangle>());

        public int MonitorCount => Monitors.Count;

        /// <summary>사람이 읽을 수 있는 배치 요약(알림/로그용).</summary>
        public string Describe() => Monitors.Count == 0
            ? "(표시 중인 모니터 없음)"
            : $"{Monitors.Count}대 — " + string.Join(", ", Monitors.Select(m => $"{m.Width}×{m.Height}@({m.X},{m.Y})"));
    }

    /// <summary>가상 화면(모든 모니터를 감싸는 사각형) 경계.</summary>
    public static Rectangle VirtualBounds() => new(
        NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

    /// <summary>현재 표시 중인 모니터 사각형 목록(왼쪽→위 순으로 정렬).</summary>
    public static IReadOnlyList<Rectangle> EnumerateMonitors()
    {
        var list = new List<Rectangle>();
        try
        {
            // 콜백이 EnumDisplayMonitors 호출 중에 수집되지 않도록 지역 변수로 붙잡아 둔다.
            NativeMethods.MonitorEnumProc callback = (IntPtr _, IntPtr _, ref NativeMethods.RECT rc, IntPtr _) =>
            {
                list.Add(new Rectangle(rc.Left, rc.Top, rc.Width, rc.Height));
                return true;
            };
            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
        }
        catch
        {
            // 디스플레이 전환 도중에는 열거가 실패할 수 있다 → 빈 목록으로 처리
        }

        list.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        return list;
    }

    /// <summary>지금 이 순간의 모니터 배치를 읽는다.</summary>
    public static Snapshot Capture()
    {
        var monitors = EnumerateMonitors();
        var vb = VirtualBounds();
        string signature =
            string.Join("|", monitors.Select(m => $"{m.X},{m.Y},{m.Width},{m.Height}")) +
            $"#{vb.X},{vb.Y},{vb.Width},{vb.Height}";
        return new Snapshot(signature, vb, monitors);
    }

    /// <summary>
    /// 영역이 실제로 표시 중인 화면 안에 <b>완전히</b> 들어오는지 검사한다.
    ///
    /// 가상 화면 사각형만으로 판정하면 안 된다 — 모니터를 계단식으로 배치하면
    /// 가상 화면 안에 모니터가 없는 빈 구멍이 생기기 때문이다. 개별 모니터
    /// 사각형의 합집합으로 판정한다.
    /// </summary>
    public static bool IsFullyVisible(CaptureRegion region, IReadOnlyList<Rectangle>? monitors = null)
    {
        if (!region.IsValid) return false;

        var mons = monitors ?? EnumerateMonitors();
        if (mons.Count == 0) return false;

        var rect = new Rectangle(region.X, region.Y, region.Width, region.Height);

        // 대부분의 영역은 모니터 하나 안에 들어간다 — 싼 검사로 먼저 끝낸다.
        foreach (var m in mons)
            if (m.Contains(rect)) return true;

        // 모니터 경계에 걸친 영역: 합집합이 rect를 남김없이 덮는지 정확히 검사한다.
        try
        {
            using var uncovered = new System.Drawing.Region(rect);
            foreach (var m in mons) uncovered.Exclude(m);
            using var probe = new Bitmap(1, 1);
            using var g = Graphics.FromImage(probe);
            return uncovered.IsEmpty(g);
        }
        catch
        {
            return false;
        }
    }
}
