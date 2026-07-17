using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace PixelWatch.Services;

/// <summary>
/// Windows 내장 OCR(Windows.Media.Ocr) 래퍼. 외부 라이브러리 없이 화면 글자를 인식한다.
/// 한국어 인식은 시스템에 한국어 OCR 언어팩이 설치돼 있어야 한다
/// (설정 &gt; 언어 &gt; 한국어 &gt; 옵션 &gt; 기본 입력/광학 문자 인식).
/// </summary>
public sealed class OcrService
{
    private OcrEngine? _engine;
    private bool _tried;

    public bool Available
    {
        get { EnsureEngine(); return _engine is not null; }
    }

    private void EnsureEngine()
    {
        if (_tried) return;
        _tried = true;
        try
        {
            // 사용자 언어(한국어 등) 우선, 없으면 영어로 폴백
            _engine = OcrEngine.TryCreateFromUserProfileLanguages()
                      ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        }
        catch
        {
            _engine = null;
        }
    }

    /// <summary>비트맵에서 인식한 전체 텍스트를 반환한다. 실패/미지원 시 null.</summary>
    public async Task<string?> RecognizeAsync(Bitmap bmp)
    {
        EnsureEngine();
        if (_engine is null) return null;

        // 채팅 글씨처럼 작은 영역은 글자가 작아 인식률이 급락한다. 필요 시 확대해서 넘긴다.
        Bitmap? upscaled = MaybeUpscale(bmp);
        Bitmap source = upscaled ?? bmp;
        try
        {
            using var ms = new MemoryStream();
            source.Save(ms, ImageFormat.Bmp);
            ms.Position = 0;

            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(ms.ToArray().AsBuffer());
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var software = await decoder.GetSoftwareBitmapAsync();

            var result = await _engine.RecognizeAsync(software);
            return result.Text;
        }
        catch
        {
            return null;
        }
        finally
        {
            upscaled?.Dispose();
        }
    }

    /// <summary>
    /// OCR 인식률을 위해 가장 긴 변이 <c>MinSide</c>에 못 미치면 고품질로 확대한다.
    /// 확대가 필요 없으면 null(원본 그대로 사용)을 반환한다.
    /// </summary>
    private static Bitmap? MaybeUpscale(Bitmap bmp)
    {
        const int MinSide = 600;
        int longest = Math.Max(bmp.Width, bmp.Height);
        if (longest <= 0 || longest >= MinSide) return null;

        double scale = Math.Min(4.0, (double)MinSide / longest);
        if (scale <= 1.0) return null;

        int w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
        int h = Math.Max(1, (int)Math.Round(bmp.Height * scale));

        var scaled = new Bitmap(w, h);
        try
        {
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.DrawImage(bmp, 0, 0, w, h);
            return scaled;
        }
        catch
        {
            scaled.Dispose();
            return null;
        }
    }

    /// <summary>공백/개행을 모두 제거한다. 한글 OCR이 음절을 공백으로 쪼개는 문제("토 리")를 흡수한다.</summary>
    private static string StripWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>
    /// 비트맵을 OCR해서 키워드 중 하나라도 포함되면 true.
    /// keywords가 비어 있으면(필터 없음) 항상 true.
    /// OCR 엔진이 없으면(언어팩 미설치) 필터를 적용할 수 없으므로 true로 통과시킨다.
    /// </summary>
    public async Task<(bool matched, string? text, bool ocrUsed)> ContainsAnyAsync(Bitmap bmp, string[] keywords)
    {
        if (keywords.Length == 0) return (true, null, false);
        EnsureEngine();
        if (_engine is null) return (true, null, false);

        string? text = await RecognizeAsync(bmp);
        if (text is null) return (true, null, false);

        // 한글 OCR은 "토리"를 "토 리"로 쪼갤 수 있으므로, 양쪽 모두 공백을 제거하고 비교한다.
        string haystack = StripWhitespace(text);

        foreach (var kw in keywords)
        {
            string needle = StripWhitespace(kw);
            if (needle.Length == 0) continue;
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return (true, text, true);
        }
        return (false, text, true);
    }
}
