using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Verso.Core.Providers;

public sealed class SiwcProvider : ITranslationProvider
{
    private static readonly Uri Endpoint = new("https://api.openai.com/v1/");
    private readonly Func<CancellationToken, Task<string>> _token;
    public string? ReasoningEffort { get; init; }
    private readonly HttpClient _http;

    public SiwcProvider(SiwcClient client) : this(client, null) { }

    public SiwcProvider(SiwcClient client, string? registration)
        : this(ProviderHttp.Client, async ct => (await client.GetAccessTokenAsync(ct, registration).ConfigureAwait(false)).Token) { }

    internal SiwcProvider(HttpClient http, Func<CancellationToken, Task<string>> token)
    {
        _http = http;
        _token = token;
    }

    public async Task<IReadOnlyList<ProviderModel>> ModelsAsync(CancellationToken cancellationToken = default)
    {
        var credential = await _token(cancellationToken);
        return await ProviderHttp.ModelsAsync(_http, Endpoint, credential, true, cancellationToken);
    }

    public async Task<ProviderReply> CompleteAsync(string model, string instructions, string input,
        CancellationToken cancellationToken = default)
    {
        var credential = await _token(cancellationToken);
        return await ProviderHttp.ResponsesAsync(_http, Endpoint, credential, true, model, instructions, input, cancellationToken, ReasoningEffort);
    }
}

public sealed class CompatibleProvider : ITranslationProvider
{
    private readonly Uri _endpoint;
    private readonly Func<string?> _token;
    public string? ReasoningEffort { get; init; }
    private readonly HttpClient _http;
    private readonly bool _openAi;

    public CompatibleProvider(Uri baseApi, string credentialKey, LocalSecrets secrets)
        : this(baseApi, ProviderHttp.Client, () => secrets.Read(credentialKey)) { }

    internal CompatibleProvider(Uri baseApi, HttpClient http, Func<string?> token)
    {
        if (!baseApi.IsAbsoluteUri || (baseApi.Scheme != Uri.UriSchemeHttps && !(baseApi.IsLoopback && baseApi.Scheme == Uri.UriSchemeHttp)) ||
            baseApi.UserInfo.Length > 0 || baseApi.Query.Length > 0 || baseApi.Fragment.Length > 0)
            throw new ArgumentException("请填写 HTTPS API 根地址或 HTTP 本机地址。地址无需包含凭据、查询参数或片段。", nameof(baseApi));
        _endpoint = new Uri(baseApi.AbsoluteUri.TrimEnd('/') + "/");
        _token = token;
        _http = http;
        _openAi = _endpoint.Host == "api.openai.com" && _endpoint.IsDefaultPort && _endpoint.AbsolutePath == "/v1/";
    }

    public Task<IReadOnlyList<ProviderModel>> ModelsAsync(CancellationToken cancellationToken = default) =>
        ProviderHttp.ModelsAsync(_http, _endpoint, Credential(), false, cancellationToken);

    public Task<ProviderReply> CompleteAsync(string model, string instructions, string input, CancellationToken cancellationToken = default) =>
        _openAi
            ? ProviderHttp.ResponsesAsync(_http, _endpoint, Credential(), false, model, instructions, input, cancellationToken, ReasoningEffort)
            : ProviderHttp.ChatAsync(_http, _endpoint, Credential(), model, instructions, input, cancellationToken);

    private string? Credential() => _token() ?? (_endpoint.IsLoopback
        ? null : throw new InvalidOperationException("请先在设置中保存此服务的 API 密钥。"));
}

