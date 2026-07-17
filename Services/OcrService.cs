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

    /// <summary>현재 OCR 엔진의 인식 언어(예: "한국어"). 엔진이 없으면 null. 진단 로그용.</summary>
    public string? EngineLanguage
    {
        get { EnsureEngine(); return _engine?.RecognizerLanguage?.DisplayName; }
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

    /// <summary>
    /// 비트맵에서 인식한 전체 텍스트를 반환한다. 실패/미지원 시 null.
    /// <para>
    /// <b>원본 + 확대본 2패스</b>로 인식해 합친다. 실측 결과, 큰 글씨는 원본이,
    /// 작은 글씨는 확대본이 더 잘 읽고(원본은 작은 글씨에서 빈 결과가 나오기도 함),
    /// 반대로 큰 글씨는 과확대 시 빈 결과가 나오기도 한다. 둘을 합치면 어느 쪽이든
    /// 한 번이라도 읽은 글자를 놓치지 않는다.
    /// </para>
    /// </summary>
    public async Task<string?> RecognizeAsync(Bitmap bmp)
    {
        EnsureEngine();
        if (_engine is null) return null;

        string? raw = await RecognizeCoreAsync(bmp);

        string? up = null;
        using (var upscaled = MaybeUpscale(bmp))
            if (upscaled is not null) up = await RecognizeCoreAsync(upscaled);

        if (raw is null && up is null) return null;
        return ((raw ?? "") + "\n" + (up ?? "")).Trim();
    }

    /// <summary>주어진 비트맵을 그대로 OCR한다(확대 없음). 실패 시 null.</summary>
    private async Task<string?> RecognizeCoreAsync(Bitmap source)
    {
        if (_engine is null) return null;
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
    }

    /// <summary>
    /// OCR 인식률을 위해 이미지를 목표 해상도까지 고품질로 확대한다.
    /// <para>
    /// Windows OCR은 글자가 일정 픽셀 이상이어야 인식하며, 화면 캡처의 작은 글씨(≈11pt)는
    /// 원본 그대로면 <b>빈 결과</b>가 나온다(실측). 채팅 영역은 대개 폭이 커서 "영역 크기"
    /// 기준으로 확대하면 정작 글씨가 작은 넓은 영역이 확대되지 않는다. 그래서 영역 크기와
    /// 무관하게 <see cref="TargetLongest"/>까지 확대해 글씨 자체를 키운다.
    /// </para>
    /// 이미 충분히 크면 null(원본 그대로 사용)을 반환한다.
    /// </summary>
    private static Bitmap? MaybeUpscale(Bitmap bmp)
    {
        const double TargetLongest = 1800.0;  // 이 해상도까지 키우면 11pt급 작은 글씨도 안정 인식(실측)
        const double MaxScale = 4.0;           // 초소형 영역 과확대 방지
        const double MinUsefulScale = 1.2;     // 이미 충분히 크면 확대 생략

        int longest = Math.Max(bmp.Width, bmp.Height);
        if (longest <= 0) return null;

        double scale = Math.Clamp(TargetLongest / longest, 1.0, MaxScale);
        if (scale < MinUsefulScale) return null;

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
    /// 비트맵을 OCR해서 키워드 포함 여부를 판정한다. 무음 실패를 피하기 위해
    /// <see cref="OcrKeywordResult.NotMatched"/>(글자는 읽었으나 키워드가 없음)일 때만
    /// 알림을 억제하고, 그 외(필터 없음·언어팩 없음·판독 불가)는 통과시킨다.
    /// </summary>
    public async Task<(OcrKeywordResult result, string? text)> ContainsAnyAsync(Bitmap bmp, string[] keywords)
    {
        if (keywords.Length == 0) return (OcrKeywordResult.NoFilter, null);
        EnsureEngine();
        if (_engine is null) return (OcrKeywordResult.EngineMissing, null);

        string? text = await RecognizeAsync(bmp);

        // 한글 OCR은 "토리"를 "토 리"로 쪼갤 수 있으므로, 양쪽 모두 공백을 제거하고 비교한다.
        string haystack = text is null ? "" : StripWhitespace(text);

        // 아무 글자도 못 읽었으면(글씨가 너무 작음 등) 필터 판단 불가 → 무음 실패 방지 위해 통과.
        if (haystack.Length == 0) return (OcrKeywordResult.Unreadable, text);

        foreach (var kw in keywords)
        {
            string needle = StripWhitespace(kw);
            if (needle.Length == 0) continue;
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return (OcrKeywordResult.Matched, text);
        }
        return (OcrKeywordResult.NotMatched, text);
    }
}

/// <summary>OCR 키워드 필터 판정 결과.</summary>
public enum OcrKeywordResult
{
    /// <summary>키워드 미지정 — 필터 없음(통과).</summary>
    NoFilter,
    /// <summary>OCR 언어팩 미설치 — 필터 적용 불가(통과).</summary>
    EngineMissing,
    /// <summary>글자를 하나도 못 읽음 — 판정 불가, 무음 실패 방지 위해 통과.</summary>
    Unreadable,
    /// <summary>키워드 발견(통과).</summary>
    Matched,
    /// <summary>글자는 읽었으나 키워드 없음 — 알림 억제.</summary>
    NotMatched,
}
