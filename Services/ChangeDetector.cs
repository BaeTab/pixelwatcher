using System.Drawing;
using System.Drawing.Imaging;

namespace PixelWatch.Services;

/// <summary>
/// 두 프레임의 픽셀을 비교해 "의미 있는" 변화 비율을 계산한다.
///
/// - pixelThreshold: 한 픽셀이 "바뀌었다"고 판단하는 채널 차이 임계값(0~255).
///   낮을수록 미세한 변화에도 반응(노이즈에 민감).
/// - 반환값(ChangedRatio): 바뀐 픽셀 수 / 전체 픽셀 수 (0.0 ~ 1.0).
///   ViewModel에서 (감도 % / 100) 이상이면 알림을 트리거한다.
/// </summary>
public sealed class ChangeDetector
{
    public readonly record struct Result(double ChangedRatio, int ChangedPixels, int TotalPixels);

    /// <summary>
    /// prev/current 는 동일 크기의 Format32bppArgb 비트맵이어야 한다.
    /// </summary>
    public unsafe Result Compare(Bitmap prev, Bitmap current, int pixelThreshold)
    {
        if (prev.Width != current.Width || prev.Height != current.Height)
            return new Result(1.0, 0, 0); // 크기가 다르면 완전 변화로 간주

        int w = prev.Width, h = prev.Height;
        var rect = new Rectangle(0, 0, w, h);

        BitmapData? pData = null, cData = null;
        try
        {
            pData = prev.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            cData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);

            int total = w * h;
            int changed = 0;

            byte* pRow0 = (byte*)pData.Scan0;
            byte* cRow0 = (byte*)cData.Scan0;
            int pStride = pData.Stride;
            int cStride = cData.Stride;

            for (int y = 0; y < h; y++)
            {
                byte* p = pRow0 + y * pStride;
                byte* c = cRow0 + y * cStride;
                for (int x = 0; x < w; x++)
                {
                    // BGRA 순서. 알파는 무시하고 RGB 채널 최대 차이만 본다.
                    int db = Math.Abs(p[0] - c[0]);
                    int dg = Math.Abs(p[1] - c[1]);
                    int dr = Math.Abs(p[2] - c[2]);
                    int max = db;
                    if (dg > max) max = dg;
                    if (dr > max) max = dr;
                    if (max > pixelThreshold) changed++;

                    p += 4;
                    c += 4;
                }
            }

            double ratio = total == 0 ? 0.0 : (double)changed / total;
            return new Result(ratio, changed, total);
        }
        finally
        {
            if (pData != null) prev.UnlockBits(pData);
            if (cData != null) current.UnlockBits(cData);
        }
    }
}
