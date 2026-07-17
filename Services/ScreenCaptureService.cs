using System.Drawing;
using System.Drawing.Imaging;
using PixelWatch.Models;

namespace PixelWatch.Services;

/// <summary>
/// 지정한 화면 영역을 물리 픽셀 그대로 캡처한다.
/// (프로세스가 Per-Monitor V2 DPI 인식이므로 CopyFromScreen 좌표 = 선택 좌표)
/// </summary>
public sealed class ScreenCaptureService
{
    /// <summary>영역을 캡처해 32bpp ARGB 비트맵으로 반환한다. 실패 시 null.</summary>
    public Bitmap? Capture(CaptureRegion region)
    {
        if (!region.IsValid) return null;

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
}
