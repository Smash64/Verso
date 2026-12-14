using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verso.Core.Providers;

internal static class ProviderChecks
{
    public static async Task RunAsync()
    {
        await CheckSubscriptionTransportAsync();
        await CheckCompatibleTransportAsync();
        await CheckAntigravityEventsAsync();
        if (OperatingSystem.IsWindows()) await CheckAuthorizationAsync();
        Console.WriteLine("Provider checks passed (SIWC OAuth, SSE, compatible API, Antigravity NDJSON, DPAPI).");
    }

    private static async Task CheckSubscriptionTransportAsync()
    {
        var transport = new MockTransport(async (request, ct) =>
        {
            Equal(request.Headers.Authorization?.ToString(), "Bearer test-access-token");
            if (request.Method == HttpMethod.Get)
            {
                Equal(request.RequestUri?.AbsoluteUri, "https://api.openai.com/v1/models");
                return Json(new { models = new[]
                {
                    new { slug = "visible-model", display_name = "Visible Model", visibility = "list" },
                    new { slug = "hidden-model", display_name = "Hidden Model", visibility = "hide" }
                } });
            }
            Equal(request.RequestUri?.AbsoluteUri, "https://api.openai.com/v1/responses");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            Equal(root.GetProperty("reasoning").GetProperty("effort").GetString(), "medium");
            Equal(root.GetProperty("instructions").GetString(), "system instructions");
            Equal(root.GetProperty("input")[0].GetProperty("content").GetString(), "synthetic EPUB excerpt");
            Equal(root.GetProperty("stream").GetBoolean(), true);
            Equal(root.GetProperty("store").GetBoolean(), false);
            Equal(root.TryGetProperty("tools", out _), false);
            Equal(root.TryGetProperty("temperature", out _), false);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CompletedEvents) };
        });
        using var http = new HttpClient(transport);
        var provider = new SiwcProvider(http, _ => Task.FromResult("test-access-token")) { ReasoningEffort = "medium" };
        Equal((await provider.ModelsAsync()).Single(), new ProviderModel("visible-model", "Visible Model"));
        Equal(await provider.CompleteAsync("visible-model", "system instructions", "synthetic EPUB excerpt"),
            new ProviderReply("完成的译文", 120, 30, 12));

        var incomplete = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"preview only\"}\n\n";
        await ThrowsAsync<InvalidDataException>(async () => await ProviderHttp.ReadResponsesStreamAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(incomplete)), true, default));
        var terminal = JsonSerializer.Serialize(new { type = "response.incomplete", response = new
        {
            status = "incomplete", incomplete_details = new { reason = "max_output_tokens" },
            usage = new { input_tokens = 82, output_tokens = 12 }
        } });
        var limited = await ThrowsAsync<ProviderOutputLimitException>(() => ProviderHttp.ReadResponsesStreamAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(incomplete + $"data: {terminal}\n\n")), true, default));
        Equal(limited.Partial, new ProviderReply("preview only", 82, 12));
        await ThrowsAsync<InvalidDataException>(() => ProviderHttp.ReadResponsesStreamAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(incomplete + $"data: {terminal.Replace("max_output_tokens", "content_filter")}\n\n")), true, default));

        using var throttled = new HttpClient(new MockTransport((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = JsonContent.Create(new { error = new { code = "subscription_sharing_usage_limit_exceeded" } }),
                Headers = { { "x-request-id", "req_synthetic" } }
            })));
        var failure = await ThrowsAsync<ProviderServiceException>(() => new SiwcProvider(throttled, _ => Task.FromResult("synthetic"))
            .CompleteAsync("visible-model", "", ""));
        Equal(failure.StatusCode, HttpStatusCode.TooManyRequests);
        Equal(failure.ServiceCode, "subscription_sharing_usage_limit_exceeded");
        Equal(failure.RequestId, "req_synthetic");
    }

    private static async Task CheckCompatibleTransportAsync()
    {
        using var http = new HttpClient(new MockTransport(async (request, ct) =>
        {
            Equal(request.Headers.Authorization?.ToString(), "Bearer test-api-key");
            if (request.Method == HttpMethod.Get)
            {
                Equal(request.RequestUri?.AbsoluteUri, "https://example.invalid/custom/v1/models");
                return Json(new { data = new[] { new { id = "demo-model" } } });
            }
            Equal(request.RequestUri?.AbsoluteUri, "https://example.invalid/custom/v1/chat/completions");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Equal(json.RootElement.GetProperty("messages")[0].GetProperty("role").GetString(), "system");
            return Json(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { content = "draft" } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, prompt_tokens_details = new { cached_tokens = 2 } }
            });
        }));
        var provider = new CompatibleProvider(new Uri("https://example.invalid/custom/v1"), http, () => "test-api-key");
        Equal((await provider.ModelsAsync()).Single().Id, "demo-model");
        Equal(await provider.CompleteAsync("demo-model", "mock system", "mock source"), new ProviderReply("draft", 10, 5, 2));
        using var cappedHttp = new HttpClient(new MockTransport((_, _) => Task.FromResult(Json(new
        {
            choices = new[] { new { finish_reason = "length", message = new { content = "{\"items\":[" } } },
            usage = new { prompt_tokens = 100, completion_tokens = 10 }
        }))));
        var capped = new CompatibleProvider(new Uri("http://127.0.0.1:11338/v1"), cappedHttp, () => null);
        var lengthLimit = await ThrowsAsync<ProviderOutputLimitException>(() => capped.CompleteAsync("demo-model", "", ""));
        Equal(lengthLimit.Partial, new ProviderReply("{\"items\":[", 100, 10));
        using var local = new HttpClient(new MockTransport((request, _) =>
        {
            Equal(request.RequestUri?.AbsoluteUri, "http://127.0.0.1:11338/v1/models");
            Equal(request.Headers.Authorization, null);
            return Task.FromResult(Json(new { data = new[] { new { id = "local-model" } } }));
        }));
        var localProvider = new CompatibleProvider(new Uri("http://127.0.0.1:11338/v1"), local, () => null);
        Equal((await localProvider.ModelsAsync()).Single().Id, "local-model");
    }

    private static async Task CheckAntigravityEventsAsync()
    {
        var workspace = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "verso-antigravity-synthetic"));
        var model = "demo-model";
        var init = JsonSerializer.Serialize(new
        {
            @event = "init",
            init = new { cwd = workspace, agent = "verso-epub-translator", model, permission_mode = "request-review", tools = Array.Empty<string>() }
        });
        var run = JsonSerializer.Serialize(new
        {
            @event = "result",
            result = new { status = "SUCCESS", response = "translation", usage = new { input_tokens = 20, output_tokens = 8, cache_read_tokens = 1 } }
        });
        using var reader = new StringReader(init + "\n" + run + "\n");
        Equal(await AntigravityProvider.ReadTurnAsync(reader, workspace, model, true, default), new ProviderReply("translation", 20, 8, 1));
        using var unsafeTools = new StringReader(init.Replace("[]", "[\"run_command\"]") + "\n" + run);
        using var wrongDirectory = new StringReader(init.Replace("verso-antigravity-synthetic", "verso-other") + "\n" + run);
        await ThrowsAsync<InvalidOperationException>(() => AntigravityProvider.ReadTurnAsync(wrongDirectory, workspace, model, true, default));
        await ThrowsAsync<InvalidOperationException>(() => AntigravityProvider.ReadTurnAsync(unsafeTools, workspace, model, true, default));
        using var fakeResult = new StringReader(run);
        await ThrowsAsync<InvalidOperationException>(() => AntigravityProvider.ReadTurnAsync(fakeResult, workspace, model, true, default));
        Equal(AntigravityProvider.ParseModels("demo-model    Demo Model\n").Single(), new ProviderModel("demo-model", "Demo Model"));
    }

    private static async Task CheckAuthorizationAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("verso-provider-checks-");
        using var rsa = RSA.Create(2048);
        var jwtPublic = rsa.ExportParameters(false);
        const string issuer = "https://auth.openai.com";
        const string client = "oaiapp_mock_verso_client";
        const string expectedScope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
        var authorize = new Dictionary<string, string>();
        var exchanged = 0;
        var refreshed = 0;
        var revoked = 0;
        using var http = new HttpClient(new MockTransport(async (request, token) =>
        {
            Equal(request.RequestUri?.Host, "auth.openai.com");
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/.well-known/openid-configuration":
                    return Json(new { issuer, jwks_uri = issuer + "/fixture-jwks", revocation_endpoint = issuer + "/fixture-revoke" });
                case "/fixture-jwks":
                    return Json(new { keys = new[] { new { kid = "fixture", alg = "RS256", use = "sig", kty = "RSA",
                        n = Base64Url(jwtPublic.Modulus!), e = Base64Url(jwtPublic.Exponent!) } } });
                case "/fixture-revoke":
                    var revokedToken = ParseQuery(await request.Content!.ReadAsStringAsync(token));
                    Equal(revokedToken["token"], "synthetic-rotated-refresh");
                    ++revoked;
                    return Json(new { });
                default:
                    Equal(request.RequestUri.AbsolutePath, "/api/accounts/oauth/token");
                    var form = ParseQuery(await request.Content!.ReadAsStringAsync(token));
                    Equal(form["client_id"], client);
                    Equal(form["resource"], "https://api.openai.com/v1");
                    if (form["grant_type"] == "refresh_token")
                    {
                        Equal(form["refresh_token"], "synthetic-initial-refresh");
                        Equal(form.ContainsKey("scope"), false);
                        await Task.Delay(16, token);
                        Interlocked.Increment(ref refreshed);
                        return Json(new { access_token = "synthetic-rotated-access", refresh_token = "synthetic-rotated-refresh",
                            scope = expectedScope, token_type = "Bearer", expires_in = 3600 });
                    }
                    Equal(form["grant_type"], "authorization_code");
                    Equal(form["redirect_uri"], authorize["redirect_uri"]);
                    Equal(form["code"], "fixture-code");
                    Equal(authorize["code_challenge"], Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))));
                    var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { kid = "fixture", alg = "RS256" }));
                    var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iss = issuer, aud = client,
                        nonce = authorize["nonce"], exp = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(),
                        sub = "test-subject", email = "mock@example.invalid" }));
                    var signed = header + "." + claims;
                    var idToken = signed + "." + Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                    ++exchanged;
                    return Json(new { id_token = idToken, access_token = "synthetic-initial-access", refresh_token = "synthetic-initial-refresh",
                        scope = expectedScope, token_type = "Bearer", expires_in = 1 });
            }
        }));
        Task? callbackTask = null;
        try
        {
            var oauth = new SiwcClient(directory.FullName, http, url =>
            {
                var uri = new Uri(url);
                Equal(uri.GetLeftPart(UriPartial.Path), issuer + "/api/accounts/authorize");
                authorize = ParseQuery(uri.Query[1..]);
                Equal(authorize["client_id"], "dynamic_agent_client");
                Equal(authorize["agent_name_hint"], "Verso");
                Equal(authorize["code_challenge_method"], "S256");
                Equal(authorize["scope"], expectedScope);
                var callbackUri = new Uri(authorize["redirect_uri"]);
                Equal(callbackUri.Host, "127.0.0.1");
                Equal(callbackUri.AbsolutePath, "/auth/callback");
                callbackTask = Task.Run(async () =>
                {
                    using var callback = new HttpClient(new HttpClientHandler { UseProxy = false });
                    using var invalid = await callback.GetAsync(callbackUri + "?state=unrelated&code=wrong", ct);
                    Equal(invalid.StatusCode, HttpStatusCode.BadRequest);
                    using var valid = await callback.GetAsync(callbackUri + "?state=" + authorize["state"] +
                        "&client_id=" + client + "&code=fixture-code", ct);
                    Equal(valid.StatusCode, HttpStatusCode.OK);
                }, ct);
            });
            await oauth.SignInAsync(ct);
            await callbackTask!;
            Equal(exchanged, 1);
            await ThrowsAsync<InvalidOperationException>(() => oauth.GetAccessTokenAsync(ct, "other-fixture-account"));
            Equal(refreshed, 0);
            var credentials = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => oauth.GetAccessTokenAsync(ct, client)));
            Equal(credentials.All(credential => credential.Token == "synthetic-rotated-access" && credential.Registration == client), true);
            Equal((await oauth.ListRegistrationsAsync(ct)).Single().ClientId, client);
            Equal((await oauth.GetAccessTokenAsync(ct)).Token, "synthetic-rotated-access");
            Equal(refreshed, 1);
            await oauth.SignOutAsync(ct);
            Equal((await oauth.StatusAsync(ct)).Connected, false);
            Equal(revoked, 1);

            var secrets = new LocalSecrets(directory.FullName);
            secrets.Write("https://mock.example.invalid/v1", "fixture-key");
            Equal(secrets.Read("https://mock.example.invalid/v1"), "fixture-key");
            Equal(secrets.Read("https://other.example.invalid/v1"), null);
            secrets.Remove("https://mock.example.invalid/v1");
            Equal(secrets.Read("https://mock.example.invalid/v1"), null);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Dictionary<string, string> ParseQuery(string query) => query.Split('&').Select(item => item.Split('=', 2))
        .ToDictionary(item => WebUtility.UrlDecode(item[0]), item => WebUtility.UrlDecode(item[1]), StringComparer.Ordinal);

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static HttpResponseMessage Json<T>(T content) => new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };

    private static void Equal<T>(T actual, T expected)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new InvalidOperationException("Provider check failed.");
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> call) where T : Exception
    {
        try { await call(); }
        catch (T expected) { return expected; }
        throw new InvalidOperationException("Provider check expected " + typeof(T).Name);
    }

    private sealed class MockTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private const string CompletedEvents = """
        data: {"type":"response.output_text.delta","delta":"草"}

        data: {"type":"response.output_text.delta","delta":"稿"}

        data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"完成的译文"}]}],"usage":{"input_tokens":120,"output_tokens":30,"input_tokens_details":{"cached_tokens":12}}}}


        """;
}
