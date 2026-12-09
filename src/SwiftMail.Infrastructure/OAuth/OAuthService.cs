using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.OAuth;

/// <summary>OAuth 2.0 Authorization Code + PKCE for native apps (RFC 8252) with system browser and loopback redirect.</summary>
public sealed class OAuthService : IOAuthService
{
    private readonly OAuthClientConfigStore _config;
    private readonly IBrowserLauncher _browser;
    private readonly HttpClient _http;
    private readonly ILogger<OAuthService> _log;

    public TimeSpan AuthorizationTimeout { get; set; } = TimeSpan.FromMinutes(5);

    public OAuthService(OAuthClientConfigStore config, IBrowserLauncher browser, HttpClient http, ILogger<OAuthService> log)
    {
        _config = config;
        _browser = browser;
        _http = http;
        _log = log;
    }

    public IReadOnlyList<OAuthProviderInfo> GetProviders()
        => _config.AllProviders().Select(p => new OAuthProviderInfo(p.Id, p.DisplayName, IsConfigured(p.Id), p.ConfigurationHelp)).ToList();

    public bool IsConfigured(string providerId) => _config.FindProvider(providerId) is not null && _config.GetClient(providerId) is not null;

    private (OAuthProviderDefinition Provider, OAuthClientConfig Client) Resolve(string providerId)
    {
        var provider = _config.FindProvider(providerId)
            ?? throw new MailException(MailErrorKind.OAuthNotConfigured, $"Provedor OAuth desconhecido: {providerId}.");
        var client = _config.GetClient(providerId)
            ?? throw new MailException(MailErrorKind.OAuthNotConfigured, $"O OAuth para {provider.DisplayName} não está configurado. {provider.ConfigurationHelp}");
        return (provider, client);
    }

    private static string Endpoint(string url, OAuthClientConfig client)
        => string.IsNullOrWhiteSpace(client.Tenant) ? url : url.Replace("/common/", $"/{Uri.EscapeDataString(client.Tenant)}/", StringComparison.Ordinal);

    public async Task<TokenSet> AuthorizeAsync(string providerId, string? loginHint, CancellationToken ct = default)
    {
        var (provider, client) = Resolve(providerId);
        var verifier = Pkce.CreateVerifier();
        var state = Pkce.CreateState();
        using var listener = new LoopbackRedirectListener();
        var redirectUri = $"http://{provider.RedirectHost}:{listener.Port}/";

        var parameters = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = string.Join(' ', provider.Scopes),
            ["state"] = state,
            ["code_challenge"] = Pkce.CreateChallenge(verifier),
            ["code_challenge_method"] = "S256",
        };
        if (!string.IsNullOrWhiteSpace(loginHint)) parameters["login_hint"] = loginHint;
        foreach (var (k, v) in provider.ExtraAuthorizationParameters) parameters[k] = v;

        var url = Endpoint(provider.AuthorizationEndpoint, client) + "?" + string.Join('&', parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        _browser.Open(new Uri(url));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AuthorizationTimeout);
        IReadOnlyDictionary<string, string> query;
        try
        {
            query = await listener.WaitForCallbackAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MailException(MailErrorKind.Timeout, "Tempo esgotado aguardando a autorização no navegador.");
        }

