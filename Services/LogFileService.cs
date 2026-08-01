using System.IO;
using System.Text;

namespace PixelWatch.Services;

/// <summary>
/// 진단용 로그를 %AppData%\PixelWatch\logs\pixelwatch-yyyyMMdd.log 에 남긴다.
///
/// 화면 로그는 메모리에 500줄만 유지되고 앱을 껐다 켜면 사라져서, 자리를 비운
/// 사이(밤사이 모니터 전원 off 등)에 일어난 일을 나중에 확인할 방법이 없었다.
/// 실패해도 앱 동작에 영향을 주지 않도록 모든 예외를 삼킨다.
/// </summary>
public sealed class LogFileService
{
    private const int KeepDays = 14;

    private readonly object _lock = new();
    private DateTime _lastCleanup = DateTime.MinValue;

    public static string LogDirectory
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PixelWatch", "logs");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>오늘 날짜의 로그 파일 경로.</summary>
    public static string TodayPath =>
        Path.Combine(LogDirectory, $"pixelwatch-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>한 줄 기록. 날짜가 바뀌면 자동으로 새 파일에 쓴다.</summary>
    public void Write(string message)
    {
        try
        {
            lock (_lock)
            {
                File.AppendAllText(
                    TodayPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}",
                    Encoding.UTF8);

                // 하루에 한 번만 오래된 파일 정리
                if ((DateTime.Now - _lastCleanup).TotalHours >= 24)
                {
                    _lastCleanup = DateTime.Now;
                    Cleanup();
                }
            }
        }
        catch
        {
            // 로그 기록 실패는 치명적이지 않다.
        }
    }

    private static void Cleanup()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var f in Directory.GetFiles(LogDirectory, "pixelwatch-*.log"))
            {
                if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
            }
        }
        catch
        {
            // 정리 실패도 무시
        }
    }
}
