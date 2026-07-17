using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace PixelWatch.Services;

/// <summary>
/// GitHub Releases 기반 자동 업데이트.
/// - CheckAsync: 최신 릴리즈 태그와 현재 버전을 비교.
/// - DownloadAndApplyAsync: 새 exe를 내려받고, 앱 종료 후 교체·재실행하는 배치를 띄운다.
/// </summary>
public sealed class UpdateService
{
    private const string Owner = "BaeTab";
    private const string Repo = "pixelwatcher";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public readonly record struct UpdateInfo(
        bool Available, string LatestVersion, string CurrentVersion,
        string DownloadUrl, string HtmlUrl, string Notes);

    public async Task<UpdateInfo> CheckAsync(Version current, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
        req.Headers.UserAgent.ParseAdd("PixelWatch-Updater");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"GitHub API 오류 {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        string notes = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
        string html = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? "") : "";

        string exeUrl = "";
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && a.TryGetProperty("browser_download_url", out var url))
                {
                    exeUrl = url.GetString() ?? "";
                    break;
                }
            }
        }

        var latest = ParseVersion(tag);
        var cur = Norm(current);
        bool available = latest is not null && latest > cur && !string.IsNullOrEmpty(exeUrl);

        return new UpdateInfo(available, latest?.ToString() ?? tag, cur.ToString(), exeUrl, html, notes);
    }

    private static Version Norm(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static Version? ParseVersion(string tag)
    {
        var s = tag.TrimStart('v', 'V').Trim();
        var main = new string(s.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
        if (!Version.TryParse(main, out var v)) return null;
        return Norm(v);
    }

    /// <summary>
    /// 새 exe를 내려받고 교체용 배치를 실행한다. 이 메서드가 성공 반환하면
    /// 호출부는 곧바로 앱을 종료해야 한다(배치가 종료를 기다렸다가 교체·재실행).
    /// </summary>
    public async Task DownloadAndApplyAsync(string url, Action<string> log, CancellationToken ct = default)
    {
        string exePath = Environment.ProcessPath
            ?? throw new Exception("현재 실행 파일 경로를 확인할 수 없습니다.");
        string dir = Path.GetDirectoryName(exePath)!;
        string exeName = Path.GetFileName(exePath);
        string newExe = Path.Combine(dir, exeName + ".new");

        log("새 버전 다운로드 중...");
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.UserAgent.ParseAdd("PixelWatch-Updater");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(newExe);
            await resp.Content.CopyToAsync(fs, ct);
        }
        log("다운로드 완료. 재시작 후 적용됩니다.");

        // 앱 종료를 기다렸다가 교체·재실행하는 배치 생성
        string bat = Path.Combine(Path.GetTempPath(), "pixelwatch_update.bat");
        string script =
            "@echo off\r\n" +
            ":loop\r\n" +
            $"tasklist /fi \"imagename eq {exeName}\" | find /i \"{exeName}\" >nul\r\n" +
            "if not errorlevel 1 (\r\n" +
            "  timeout /t 1 /nobreak >nul\r\n" +
            "  goto loop\r\n" +
            ")\r\n" +
            $"copy /y \"{newExe}\" \"{exePath}\" >nul\r\n" +
            $"del \"{newExe}\" >nul\r\n" +
            $"start \"\" \"{exePath}\"\r\n" +
            "del \"%~f0\"\r\n";
        await File.WriteAllTextAsync(bat, script, ct);

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{bat}\"",
            UseShellExecute = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }
}
