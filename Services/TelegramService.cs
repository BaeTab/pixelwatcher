using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace PixelWatch.Services;

/// <summary>
/// 텔레그램 Bot API 클라이언트. 메시지/사진 전송과 chat_id 자동 감지를 제공한다.
/// </summary>
public sealed class TelegramService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static string Base(string token) => $"https://api.telegram.org/bot{token}";

    /// <summary>텍스트 메시지 전송.</summary>
    public async Task<(bool ok, string message)> SendMessageAsync(
        string token, string chatId, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return (false, "봇 토큰이 비어 있습니다.");
        if (string.IsNullOrWhiteSpace(chatId)) return (false, "Chat ID가 비어 있습니다.");

        try
        {
            var payload = new Dictionary<string, string>
            {
                ["chat_id"] = chatId,
                ["text"] = text,
            };
            using var content = new FormUrlEncodedContent(payload);
            using var resp = await Http.PostAsync($"{Base(token)}/sendMessage", content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return ParseOk(resp.IsSuccessStatusCode, body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>사진(PNG 등) 전송 + 캡션.</summary>
    public async Task<(bool ok, string message)> SendPhotoAsync(
        string token, string chatId, byte[] imageBytes, string caption, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return (false, "봇 토큰이 비어 있습니다.");
        if (string.IsNullOrWhiteSpace(chatId)) return (false, "Chat ID가 비어 있습니다.");

        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId), "chat_id");
            if (!string.IsNullOrEmpty(caption))
                form.Add(new StringContent(caption), "caption");

            var imageContent = new ByteArrayContent(imageBytes);
            imageContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            form.Add(imageContent, "photo", "change.png");

            using var resp = await Http.PostAsync($"{Base(token)}/sendPhoto", form, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return ParseOk(resp.IsSuccessStatusCode, body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// getUpdates로 최근 대화에서 chat_id를 자동 추출한다.
    /// 사용자가 먼저 봇에게 아무 메시지(예: /start)를 보내야 한다.
    /// </summary>
    public async Task<(bool ok, string chatId, string message)> DetectChatIdAsync(
        string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return (false, "", "봇 토큰이 비어 있습니다.");

        try
        {
            using var resp = await Http.GetAsync($"{Base(token)}/getUpdates", ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return (false, "", DescribeError(body));

            if (!root.TryGetProperty("result", out var result) || result.GetArrayLength() == 0)
                return (false, "", "수신된 업데이트가 없습니다. 먼저 텔레그램에서 봇에게 메시지(/start)를 보내세요.");

            // 가장 최근 업데이트의 채팅 ID를 사용
            for (int i = result.GetArrayLength() - 1; i >= 0; i--)
            {
                var upd = result[i];
                foreach (var key in new[] { "message", "edited_message", "channel_post", "my_chat_member" })
                {
                    if (upd.TryGetProperty(key, out var msg)
                        && msg.TryGetProperty("chat", out var chat)
                        && chat.TryGetProperty("id", out var id))
                    {
                        return (true, id.GetRawText(), "Chat ID를 찾았습니다.");
                    }
                }
            }

            return (false, "", "업데이트에서 Chat ID를 찾지 못했습니다.");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    public readonly record struct TgUpdate(long UpdateId, string ChatId, string Text);

    /// <summary>
    /// 롱폴링으로 봇에게 온 명령을 수신한다. offset은 마지막으로 처리한 update_id+1.
    /// timeoutSec 동안 새 메시지가 없으면 빈 목록을 반환한다.
    /// </summary>
    public async Task<(bool ok, List<TgUpdate> updates, string message)> GetUpdatesAsync(
        string token, long offset, int timeoutSec, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return (false, new(), "봇 토큰이 비어 있습니다.");

        try
        {
            var url = $"{Base(token)}/getUpdates?timeout={timeoutSec}&offset={offset}&allowed_updates=[\"message\"]";
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return (false, new(), DescribeError(body));

            var list = new List<TgUpdate>();
            if (root.TryGetProperty("result", out var result))
            {
                foreach (var upd in result.EnumerateArray())
                {
                    long updId = upd.TryGetProperty("update_id", out var idEl) ? idEl.GetInt64() : 0;
                    string chatId = "";
                    string text = "";
                    if (upd.TryGetProperty("message", out var msg))
                    {
                        if (msg.TryGetProperty("chat", out var chat) && chat.TryGetProperty("id", out var cid))
                            chatId = cid.GetRawText();
                        if (msg.TryGetProperty("text", out var t))
                            text = t.GetString() ?? "";
                    }
                    list.Add(new TgUpdate(updId, chatId, text));
                }
            }
            return (true, list, "ok");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, new(), ex.Message);
        }
    }

    private static (bool, string) ParseOk(bool httpSuccess, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean())
                return (true, "전송 성공");
            return (false, DescribeError(body));
        }
        catch
        {
            return (httpSuccess, httpSuccess ? "전송 성공" : "응답 파싱 실패");
        }
    }

    private static string DescribeError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var desc = root.TryGetProperty("description", out var d) ? d.GetString() : null;
            var code = root.TryGetProperty("error_code", out var c) ? c.GetRawText() : "";
            return string.IsNullOrEmpty(desc) ? body : $"[{code}] {desc}";
        }
        catch
        {
            return body;
        }
    }
}
