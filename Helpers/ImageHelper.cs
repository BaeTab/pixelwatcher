using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Media.Imaging;

namespace PixelWatch.Helpers;

/// <summary>System.Drawing.Bitmap 과 WPF/전송용 포맷 사이의 변환 유틸.</summary>
public static class ImageHelper
{
    /// <summary>WPF Image 컨트롤 바인딩용 BitmapSource(고정 스냅샷)로 변환.</summary>
    public static BitmapSource ToBitmapSource(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;   // 스트림 즉시 로드 → 스트림 해제 안전
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();                                  // 다른 스레드에서 사용 가능
        return img;
    }

    /// <summary>텔레그램 sendPhoto 전송용 PNG 바이트 배열로 인코딩.</summary>
    public static byte[] ToPngBytes(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
