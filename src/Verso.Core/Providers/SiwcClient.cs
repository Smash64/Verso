using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Verso.Core.Providers;

public sealed record ConnectionStatus(bool Connected, string Message, string? ActiveClientId = null);
public sealed record ChatGptRegistration(string ClientId, string Account);

public sealed class SiwcClient
{
    internal const string AppIdentity = "Verso";
    private const string Issuer = "https://auth.openai.com";
    private const string Discovery = Issuer + "/.well-known/openid-configuration";
    private const string TokenEndpoint = Issuer + "/api/accounts/oauth/token";
    private const string Resource = "https://api.openai.com/v1";
    private const string Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private const string InitialClient = "dynamic_agent_client";
    private static readonly HttpClient DefaultHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(25) };
    private readonly string _directory;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _accessGate = new(1, 1);
    private readonly Action<string> _openBrowser;
    private string StatePath => Path.Combine(_directory, "siwc.dpapi");

    public SiwcClient(string credentialsDirectory) : this(credentialsDirectory, DefaultHttp, url =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose()) { }

    internal SiwcClient(string credentialsDirectory, HttpClient http, Action<string> openBrowser)
    {
        _directory = credentialsDirectory;
        _http = http;
        _openBrowser = openBrowser;
    }

    public async Task<ConnectionStatus> StatusAsync(CancellationToken ct = default)
    {
        try
        {
            await using var guard = await LockAsync(ct);
            var account = Active(Read());
            if (account?.AccessToken is null)
                return new(false, "使用 ChatGPT 登录后可启用在线翻译和审校。离线阅读与编辑可直接使用。", account?.ClientId);
            if (!CanUsePlan(account.Scopes))
                return new(false, "ChatGPT 已登录。请授权套餐用量，以启用翻译与审校。", account.ClientId);
            return account.ExpiresAt > DateTimeOffset.UtcNow
                ? new(true, account.Email ?? "已连接 ChatGPT", account.ClientId)
                : account.RefreshToken is null
                    ? new(false, "ChatGPT 会话已过期，请重新登录。", account.ClientId)
                    : new(true, "ChatGPT 会话将在下一次请求时刷新。", account.ClientId);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new(false, "无法读取本地 ChatGPT 连接。");
        }
    }

    public async Task<IReadOnlyList<ChatGptRegistration>> ListRegistrationsAsync(CancellationToken ct = default)
    {
        await using var guard = await LockAsync(ct);
        return Read().Accounts.Select(a => new ChatGptRegistration(a.ClientId,
            (a.Email ?? "ChatGPT account") + " · " + a.ClientId[^Math.Min(a.ClientId.Length, 6)..])).ToArray();
    }

    public Task SignInAsync(CancellationToken ct = default) => SignInCoreAsync(null, false, ct);
    public Task AddAccountAsync(CancellationToken ct = default) => SignInCoreAsync(null, true, ct);
    public Task SignInAsync(string clientId, CancellationToken ct = default) => SignInCoreAsync(clientId, false, ct);

    public async Task SelectAccountAsync(string clientId, CancellationToken ct = default)
    {
        await using var guard = await LockAsync(ct);
        var state = Read();
        if (!state.Accounts.Any(account => account.ClientId == clientId))
            throw new InvalidOperationException("所选 ChatGPT 账户不在本地注册列表中。");
        Save(state with { ActiveClient = clientId });
    }

    private async Task SignInCoreAsync(string? clientId, bool forceNew, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        await using var guard = await LockAsync(token);
        var state = Read();
        Save(state); // Keep this host ID stable even when consent is declined.
        var previous = forceNew ? null : clientId is null ? Active(state) :
            state.Accounts.SingleOrDefault(a => a.ClientId == clientId) ??
            throw new InvalidOperationException("The selected ChatGPT registration could not be found.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var redirect = $"http://127.0.0.1:{port}/auth/callback";
            var stateToken = RandomToken();
            var nonce = RandomToken();
            var verifier = RandomToken();
            var query = new Dictionary<string, string>
            {
                ["client_id"] = previous?.ClientId ?? InitialClient,
                ["ext_agent_host_id"] = state.HostId,
                ["response_type"] = "code", ["redirect_uri"] = redirect, ["scope"] = Scope,
                ["resource"] = Resource, ["state"] = stateToken, ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            };
            if (previous is null) query["agent_name_hint"] = AppIdentity;
            else if (previous.IdToken is not null) query["id_token_hint"] = previous.IdToken;
            else if (previous.Email is not null) query["login_hint"] = previous.Email;
            // Here the user explicitly pressed Sign in again after an identity-only result.
            if (previous?.IdToken is not null && !CanUsePlan(previous.Scopes)) query["prompt"] = "consent";
            var url = Issuer + "/api/accounts/authorize?" + string.Join("&", query.Select(pair =>
                Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
            try { _openBrowser(url); }
            catch (Exception) { throw new InvalidOperationException("无法启动默认浏览器完成 ChatGPT 登录。"); }

            var callback = await ReadCallbackAsync(listener, stateToken, token);
            if (callback.TryGetValue("error", out var failure))
                throw new InvalidOperationException(failure == "access_denied" ? "ChatGPT authorization was declined." :
                    "ChatGPT authorization could not finish. Check account and preview eligibility.");
            callback.TryGetValue("client_id", out var issued);
            issued ??= previous?.ClientId;
            if (string.IsNullOrWhiteSpace(issued) || issued.Length > 256 || issued == InitialClient ||
                (previous is not null && issued != previous.ClientId) ||
                !callback.TryGetValue("code", out var code) || code.Length == 0)
                throw new InvalidOperationException("ChatGPT returned an incomplete or mismatched authorization.");
            var response = await TokenAsync(new()
            {
                ["grant_type"] = "authorization_code", ["client_id"] = issued, ["code"] = code,
                ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = Resource
            }, token);
            var idToken = Required(response, "id_token");
            var verified = await ValidateIdentityAsync(idToken, issued, nonce, token);
            if (previous is not null && previous.Subject != verified.Subject)
                throw new InvalidOperationException("The browser returned a different ChatGPT account.");
            var registered = state.Accounts.SingleOrDefault(a => a.ClientId == issued);
            if (registered is not null && registered.Subject != verified.Subject)
                throw new InvalidOperationException("The returned ChatGPT registration belongs to another account.");
            var account = WithTokens(new Account(issued, verified.Subject, verified.Email, idToken), response);
            Save(Replace(state, account) with { ActiveClient = issued });
            if (!CanUsePlan(account.Scopes))
                throw new InvalidOperationException("ChatGPT 已登录。再次登录可授权套餐用量，启用翻译与审校。");
        }
        finally { listener.Stop(); }
    }

    internal async Task<(string Token, string Registration)> GetAccessTokenAsync(CancellationToken ct, string? registration = null)
    {
        // Concurrent model requests share one local credential reader, avoiding the cross-process lock's polling delay.
        await _accessGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await ReadAccessTokenAsync(ct, registration).ConfigureAwait(false); }
        finally { _accessGate.Release(); }
    }

    private async Task<(string Token, string Registration)> ReadAccessTokenAsync(CancellationToken ct, string? registration)
    {
        await using var guard = await LockAsync(ct);
        var state = Read();
        var account = Active(state);
        if (registration != null && account?.ClientId != registration)
            throw new InvalidOperationException("请切回创建此任务的 ChatGPT 账户后继续。");
        if (account is null || account.AccessToken is null || !CanUsePlan(account.Scopes))
            throw new InvalidOperationException("请在设置中授权 ChatGPT 套餐用量，以启用翻译和审校。");
        if (account.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return (account.AccessToken, account.ClientId);
        if (account.RefreshToken is null)
            throw new InvalidOperationException("ChatGPT access has expired. Sign in again from Settings.");
        try
        {
            var response = await TokenAsync(new()
            {
                ["grant_type"] = "refresh_token", ["client_id"] = account.ClientId,
                ["refresh_token"] = account.RefreshToken, ["resource"] = Resource
            }, ct);
            var refreshed = WithTokens(account, response);
            Save(Replace(state, refreshed));
            if (!CanUsePlan(refreshed.Scopes))
                throw new InvalidOperationException("Renewed credentials do not grant ChatGPT plan usage.");
            return (refreshed.AccessToken!, refreshed.ClientId);
        }
        catch (OAuthException error) when (error.Code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or
                                                   "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused")
        {
            Save(Replace(state, ClearTokens(account)));
            throw new InvalidOperationException("The ChatGPT session expired or was revoked. Sign in again from Settings.");
        }
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        await using var guard = await LockAsync(ct);
        var state = Read();
        var account = Active(state);
        if (account is null) return;
        var revoked = account.RefreshToken is null;
        try
        {
            if (account.RefreshToken is null) return;
            var metadata = await _http.GetFromJsonSafeAsync(Discovery, ct);
            var endpoint = TrustedEndpoint(Required(metadata, "revocation_endpoint"));
            for (var attempt = 0; attempt < 3 && !revoked; attempt++)
            {
                try
                {
                    using var body = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["token"] = account.RefreshToken, ["token_type_hint"] = "refresh_token",
                        ["client_id"] = account.ClientId
                    });
                    using var response = await _http.PostAsync(endpoint, body, ct);
                    revoked = response.StatusCode == HttpStatusCode.OK;
                    if ((int)response.StatusCode < 500) break;
                }
                catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested) { }
                if (!revoked && attempt < 2) await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { }
        finally { Save(Replace(state, ClearTokens(account))); }
        if (!revoked)
            throw new InvalidOperationException("Signed out locally. Remote revocation could not be confirmed. You can disconnect Verso in ChatGPT Settings.");
    }

    private static Account ClearTokens(Account account) => account with
    {
        AccessToken = null, RefreshToken = null, IdToken = null, Scopes = null, ExpiresAt = default
    };

    private static Account WithTokens(Account account, JsonElement response)
    {
        var expires = response.GetProperty("expires_in").GetInt32();
        if (expires is < 1 or > 86400 || !Required(response, "token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ChatGPT returned an unsupported access token response.");
        return account with
        {
            AccessToken = Required(response, "access_token"), RefreshToken = Optional(response, "refresh_token") ?? account.RefreshToken,
            Scopes = Optional(response, "scope") ?? account.Scopes, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expires)
        };
    }

    internal static bool CanUsePlan(string? scope) =>
        (scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal);

    private async Task<JsonElement> TokenAsync(Dictionary<string, string> fields, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent(fields);
        using var response = await _http.PostAsync(TokenEndpoint, form, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        if (!response.IsSuccessStatusCode)
            throw new OAuthException(Optional(document.RootElement, "error"), response.StatusCode);
        return document.RootElement.Clone();
    }

    private async Task<(string Subject, string? Email)> ValidateIdentityAsync(
        string jwt, string audience, string nonce, CancellationToken ct)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) throw new InvalidOperationException("ChatGPT returned an invalid identity token.");
        using var header = JsonDocument.Parse(Decode(parts[0]));
        using var payload = JsonDocument.Parse(Decode(parts[1]));
        var kid = Required(header.RootElement, "kid");
        var alg = Required(header.RootElement, "alg");
        var metadata = await _http.GetFromJsonSafeAsync(Discovery, ct);
        if (Required(metadata, "issuer") != Issuer) throw new InvalidOperationException("Unexpected OpenAI identity issuer.");
        var keys = await _http.GetFromJsonSafeAsync(TrustedEndpoint(Required(metadata, "jwks_uri")), ct);
        var key = keys.GetProperty("keys").EnumerateArray().FirstOrDefault(jwk =>
            Optional(jwk, "kid") == kid && (Optional(jwk, "use") is null or "sig") &&
            (Optional(jwk, "alg") is null || Optional(jwk, "alg") == alg));
        var input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        var signature = Decode(parts[2]);
        var verified = false;
        if (key.ValueKind != JsonValueKind.Undefined && alg == "RS256" && Optional(key, "kty") == "RSA")
        {
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = Decode(Required(key, "n")), Exponent = Decode(Required(key, "e")) });
            verified = rsa.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        else if (key.ValueKind != JsonValueKind.Undefined && alg == "ES256" && Optional(key, "kty") == "EC" && Optional(key, "crv") == "P-256")
        {
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = Decode(Required(key, "x")), Y = Decode(Required(key, "y")) }
            });
            verified = ecdsa.VerifyData(input, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        if (!verified) throw new InvalidOperationException("The ChatGPT identity signature could not be verified.");
        var claims = payload.RootElement;
        var aud = claims.GetProperty("aud");
        var acceptedAudience = aud.ValueKind == JsonValueKind.String && aud.GetString() == audience ||
            aud.ValueKind == JsonValueKind.Array && aud.EnumerateArray().Any(a => a.GetString() == audience);
        if (Required(claims, "iss") != Issuer || !acceptedAudience ||
            (aud.ValueKind == JsonValueKind.Array && aud.GetArrayLength() > 1 && Optional(claims, "azp") != audience) ||
            (Optional(claims, "azp") is string authorizedParty && authorizedParty != audience) ||
            !FixedEquals(Required(claims, "nonce"), nonce) ||
            claims.GetProperty("exp").GetInt64() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidOperationException("The ChatGPT identity claims did not match this sign-in attempt.");
        return (Required(claims, "sub"), Optional(claims, "email"));
    }

    private static async Task<Dictionary<string, string>> ReadCallbackAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var stream = client.GetStream();
            try
            {
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var headers = new StringBuilder();
                char[] character = new char[1];
                var delimiter = 0;
                const string endOfHeaders = "\r\n\r\n";
                while (headers.Length < 16384 && await reader.ReadAsync(character.AsMemory(), requestTimeout.Token) > 0)
                {
                    headers.Append(character[0]);
                    delimiter = character[0] == endOfHeaders[delimiter] ? delimiter + 1 : character[0] == '\r' ? 1 : 0;
                    if (delimiter == endOfHeaders.Length) break;
                }
                var parts = headers.ToString().Split("\r\n", 2, StringSplitOptions.None)[0].Split(' ');
                var validPath = delimiter == endOfHeaders.Length && parts.Length == 3 && parts[0] == "GET" &&
                    parts[1].StartsWith("/auth/callback?", StringComparison.Ordinal);
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                var unambiguous = true;
                if (validPath)
                    foreach (var field in parts[1][15..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pair = field.Split('=', 2);
                        unambiguous &= values.TryAdd(WebUtility.UrlDecode(pair[0]), pair.Length > 1 ? WebUtility.UrlDecode(pair[1]) : "");
                    }
                var valid = validPath && unambiguous && values.TryGetValue("state", out var actual) && FixedEquals(actual, state);
                var content = valid
                    ? "Return to Verso to see the result of ChatGPT sign-in."
                    : "This callback did not match an active Verso sign-in.";
                var header = $"HTTP/1.1 {(valid ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n";
                try { await stream.WriteAsync(Encoding.ASCII.GetBytes(header + content), requestTimeout.Token); }
                catch (IOException) { }
                if (valid) return values;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private async Task<FileStream> LockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(Path.Combine(_directory, "siwc.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { await Task.Delay(200, ct); }
        }
    }

    private State Read()
    {
        if (!File.Exists(StatePath)) return new State("urn:uuid:" + Guid.NewGuid(), null, []);
        var plaintext = Dpapi.Transform(File.ReadAllBytes(StatePath), false);
        try { return JsonSerializer.Deserialize<State>(plaintext) ?? throw new InvalidDataException("Invalid credentials record."); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private void Save(State state)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        var temp = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, Dpapi.Transform(plaintext, true));
            File.Move(temp, StatePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temp);
        }
    }

    private static State Replace(State state, Account replacement) => state with
    {
        Accounts = state.Accounts.Where(a => a.ClientId != replacement.ClientId).Append(replacement).ToArray()
    };

    private static Account? Active(State state) => state.Accounts.SingleOrDefault(a => a.ClientId == state.ActiveClient);
    private static bool FixedEquals(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    private static string RandomToken() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Decode(string data) => Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/') + new string('=', (4 - data.Length % 4) % 4));
    private static string? Optional(JsonElement source, string key) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Required(JsonElement source, string key) =>
        Optional(source, key) is { Length: > 0 } value ? value : throw new InvalidDataException("Missing ChatGPT OAuth field: " + key);
    private static string TrustedEndpoint(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == "auth.openai.com" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : throw new InvalidDataException("Unexpected ChatGPT OAuth endpoint.");

    private sealed record State(string HostId, string? ActiveClient, Account[] Accounts);
    private sealed record Account(string ClientId, string Subject, string? Email, string? IdToken,
        string? AccessToken = null, string? RefreshToken = null, string? Scopes = null, DateTimeOffset ExpiresAt = default);
    private sealed class OAuthException(string? code, HttpStatusCode status)
        : InvalidOperationException($"ChatGPT authorization service returned {(int)status} ({code switch
        {
            "invalid_grant" => "invalid grant", "invalid_client" => "client setup unavailable",
            "access_denied" => "access declined", _ => "authorization failed"
        }}).")
    {
        public string? Code { get; } = code;
    }
}

internal static class SiwcHttp
{
    public static async Task<JsonElement> GetFromJsonSafeAsync(this HttpClient client, string endpoint, CancellationToken ct)
    {
        using var response = await client.GetAsync(endpoint, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return document.RootElement.Clone();
    }
}
