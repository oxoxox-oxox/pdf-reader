using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PdfReader.Core.Text;

namespace PdfReader.Core.Translation;

/// <summary>
/// Contextual selected-text translator backed exclusively by the DeepSeek Chat Completions API
/// with SSE streaming, cancellation, and in-memory LRU caching.
/// </summary>
public sealed class DeepSeekTranslator : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly int _maxCacheEntries;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Value)>> _cacheMap = new();
    private readonly LinkedList<(string Key, string Value)> _cacheList = new();

    public DeepSeekTranslator(HttpClient? httpClient = null, int maxCacheEntries = 200)
    {
        _ownsClient = httpClient == null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _maxCacheEntries = maxCacheEntries;
    }

    public async Task<string> TranslateSelectionAsync(
        string selectedText,
        string surroundingContext,
        AppSettings settings,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        var cleanedSelected = PdfTextCleaner.CleanForTranslation(selectedText);
        if (string.IsNullOrWhiteSpace(cleanedSelected))
            throw new ArgumentException("请先在 PDF 中选中需要翻译的词或句子。", nameof(selectedText));

        var apiKey = settings.GetEffectiveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("尚未配置 DeepSeek API Key。请在右上角“设置”中填写 DeepSeek API Key（或设置环境变量 DEEPSEEK_API_KEY）。");

        var cleanedContext = PdfTextCleaner.CleanForTranslation(surroundingContext);
        var model = string.IsNullOrWhiteSpace(settings.DeepSeekModel) ? "deepseek-chat" : settings.DeepSeekModel.Trim();
        var targetLang = string.IsNullOrWhiteSpace(settings.TargetLanguage) ? "中文" : settings.TargetLanguage.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(settings.DeepSeekBaseUrl)
            ? "https://api.deepseek.com"
            : settings.DeepSeekBaseUrl.Trim().TrimEnd('/');

        var cacheKey = BuildCacheKey(cleanedSelected, cleanedContext, model, targetLang);
        if (TryGetCached(cacheKey, out var cached))
        {
            onDelta?.Invoke(cached);
            return cached;
        }

        var (systemPrompt, userPrompt) = BuildPrompts(cleanedSelected, cleanedContext, targetLang);

        var endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        var payload = new
        {
            model,
            stream = true,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法连接到 DeepSeek API：{ex.Message}", ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var body = string.Empty;
                try { body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false); } catch { }
                throw new InvalidOperationException(FormatHttpError(resp.StatusCode, body));
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var fullText = new StringBuilder();
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line == null)
                    break;

                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var data = line[5..].Trim();
                if (data == "[DONE]")
                    break;

                if (string.IsNullOrEmpty(data))
                    continue;

                var delta = ParseDeltaContent(data);
                if (!string.IsNullOrEmpty(delta))
                {
                    fullText.Append(delta);
                    onDelta?.Invoke(delta);
                }
            }

            var finalResult = fullText.ToString().Trim();
            if (!string.IsNullOrEmpty(finalResult))
                PutCached(cacheKey, finalResult);

            return finalResult;
        }
    }

    public async Task<string> TestConnectionAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var apiKey = settings.GetEffectiveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先填写 DeepSeek API Key。");

        return await TranslateSelectionAsync(
            "hello",
            "hello world",
            settings,
            onDelta: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static (string SystemPrompt, string UserPrompt) BuildPrompts(
        string cleanedSelected,
        string cleanedContext,
        string targetLanguage)
    {
        var isShort = PdfTextCleaner.IsShortTerm(cleanedSelected);
        if (isShort)
        {
            var sys = $"""
                你是一名精准的词典与学术阅读助手。用户正在阅读 PDF，并选中了一个特定词或短语。
                请结合上下文，用简洁、清晰的{targetLanguage}进行解释。输出格式：
                1. **音标 / 词性**（如果是英文单词）
                2. **当前语境释义**（最贴合上下文的精准含义）
                3. **简短说明**（如需要，补充常见义项或专业术语背景，不超过两句话）
                不要废话，不要复述整段上下文。
                """;
            var user = string.IsNullOrWhiteSpace(cleanedContext)
                ? $"选中内容：{cleanedSelected}"
                : $"选中内容：{cleanedSelected}\n所在上下文：{cleanedContext}";
            return (sys, user);
        }
        else
        {
            var sys = $"""
                你是一名专业的 PDF 阅读翻译助手。请将用户选中的片段精准、自然地翻译为{targetLanguage}。
                要求：
                - 保留数学符号、公式、代码标识符和专有名词的准确性；
                - 结合提供的上下文消除歧义；
                - 先直接给出流畅译文，若包含关键专业术语，在末尾用“术语说明：”列出 1~3 个简短词条；
                - 保持输出简洁，不要翻译上下文中未被选中的部分。
                """;
            var user = string.IsNullOrWhiteSpace(cleanedContext)
                ? $"待翻译片段：\n{cleanedSelected}"
                : $"待翻译片段：\n{cleanedSelected}\n\n参考上下文：\n{cleanedContext}";
            return (sys, user);
        }
    }

    private static string? ParseDeltaContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;

            var first = choices[0];
            if (first.TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }

            if (first.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var msgContent) &&
                msgContent.ValueKind == JsonValueKind.String)
            {
                return msgContent.GetString();
            }
        }
        catch
        {
            // Ignore malformed SSE keepalive frames
        }
        return null;
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string body) => statusCode switch
    {
        HttpStatusCode.Unauthorized => "DeepSeek API Key 无效或已过期（HTTP 401），请检查设置中的 Key。",
        HttpStatusCode.PaymentRequired => "DeepSeek 账户余额不足（HTTP 402），请先充值后重试。",
        HttpStatusCode.TooManyRequests => "请求过于频繁或触发限流（HTTP 429），请稍后再试。",
        HttpStatusCode.NotFound => "API 地址或模型名称不正确（HTTP 404），请检查 Base URL 与模型设置。",
        _ => $"DeepSeek API 调用失败（HTTP {(int)statusCode}）。{(string.IsNullOrWhiteSpace(body) ? "" : $"\n{body[..Math.Min(body.Length, 200)]}")}"
    };

    private static string BuildCacheKey(string selected, string context, string model, string lang)
    {
        var raw = $"{model}|{lang}|{selected}|{context}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes);
    }

    private bool TryGetCached(string key, out string value)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _cacheList.Remove(node);
                _cacheList.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private void PutCached(string key, string value)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var existing))
            {
                _cacheList.Remove(existing);
                _cacheMap.Remove(key);
            }

            var node = _cacheList.AddFirst((key, value));
            _cacheMap[key] = node;

            while (_cacheList.Count > _maxCacheEntries && _cacheList.Last is { } last)
            {
                _cacheList.RemoveLast();
                _cacheMap.Remove(last.Value.Key);
            }
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
            _httpClient.Dispose();
    }
}
