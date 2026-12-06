using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TransubPlayer.Services;

internal sealed record ExternalApiTestResult(
    bool Success,
    string Message,
    long ElapsedMs,
    string? Preview = null);

internal sealed class ExternalTranslateException : InvalidOperationException
{
    public int? StatusCode { get; }
    public bool IsFatal { get; }

    public ExternalTranslateException(string message, int? statusCode = null, bool isFatal = false)
        : base(message)
    {
        StatusCode = statusCode;
        IsFatal = isFatal;
    }
}

internal sealed class TranslateClient : IDisposable
{
    private static readonly Regex NumberedLine = new(
        @"^\s*(?:#?\s*)?(\d+)\s*[|．.、:：\-)]\s*(.+?)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex ThinkBlock = new(
        @"<think>[\s\S]*?</think>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ThinkTag = new(
        @"</?think>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex VersionSegment = new(
        @"(?:^|/)v\d+(?:/|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Transfer-Encoding",
        "Connection",
        "Upgrade",
        "Proxy-Connection",
        "Keep-Alive",
        "TE",
        "Trailer",
        "Expires",
        "Last-Modified",
        "Allow",
    };

    /// <summary>Long-lived client shared across local llama-server batches.</summary>
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>
    /// Dedicated client for external APIs with auto-redirect disabled so custom auth headers
    /// (e.g. api-key) can never be forwarded to a third-party redirect target.
    /// </summary>
    private static readonly HttpClient SharedExternalHttp = new(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly bool _isExternal;
    private readonly string _chatCompletionsUrl;
    private readonly string _modelsUrl;
    private readonly string _modelName;
    private readonly string _apiKey;
    private readonly IReadOnlyList<KeyValuePair<string, string>> _customHeaders;
    private readonly string _thinkingMode;
    public string BaseUrl { get; }
    public bool IsExternal => _isExternal;

    public TranslateClient(string baseUrl, HttpClient? http = null)
        : this(baseUrl, modelName: "hymt", apiKey: null, isExternal: false, customHeaders: null, http: http, thinkingMode: null)
    {
    }

    public TranslateClient(
        string baseUrl,
        string? modelName,
        string? apiKey,
        bool isExternal,
        string? customHeaders = null,
        HttpClient? http = null,
        string? thinkingMode = null)
    {
        _isExternal = isExternal;
        _apiKey = isExternal ? (apiKey ?? "").Trim() : "";
        _customHeaders = isExternal ? ParseCustomHeaders(customHeaders) : [];
        _thinkingMode = isExternal ? ExternalThinkingModes.Normalize(thinkingMode) : ExternalThinkingModes.Default;

        if (isExternal)
        {
            if (!TryBuildEndpoints(baseUrl, out var chatUrl, out var modelsUrl))
                throw new InvalidOperationException("外部翻译 API 地址无效，请检查 Base URL 配置");
            _chatCompletionsUrl = chatUrl;
            _modelsUrl = modelsUrl;
            _modelName = (modelName ?? "").Trim();
            BaseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        }
        else
        {
            var normalized = string.IsNullOrWhiteSpace(baseUrl)
                ? LlamaServerProcess.DefaultBaseUrl
                : baseUrl.Trim().TrimEnd('/');
            BaseUrl = normalized;
            _chatCompletionsUrl = $"{normalized}/v1/chat/completions";
            _modelsUrl = $"{normalized}/v1/models";
            _modelName = "hymt";
        }

        if (http is null)
        {
            _http = isExternal ? SharedExternalHttp : SharedHttp;
            _ownsHttp = false;
        }
        else
        {
            _http = http;
            _ownsHttp = true;
        }
    }

    /// <summary>Preferred factory — reuses the shared handler; Dispose is a no-op for the HTTP layer.</summary>
    public static TranslateClient ForUrl(string baseUrl) => new(baseUrl);

    /// <summary>Build a client from an atomic external API config snapshot.</summary>
    public static TranslateClient ForConfig(ExternalTranslateConfig config)
        => new(
            config.BaseUrl,
            config.Model,
            config.ApiKey,
            isExternal: true,
            customHeaders: config.Headers,
            thinkingMode: config.ThinkingMode);

    /// <summary>Build a client for either the external OpenAI-compatible API or local llama-server.</summary>
    public static TranslateClient ForSettings(AppSettings settings)
    {
        var ext = settings.GetExternalTranslateConfig();
        if (ext.Enabled)
            return ForConfig(ext);

        var url = string.IsNullOrWhiteSpace(settings.TranslateUrl)
            ? LlamaServerProcess.DefaultBaseUrl
            : settings.TranslateUrl;
        return ForUrl(url);
    }

    public static bool IsExternalApiConfigured(ExternalTranslateConfig? config)
        => config is not null
           && config.Enabled
           && !string.IsNullOrWhiteSpace(config.Model)
           && TryBuildEndpoints(config.BaseUrl, out _, out _);

    public static bool IsExternalApiConfigured(AppSettings? settings)
        => settings is not null && IsExternalApiConfigured(settings.GetExternalTranslateConfig());

    public static IReadOnlyList<KeyValuePair<string, string>> ParseCustomHeaders(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = raw.Trim();

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind switch
                        {
                            JsonValueKind.String => prop.Value.GetString(),
                            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => prop.Value.GetRawText(),
                            _ => null,
                        };
                        if (TryNormalizeHeader(prop.Name, val, out var cleanName, out var cleanValue))
                            result[cleanName] = cleanValue;
                    }

                    return result.ToList();
                }
            }
            catch (JsonException)
            {
                // Fall back to line-by-line Header: Value parsing.
            }
        }

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var sep = line.IndexOf(':');
            if (sep <= 0)
                continue;
            var name = line[..sep];
            var value = line[(sep + 1)..];
            if (TryNormalizeHeader(name, value, out var cleanName, out var cleanValue))
                result[cleanName] = cleanValue;
        }

        return result.ToList();
    }

    private static bool TryNormalizeHeader(
        string? rawName,
        string? rawValue,
        out string name,
        out string value)
    {
        name = "";
        value = "";
        if (string.IsNullOrWhiteSpace(rawName) || rawValue is null)
            return false;
        if (rawName.IndexOfAny(['\r', '\n', '\0']) >= 0 || rawValue.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return false;

        var cleanName = rawName.Trim();
        var cleanValue = rawValue.Trim();
        if (cleanName.Length == 0
            || cleanName.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
            || ReservedHeaders.Contains(cleanName))
        {
            return false;
        }

        foreach (var ch in cleanName)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == ':')
                return false;
        }

        name = cleanName;
        value = cleanValue;
        return true;
    }

    public static bool TryBuildEndpoints(
        string? rawBaseUrl,
        out string chatCompletionsUrl,
        out string modelsUrl)
    {
        chatCompletionsUrl = "";
        modelsUrl = "";
        var trimmed = (rawBaseUrl ?? "").Trim();
        if (trimmed.Length == 0)
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        // Strip embedded userinfo and fragment; preserve query parameters (e.g. Azure ?api-version=...).
        var authority = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port)
            .Uri.GetLeftPart(UriPartial.Authority);
        var path = uri.AbsolutePath.TrimEnd('/');
        var query = uri.Query ?? "";

        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            chatCompletionsUrl = authority + path + query;
            var prefix = path[..^"/chat/completions".Length];
            modelsUrl = authority + prefix + "/models" + query;
            return true;
        }

        if (VersionSegment.IsMatch(path))
        {
            chatCompletionsUrl = authority + path + "/chat/completions" + query;
            modelsUrl = authority + path + "/models" + query;
            return true;
        }

        chatCompletionsUrl = authority + path + "/v1/chat/completions" + query;
        modelsUrl = authority + path + "/v1/models" + query;
        return true;
    }

    public static string DescribeEndpointForLog(string? rawBaseUrl)
    {
        if (TryBuildEndpoints(rawBaseUrl, out var chatUrl, out _)
            && Uri.TryCreate(chatUrl, UriKind.Absolute, out var chatUri))
        {
            // Never log query parameters or userinfo in case a gateway puts keys in the URL.
            var authority = new UriBuilder(chatUri.Scheme, chatUri.Host, chatUri.IsDefaultPort ? -1 : chatUri.Port)
                .Uri.GetLeftPart(UriPartial.Authority);
            return authority + chatUri.AbsolutePath.TrimEnd('/');
        }

        var trimmed = (rawBaseUrl ?? "").Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var authority = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port)
                .Uri.GetLeftPart(UriPartial.Authority);
            return authority + uri.AbsolutePath.TrimEnd('/');
        }

        return "(invalid-url)";
    }

    public async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Get, _modelsUrl);
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (res.IsSuccessStatusCode) return true;
        }
        catch { /* try health for local llama-server */ }

        if (_isExternal)
            return false;

        try
        {
            using var res = await _http.GetAsync($"{BaseUrl}/health", ct).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<ExternalApiTestResult> TestConnectionAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!_isExternal)
            return new ExternalApiTestResult(false, "未启用外部翻译 API", sw.ElapsedMilliseconds);
        if (string.IsNullOrWhiteSpace(_modelName))
            return new ExternalApiTestResult(false, "模型名称不能为空", sw.ElapsedMilliseconds);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            var route = MtRoute.Resolve(SourceLanguages.Ja, TranslateTargets.Zh);
            var raw = await SendChatCompletionsAsync(
                ["こんにちは"],
                route,
                contentProfile: null,
                translateModelId: null,
                maxTokens: 512,
                timeoutCts.Token).ConfigureAwait(false);
            var map = ParseNumbered(raw, 1);
            var preview = map.TryGetValue(1, out var line) && !string.IsNullOrWhiteSpace(line)
                ? line
                : StripReasoning(raw);
            if (string.IsNullOrWhiteSpace(preview))
                return new ExternalApiTestResult(false, "接口返回空内容", sw.ElapsedMilliseconds);

            preview = preview.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 80)
                preview = preview[..80] + "…";
            return new ExternalApiTestResult(true, "", sw.ElapsedMilliseconds, preview);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ExternalApiTestResult(false, "请求超时", sw.ElapsedMilliseconds);
        }
        catch (ExternalTranslateException ex)
        {
            PlayerLog.WriteEngine("外部翻译 API 测试：" + ex.Message);
            return new ExternalApiTestResult(false, ex.Message, sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException)
        {
            return new ExternalApiTestResult(false, "网络连接失败，请检查 Base URL 或网络设置", sw.ElapsedMilliseconds);
        }
        catch (JsonException)
        {
            return new ExternalApiTestResult(false, "接口返回内容不是有效的 OpenAI JSON 响应", sw.ElapsedMilliseconds);
        }
        catch (Exception)
        {
            return new ExternalApiTestResult(false, "连接测试失败，请检查外部 API 配置", sw.ElapsedMilliseconds);
        }
    }

    public async Task<string> TranslateBatchAsync(
        IReadOnlyList<string> lines,
        CancellationToken ct,
        MtRoute route = default,
        string? contentProfile = null,
        string? translateModelId = null)
    {
        if (lines.Count == 0) return "";
        if (route.IsOff)
            route = MtRoute.Resolve(SourceLanguages.Ja, TranslateTargets.Zh, contentProfile);
        var profile = contentProfile ?? route.ContentProfile;
        var maxTokens = _isExternal
            ? Math.Clamp(lines.Count * 256, 2048, 8192)
            : Math.Clamp(lines.Count * 96, 256, 2048);
        return await SendChatCompletionsAsync(lines, route, profile, translateModelId, maxTokens, ct)
            .ConfigureAwait(false);
    }

    private async Task<string> SendChatCompletionsAsync(
        IReadOnlyList<string> lines,
        MtRoute route,
        string? contentProfile,
        string? translateModelId,
        int maxTokens,
        CancellationToken ct)
    {
        if (_isExternal && string.IsNullOrWhiteSpace(_modelName))
            throw new InvalidOperationException("外部翻译 API 模型名称为空");

        var numbered = string.Join("\n", lines.Select((t, i) => $"{i + 1}|{t}"));
        var systemPrompt = _isExternal
            ? ExternalApiPrompt(route, contentProfile)
            : SystemPrompt(route, contentProfile, translateModelId);

        // Align with Transub hymt-translate-core subtitle knobs (not raw Hy-MT defaults).
        // Local mode keeps alias "hymt" so llama-server -a hymt keeps working for any GGUF.
        HttpContent requestContent;
        if (_isExternal)
        {
            var bodyObj = new JsonObject
            {
                ["model"] = _modelName,
                ["temperature"] = 0.3,
                ["top_p"] = 0.6,
                ["max_tokens"] = maxTokens,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                    new JsonObject { ["role"] = "user", ["content"] = numbered },
                },
            };
            switch (_thinkingMode)
            {
                case ExternalThinkingModes.ThinkingDisabled:
                    bodyObj["thinking"] = new JsonObject { ["type"] = "disabled" };
                    break;
                case ExternalThinkingModes.ReasoningNone:
                    bodyObj["reasoning_effort"] = "none";
                    break;
                case ExternalThinkingModes.EnableThinkingFalse:
                    bodyObj["enable_thinking"] = false;
                    break;
            }
            requestContent = JsonContent.Create(bodyObj);
        }
        else
        {
            var body = new
            {
                model = "hymt",
                temperature = 0.3,
                top_p = 0.6,
                max_tokens = maxTokens,
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = systemPrompt,
                    },
                    new
                    {
                        role = "user",
                        content = numbered,
                    },
                },
            };
            requestContent = JsonContent.Create(body);
        }

        using var req = CreateRequest(HttpMethod.Post, _chatCompletionsUrl);
        req.Content = requestContent;
        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_isExternal && !ct.IsCancellationRequested)
        {
            throw new ExternalTranslateException("外部翻译 API 请求超时，请检查网络或服务响应速度", statusCode: null, isFatal: false);
        }
        catch (HttpRequestException) when (_isExternal)
        {
            throw new ExternalTranslateException("外部翻译 API 网络请求失败，请检查地址与网络连接");
        }

        using (res)
        {
            if (!res.IsSuccessStatusCode)
            {
                var statusCode = (int)res.StatusCode;
                if (_isExternal)
                {
                    var (message, isFatal) = FormatExternalHttpError(statusCode);
                    throw new ExternalTranslateException(message, statusCode, isFatal);
                }

                var errBody = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException($"翻译模型 HTTP {statusCode}: {errBody[..Math.Min(240, errBody.Length)]}");
            }

            string json;
            try
            {
                json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_isExternal && !ct.IsCancellationRequested)
            {
                throw new ExternalTranslateException("外部翻译 API 请求超时，请检查网络或服务响应速度", statusCode: null, isFatal: false);
            }
            try
            {
                return ExtractChoiceText(json, _isExternal);
            }
            catch (JsonException) when (_isExternal)
            {
                throw new ExternalTranslateException("外部翻译 API 返回非预期 JSON 格式");
            }
            catch (InvalidOperationException ex) when (_isExternal && ex is not ExternalTranslateException)
            {
                throw new ExternalTranslateException(ex.Message);
            }
        }
    }

    private static (string Message, bool IsFatal) FormatExternalHttpError(int statusCode)
        => statusCode switch
        {
            >= 300 and <= 399 => ($"外部翻译 API 返回 HTTP {statusCode}（接口发生重定向，请检查最终 API 地址）", true),
            401 or 403 => ($"外部翻译 API 鉴权失败（HTTP {statusCode}），请检查 API Key 或自定义请求头", true),
            404 => ("外部翻译 API 接口地址或模型不存在（HTTP 404）", true),
            400 => ("外部翻译 API 请求参数无效（HTTP 400），请检查模型名称或接口地址", true),
            429 => ("外部翻译 API 触发限流或配额不足（HTTP 429）", false),
            >= 500 and <= 599 => ($"外部翻译 API 上游服务异常（HTTP {statusCode}）", false),
            _ => ($"外部翻译 API 返回 HTTP {statusCode}", false),
        };

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        if (!_isExternal)
            return req;

        var hasCustomAuth = false;
        foreach (var kv in _customHeaders)
        {
            if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                hasCustomAuth = true;
            try
            {
                req.Headers.Remove(kv.Key);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        if (!hasCustomAuth && !string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        return req;
    }

    private static string ExtractChoiceText(string json, bool isExternal = false)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("翻译接口返回缺少 choices 字段");
        }

        var first = choices[0];
        if (!first.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("翻译接口返回缺少 message.content 字段");
        }

        var hasContent = message.TryGetProperty("content", out var contentEl);
        var rawContent = "";
        if (hasContent)
        {
            if (contentEl.ValueKind == JsonValueKind.String)
            {
                rawContent = contentEl.GetString() ?? "";
            }
            else if (contentEl.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var item in contentEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("text", out var textEl)
                        && textEl.ValueKind == JsonValueKind.String)
                    {
                        var part = textEl.GetString();
                        if (!string.IsNullOrEmpty(part))
                            parts.Add(part);
                    }
                }

                rawContent = string.Join("", parts);
            }
        }

        var cleaned = StripReasoning(rawContent);
        if (isExternal && string.IsNullOrWhiteSpace(cleaned))
        {
            var truncated = first.TryGetProperty("finish_reason", out var finishEl)
                && finishEl.ValueKind == JsonValueKind.String
                && string.Equals(finishEl.GetString(), "length", StringComparison.OrdinalIgnoreCase);
            var hasThinkTag = rawContent.IndexOf("<think>", StringComparison.OrdinalIgnoreCase) >= 0;
            if (truncated || HasNonEmptyReasoning(message) || hasThinkTag)
            {
                throw new ExternalTranslateException(
                    "外部翻译 API 返回正文为空（模型思考耗尽 max_tokens，请在外部 API 设置中选择「关闭思考」或更换非思考模型）",
                    statusCode: null,
                    isFatal: false);
            }
        }

        if (!hasContent)
            throw new InvalidOperationException("翻译接口返回缺少 message.content 字段");

        return cleaned;
    }

    private static bool HasNonEmptyReasoning(JsonElement message)
    {
        return (message.TryGetProperty("reasoning_content", out var rc)
                && rc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(rc.GetString()))
               || (message.TryGetProperty("reasoning", out var r)
                   && r.ValueKind == JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(r.GetString()));
    }

    public static Dictionary<int, string> ParseNumbered(string raw, int expected)
    {
        var map = new Dictionary<int, string>();
        raw = StripReasoning(raw);
        if (string.IsNullOrWhiteSpace(raw)) return map;
        var lines = raw.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var m = NumberedLine.Match(line);
            if (!m.Success) continue;
            if (!int.TryParse(m.Groups[1].Value, out var n)) continue;
            if (n < 1 || n > expected) continue;
            var text = m.Groups[2].Value.Trim();
            if (text.Length == 0) continue;
            map[n] = text;
        }

        // Fallback: model returned plain lines without indices.
        if (map.Count == 0 && lines.Length > 0)
        {
            var take = Math.Min(expected, lines.Length);
            for (var i = 0; i < take; i++)
            {
                var t = lines[i].Trim();
                if (t.Length == 0) continue;
                map[i + 1] = t;
            }
        }

        return map;
    }

    /// <summary>Drop Murasaki / Qwen CoT blocks so numbered parsing stays reliable.</summary>
    public static string StripReasoning(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return raw ?? "";
        var s = ThinkBlock.Replace(raw, "");
        // Unclosed <think>… — drop from the opening tag through end (keep any text before it).
        var open = s.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (open >= 0)
            s = s[..open];
        s = ThinkTag.Replace(s, "");
        return s.Trim();
    }

    private static string SystemPrompt(MtRoute route, string? contentProfile, string? translateModelId)
    {
        if (TranslateModels.IsMurasaki(translateModelId))
            return MurasakiPrompt(route, contentProfile);
        return TranslateGemmaPrompt(route, contentProfile);
    }

    /// <summary>
    /// Concise subtitle translation prompt tailored for general-purpose OpenAI-compatible LLMs.
    /// </summary>
    private static string ExternalApiPrompt(MtRoute route, string? contentProfile)
    {
        var src = SourceLanguages.Normalize(route.Source);
        var tgt = TranslateTargets.Normalize(route.Target);
        var tgtName = TranslateTargets.EnglishLabel(tgt);
        var srcDesc = src switch
        {
            SourceLanguages.Ja => "Japanese",
            SourceLanguages.Ko => "Korean",
            SourceLanguages.En => "English",
            SourceLanguages.Es => "Spanish",
            SourceLanguages.Zh => "Chinese",
            _ => "the source language",
        };
        var soft = ReleaseFeatures.TranslatePrompt.SoftSuffix(contentProfile, murasaki: false);
        var scriptRule = tgt switch
        {
            TranslateTargets.Ko =>
                " Target language is Korean (Hangul only; never Chinese or Japanese characters).",
            TranslateTargets.Es =>
                " Target language is Spanish (Latin script only).",
            TranslateTargets.Zh =>
                " Target language is Simplified Chinese (简体中文). Use simplified characters only.",
            TranslateTargets.ZhHant =>
                " Target language is Traditional Chinese (繁體中文). Use traditional characters only.",
            _ => $" Target language is {tgtName}.",
        };
        var toneRule = src == SourceLanguages.Ja && tgt is TranslateTargets.Zh or TranslateTargets.ZhHant
            ? " Make the Chinese dialogue natural, concise, and idiomatic for video subtitles."
            : " Translate each subtitle line accurately, concisely, and naturally.";
        return $"You are a professional subtitle translator from {srcDesc} to {tgtName}." +
               scriptRule +
               toneRule +
               soft +
               " Output ONLY the translated lines in strict format `index|translation`, one per line." +
               " Keep line indices identical, do not merge or omit lines, do not invent names," +
               " and never output reasoning, <think> tags, markdown, or explanations.";
    }

    /// <summary>
    /// TranslateGemma prefers regional lang codes; keep Player numbered-batch contract for parsing.
    /// </summary>
    private static string TranslateGemmaPrompt(MtRoute route, string? contentProfile)
    {
        var src = SourceLanguages.Normalize(route.Source);
        var tgt = TranslateTargets.Normalize(route.Target);
        var srcCode = IsoLangCode(src, isSource: true);
        var tgtCode = IsoLangCode(tgt, isSource: false);
        var tgtName = TranslateTargets.EnglishLabel(tgt);
        var soft = ReleaseFeatures.TranslatePrompt.SoftSuffix(contentProfile, murasaki: false);
        var scriptRule = tgt switch
        {
            TranslateTargets.Ko =>
                " Target language is Korean. Write Hangul (한글) only — never Chinese characters, never Japanese.",
            TranslateTargets.Es =>
                " Target language is Spanish. Write Spanish in Latin script only — never Chinese, Japanese, or Korean characters.",
            TranslateTargets.Zh =>
                " Target language is Simplified Chinese (简体). Use simplified characters only — never Traditional Chinese.",
            TranslateTargets.ZhHant =>
                " Target language is Traditional Chinese (繁體). Use traditional characters only — never Simplified Chinese.",
            _ => $" Target language is {tgtName}.",
        };
        return $"You are a professional {srcCode} to {tgtCode} translator for subtitles." +
               scriptRule +
               " Translate each numbered line accurately and naturally." +
               soft +
               " Output only the translations, no explanations." +
               " Strict format per line: index|translation. Do not merge lines. Do not invent names.";
    }

    /// <summary>
    /// Murasaki ACGN JA→ZH prompt with CoT disabled for live subtitle latency.
    /// </summary>
    private static string MurasakiPrompt(MtRoute route, string? contentProfile)
    {
        var tgt = TranslateTargets.Normalize(route.Target);
        var script = tgt == TranslateTargets.ZhHant
            ? "请使用繁体中文（繁體），不要使用简体。"
            : "请使用简体中文，不要使用繁体。";
        var soft = ReleaseFeatures.TranslatePrompt.SoftSuffix(contentProfile, murasaki: true);
        return "你是一位精通中日双语的资深ACGN翻译家，擅长轻小说、动画与游戏台词的日译中。" +
               script +
               "将每行日文译为流畅自然的中文，贴合二次元语境与人称。" +
               soft +
               "不要使用思维链，不要输出<think>标签、分析或解释，只输出译文。" +
               "严格按行输出：序号|译文。不要合并行，不要编造人名。";
    }

    /// <summary>BCP-47-ish codes TranslateGemma accepts (prefer regionalized Chinese / Korean).</summary>
    private static string IsoLangCode(string lang, bool isSource)
    {
        // Targets may be zh-Hant; sources only use SourceLanguages ids.
        var t = isSource ? SourceLanguages.Normalize(lang) : TranslateTargets.Normalize(lang);
        if (!isSource)
        {
            return t switch
            {
                TranslateTargets.Ja => "ja",
                TranslateTargets.Ko => "ko-KR",
                TranslateTargets.En => "en",
                TranslateTargets.Es => "es",
                TranslateTargets.ZhHant => "zh-TW",
                TranslateTargets.Zh => "zh-CN",
                _ => "en",
            };
        }

        return t switch
        {
            SourceLanguages.Ja => "ja",
            SourceLanguages.Ko => "ko",
            SourceLanguages.En => "en",
            SourceLanguages.Es => "es",
            SourceLanguages.Zh => "zh-CN",
            _ => "en",
        };
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
