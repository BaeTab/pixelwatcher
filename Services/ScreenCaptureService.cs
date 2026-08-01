using System.Drawing;
using System.Drawing.Imaging;
using PixelWatch.Models;
using PixelWatch.Native;

namespace PixelWatch.Services;

/// <summary>
/// 지정한 화면 영역을 물리 픽셀 그대로 캡처한다.
/// (프로세스가 Per-Monitor V2 DPI 인식이므로 CopyFromScreen 좌표 = 선택 좌표)
/// </summary>
public sealed class ScreenCaptureService
{
    /// <summary>
    /// 영역을 캡처해 32bpp ARGB 비트맵으로 반환한다. 실패 시 null.
    ///
    /// 주의: CopyFromScreen은 데스크톱 밖 좌표를 받아도 <b>예외를 던지지 않고</b>
    /// 검은 이미지를 반환한다. 모니터 전원을 끄면 그 모니터의 영역이 곧바로 화면
    /// 밖이 되므로, 그대로 두면 "기준 대비 100% 변화"로 읽혀 알림이 폭주한다.
    /// 그래서 캡처 전에 영역이 실제 화면 안에 있는지 먼저 확인한다.
    /// </summary>
    public Bitmap? Capture(CaptureRegion region)
    {
        if (!region.IsValid) return null;
        if (!DisplayTopologyService.IsFullyVisible(region)) return null;

        try
        {
            var bmp = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(region.X, region.Y, 0, 0,
                    new Size(region.Width, region.Height), CopyPixelOperation.SourceCopy);
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 모든 모니터를 합친 가상 화면 전체를 캡처한다(원격 /shot 명령용). 실패 시 null.
    /// </summary>
    public Bitmap? CaptureVirtualScreen()
    {
        try
        {
            int x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            int y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            int w = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
            int h = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
            if (w <= 0 || h <= 0) return null;

            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