internal static class ProviderHttp
{
    internal static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };

    internal static async Task<IReadOnlyList<ProviderModel>> ModelsAsync(HttpClient http, Uri endpoint, string? token,
        bool subscription, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var request = Request(HttpMethod.Get, endpoint, "models", token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await CheckStatusAsync(response, subscription, timeout.Token);
        using var document = await ReadJsonAsync(response, timeout.Token);
        var list = Property(document.RootElement, subscription ? "models" : "data");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("服务返回的模型目录格式无效。");
        var result = new List<ProviderModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            if (subscription && String(item, "visibility") != "list") continue;
            var id = String(item, subscription ? "slug" : "id");
            if (!string.IsNullOrWhiteSpace(id) && ids.Add(id))
            {
                var levels = Property(item, "supported_reasoning_levels");
                result.Add(new ProviderModel(id, String(item, "display_name") ?? id)
                {
                    ReasoningLevels = levels.ValueKind == JsonValueKind.Array
                        ? levels.EnumerateArray().Select(level => level.ValueKind == JsonValueKind.String
                            ? level.GetString() : level.ValueKind == JsonValueKind.Object ? String(level, "effort") : null)
                            .OfType<string>().Distinct().ToArray() : null
                });
            }
        }
        return result;
    }

    internal static async Task<ProviderReply> ResponsesAsync(HttpClient http, Uri endpoint, string? token, bool subscription,
        string model, string instructions, string input, CancellationToken cancellationToken, string? effort = null)
    {
        RequireModel(model);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(12));
        using var request = Request(HttpMethod.Post, endpoint, "responses", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var body = new Dictionary<string, object>
        {
            ["model"] = model, ["instructions"] = instructions,
            ["input"] = new[] { new { role = "user", content = input } }, ["store"] = false, ["stream"] = true
        };
        if (!string.IsNullOrEmpty(effort)) body["reasoning"] = new { effort };
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await CheckStatusAsync(response, subscription, timeout.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await ReadResponsesStreamAsync(stream, subscription, timeout.Token);
    }

    internal static async Task<ProviderReply> ChatAsync(HttpClient http, Uri endpoint, string? token,
        string model, string instructions, string input, CancellationToken cancellationToken)
    {
        RequireModel(model);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(12));
        using var request = Request(HttpMethod.Post, endpoint, "chat/completions", token);
        request.Content = JsonContent.Create(new
        {
            model,
            messages = new[] { new { role = "system", content = instructions }, new { role = "user", content = input } },
            stream = false
        });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await CheckStatusAsync(response, false, timeout.Token);
        using var document = await ReadJsonAsync(response, timeout.Token);
        var choices = Property(document.RootElement, "choices");
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new InvalidDataException("服务未返回完整译文。");
        var choice = choices[0];
        var message = Property(choice, "message");
        var finish = String(choice, "finish_reason");
        var content = String(message, "content") ?? "";
        if (!string.IsNullOrEmpty(String(message, "refusal")) || finish is not ("stop" or "length") ||
            (finish == "stop" && content.Length == 0))
            throw new InvalidDataException("服务输出中断或拒绝了本次请求，当前译文已保留。");
        var usage = Property(document.RootElement, "usage");
        var reply = new ProviderReply(content, Count(usage, "prompt_tokens"), Count(usage, "completion_tokens"),
            Count(Property(usage, "prompt_tokens_details"), "cached_tokens"));
        return finish == "length" ? throw new ProviderOutputLimitException(reply) : reply;
    }

    internal static async Task<ProviderReply> ReadResponsesStreamAsync(Stream stream, bool subscription, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var pending = new StringBuilder();
        var deltas = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                pending.Append(line.AsSpan(5).TrimStart()).Append('\n');
                continue;
            }
            if (line.Length > 0 || pending.Length == 0) continue;
            var data = pending.ToString();
            pending.Clear();
            if (data.Trim() == "[DONE]") break;
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            switch (String(item, "type"))
            {
                case "response.output_text.delta":
                    deltas.Append(String(item, "delta"));
                    break;
                case "response.completed":
                    var response = Property(item, "response");
                    if (String(response, "status") != "completed")
                        throw new InvalidDataException("服务的译文输出未完成，当前译文已保留。");
                    var finalized = FinalText(response);
                    var text = finalized ?? deltas.ToString();
                    if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("服务返回了空译文。");
                    var usage = Property(response, "usage");
                    return new ProviderReply(text, Count(usage, "input_tokens"), Count(usage, "output_tokens"),
                        Count(Property(usage, "input_tokens_details"), "cached_tokens"));
                case "response.incomplete" when String(Property(Property(item, "response"), "incomplete_details"), "reason") == "max_output_tokens":
                    var partial = Property(item, "response");
                    var partialUsage = Property(partial, "usage");
                    throw new ProviderOutputLimitException(new ProviderReply(FinalText(partial) ?? deltas.ToString(),
                        Count(partialUsage, "input_tokens"), Count(partialUsage, "output_tokens"),
                        Count(Property(partialUsage, "input_tokens_details"), "cached_tokens")));
                case "response.failed":
                case "response.incomplete":
                case "response.refusal.delta":
                case "response.refusal.done":
                case "error":
                    var code = String(item, "code") ?? String(Property(Property(item, "response"), "error"), "code");
                    if (code is "rate_limit_exceeded" or "usage_limit_reached" or "insufficient_quota" or "subscription_sharing_usage_limit_exceeded")
                        throw Problem(HttpStatusCode.TooManyRequests, subscription, code);
                    throw new InvalidDataException("服务输出中断或拒绝了本次请求，当前译文已保留。");
            }
        }
        throw new InvalidDataException("连接在模型输出完成前中断，当前译文已保留。");
    }

    private static string? FinalText(JsonElement response)
    {
        var output = Property(response, "output");
        if (output.ValueKind != JsonValueKind.Array) return null;
        var text = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (String(item, "type") != "message") continue;
            var contents = Property(item, "content");
            if (contents.ValueKind != JsonValueKind.Array) continue;
            foreach (var content in contents.EnumerateArray())
            {
                if (String(content, "type") == "refusal") throw new InvalidDataException("模型拒绝了本次请求，当前译文已保留。");
                if (String(content, "type") == "output_text") text.Append(String(content, "text"));
            }
        }
        return text.Length > 0 ? text.ToString() : null;
    }

    private static void RequireModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl))
            throw new ArgumentException("请先选择有效的模型。", nameof(model));
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri endpoint, string path, string? token)
    {
        var request = new HttpRequestMessage(method, new Uri(endpoint, path));
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static async Task CheckStatusAsync(HttpResponseMessage response, bool subscription, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? shape = null, code = null, parameter = null;
        // Keep stable diagnostic fields. Error messages and payloads can echo an upstream request.
        if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) is true)
        {
            try
            {
                using var document = await ReadJsonAsync(response, ct);
                var error = Property(document.RootElement, "error");
                if (error.ValueKind == JsonValueKind.Object)
                {
                    shape = "error";
                    code = SafeIdentifier(String(error, "code"));
                    parameter = SafeIdentifier(String(error, "param"));
                }
                else if (Property(document.RootElement, "detail").ValueKind != JsonValueKind.Undefined) shape = "detail";
            }
            catch (JsonException) { }
        }
        response.Headers.TryGetValues("x-request-id", out var requestValues);
        throw Problem(response.StatusCode, subscription, code, parameter, shape, SafeIdentifier(requestValues?.FirstOrDefault()));
    }

    private static string? SafeIdentifier(string? text) => text is { Length: > 0 and <= 100 } &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '[' or ']') ? text : null;

    private static ProviderServiceException Problem(HttpStatusCode status, bool subscription, string? code = null,
        string? parameter = null, string? bodyShape = null, string? requestId = null) => new(code switch
    {
        "subscription_sharing_user_not_eligible" => "当前 ChatGPT 账户、工作区或组织策略不具备应用套餐用量权限。",
        "subscription_sharing_usage_limit_exceeded" => "Verso 的 ChatGPT 用量已达上限，请在 ChatGPT 设置中查看应用用量后继续。",
        "subscription_sharing_unsupported_capability" => "此 ChatGPT 模型或调用能力尚不支持当前设置。",
        _ => status switch
        {
            HttpStatusCode.Unauthorized => subscription ? "ChatGPT 授权未通过，请检查所选账户和套餐用量权限。" : "API 密钥未通过验证。",
            HttpStatusCode.Forbidden => "当前账户没有此服务或模型的权限。",
            HttpStatusCode.TooManyRequests => subscription ? "ChatGPT 额度或速率已达上限，请查看 ChatGPT 使用量后继续。" : "API 额度或速率已达上限，请查看服务控制台后继续。",
            HttpStatusCode.NotFound => "服务地址或选择的模型不可用。",
            _ => $"模型服务返回 HTTP {(int)status}。可以保留进度，稍后继续。"
        }
    }, status, code, parameter, bodyShape, requestId);

    internal static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    internal static string? String(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static int? Count(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0 ? count : null;
}
