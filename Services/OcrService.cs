using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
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

        try
        {
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Bmp);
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

        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return (true, text, true);
        }
        return (false, text, true);
    }
}