        if (query.TryGetValue("error", out var error))
        {
            var desc = query.GetValueOrDefault("error_description");
            throw new MailException(error == "access_denied" ? MailErrorKind.AuthorizationRevoked : MailErrorKind.AuthenticationFailed,
                error == "access_denied" ? "A autorização foi negada no navegador." : $"O provedor retornou um erro de autorização: {error} {desc}".Trim());
        }
        if (!query.TryGetValue("state", out var returnedState) || returnedState != state)
            throw new MailException(MailErrorKind.AuthenticationFailed, "Resposta de autorização inválida (state não confere). Tente novamente.");
        if (!query.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
            throw new MailException(MailErrorKind.AuthenticationFailed, "O provedor não retornou um código de autorização.");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = client.ClientId,
            ["code_verifier"] = verifier,
        };
        if (!string.IsNullOrEmpty(client.ClientSecret)) form["client_secret"] = client.ClientSecret;
        var tokens = await PostTokenAsync(Endpoint(provider.TokenEndpoint, client), form, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(tokens.RefreshToken))
            _log.LogWarning("Provider {Provider} returned no refresh token; re-authorization will be needed when the access token expires", providerId);
        return tokens;
    }

    public async Task<TokenSet> RefreshAsync(string providerId, string refreshToken, CancellationToken ct = default)
    {
        var (provider, client) = Resolve(providerId);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = client.ClientId,
        };
        if (!string.IsNullOrEmpty(client.ClientSecret)) form["client_secret"] = client.ClientSecret;
        if (provider.Id == "microsoft") form["scope"] = string.Join(' ', provider.Scopes);
        var tokens = await PostTokenAsync(Endpoint(provider.TokenEndpoint, client), form, ct).ConfigureAwait(false);
        // Most providers do not rotate refresh tokens; keep the existing one.
        if (string.IsNullOrEmpty(tokens.RefreshToken)) tokens.RefreshToken = refreshToken;
        return tokens;
    }

    public async Task RevokeAsync(string providerId, string token, CancellationToken ct = default)
    {
        var provider = _config.FindProvider(providerId);
        if (provider?.RevocationEndpoint is null) return;
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token });
        try
        {
            using var response = await _http.PostAsync(provider.RevocationEndpoint, content, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) _log.LogInformation("Token revocation returned {Status}", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            _log.LogInformation("Token revocation failed: {Message}", ex.Message);
        }
    }

    private async Task<TokenSet> PostTokenAsync(string endpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync(endpoint, content, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MailException(MailErrorKind.Network, "Não foi possível contatar o servidor de autorização. Verifique sua conexão.", ex);
        }
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonElement json;
            try { json = JsonDocument.Parse(body).RootElement; }
            catch (JsonException)
            {
                throw new MailException(MailErrorKind.AuthenticationFailed, $"Resposta inválida do servidor de autorização (HTTP {(int)response.StatusCode}).");
            }
            if (!response.IsSuccessStatusCode)
            {
                var error = json.TryGetProperty("error", out var e) ? e.GetString() : null;
                _log.LogWarning("Token endpoint returned HTTP {Status} ({Error})", (int)response.StatusCode, error);
                if (error is "invalid_grant" || response.StatusCode == HttpStatusCode.Unauthorized && error is "invalid_token")
                    throw new MailException(MailErrorKind.AuthorizationRevoked, "A autorização desta conta expirou ou foi revogada. Autorize a conta novamente.");
                if (error is "invalid_client" or "unauthorized_client")
                    throw new MailException(MailErrorKind.OAuthNotConfigured, "O cliente OAuth configurado foi recusado pelo provedor. Verifique o Client ID e o Client Secret.");
                throw new MailException(MailErrorKind.AuthenticationFailed, $"O servidor de autorização recusou a solicitação ({error ?? ((int)response.StatusCode).ToString()}).");
            }
            var access = json.TryGetProperty("access_token", out var a) ? a.GetString() : null;
            if (string.IsNullOrEmpty(access)) throw new MailException(MailErrorKind.AuthenticationFailed, "O servidor de autorização não retornou um token de acesso.");
            // Some providers send expires_in as a JSON string.
            var expiresIn = 3600;
            if (json.TryGetProperty("expires_in", out var exp))
            {
                if (exp.ValueKind == JsonValueKind.Number && exp.TryGetInt32(out var secs)) expiresIn = secs;
                else if (exp.ValueKind == JsonValueKind.String && int.TryParse(exp.GetString(), out var parsed)) expiresIn = parsed;
            }
            return new TokenSet
            {
                AccessToken = access,
                RefreshToken = json.TryGetProperty("refresh_token", out var r) ? r.GetString() : null,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn),
                Scope = json.TryGetProperty("scope", out var sc) ? sc.GetString() : null,
            };
        }
    }
}
