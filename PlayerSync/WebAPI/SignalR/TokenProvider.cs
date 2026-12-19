using MareSynchronos.API.Routes;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Reflection;

namespace MareSynchronos.WebAPI.SignalR;

public sealed class TokenProvider : IDisposable, IMediatorSubscriber
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly HttpClientProvider _httpClientProvider;
    private readonly ILogger<TokenProvider> _logger;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ConcurrentDictionary<JwtIdentifier, (string Value, DateTime ValidUntilUtc)> _tokenCache = new();
    private bool _hasNotifiedOfRefresh = false;

    public TokenProvider(ILogger<TokenProvider> logger, ServerConfigurationManager serverManager, DalamudUtilService dalamudUtil, MareMediator mareMediator, HttpClientProvider httpClientProvider)
    {
        _logger = logger;
        _serverManager = serverManager;
        _dalamudUtil = dalamudUtil;
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        Mediator = mareMediator;
        _httpClientProvider = httpClientProvider;
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) =>
        {
            _lastJwtIdentifier = null;
            _tokenCache.Clear();
        });
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) =>
        {
            _lastJwtIdentifier = null;
            _tokenCache.Clear();
        });
    }

    public MareMediator Mediator { get; }

    private volatile JwtIdentifier? _lastJwtIdentifier;

    internal DateTime? CurrentTokenValidUntilUtc
    {
        get
        {
            var identifier = _lastJwtIdentifier;

            return identifier != null && _tokenCache.TryGetValue(identifier, out var token) && string.Equals(identifier.ApiUrl, _serverManager.RealApiUrl, StringComparison.Ordinal) ? token.ValidUntilUtc : null;
        }
    }

    public void Dispose()
    {
        Mediator.UnsubscribeAll(this);
    }

    public async Task<string> GetNewToken(bool isRenewal, JwtIdentifier identifier, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cachedToken = isRenewal ? _tokenCache[identifier] : default;
        var authUri = new Uri(_serverManager.CurrentAuthServiceUri);
        using var request = new HttpRequestMessage();
        if (isRenewal)
        {
            _hasNotifiedOfRefresh = false;
            request.Method = HttpMethod.Get;
            request.RequestUri = MareAuth.RenewTokenFullPath(authUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cachedToken.Value);
        }
        else if (_serverManager.CurrentServer.UseOAuth2)
        {
            request.Method = HttpMethod.Post;
            request.RequestUri = MareAuth.AuthWithOauthFullPath(authUri);
            request.Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("uid", identifier.UID),
                new KeyValuePair<string, string>("charaIdent", identifier.CharaHash)
            ]);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identifier.SecretKeyOrOAuth);
        }
        else
        {
            request.Method = HttpMethod.Post;
            request.RequestUri = MareAuth.AuthFullPath(authUri);
            request.Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("auth", identifier.SecretKeyOrOAuth.GetHash256()),
                new KeyValuePair<string, string>("charaIdent", identifier.CharaHash)
            ]);
        }

        string response = string.Empty;
        var endpoint = request.RequestUri.AbsolutePath;
        _logger.LogInformation("Sending authentication request to {endpoint}", endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var timer = Stopwatch.StartNew();
        try
        {
            var httpClient = _httpClientProvider.GetHttpClient();
            using var result = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response = await result.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            result.EnsureSuccessStatusCode();
            _logger.LogInformation("Authentication request to {endpoint} completed in {elapsedMs} ms", endpoint, timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (isRenewal)
            {
                _tokenCache.TryRemove(new(identifier, cachedToken));
            }
            _logger.LogWarning("Authentication request to {endpoint} timed out after {elapsedMs} ms", endpoint, timer.ElapsedMilliseconds);
            throw new HttpRequestException("Authentication request timed out", ex);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            if (isRenewal)
            {
                _tokenCache.TryRemove(new(identifier, cachedToken));
            }

            _logger.LogError(ex, "Authentication request to {Endpoint} failed after {ElapsedMs} ms", endpoint, timer.ElapsedMilliseconds);

            if (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                if (isRenewal)
                    Mediator.Publish(new NotificationMessage("Error refreshing token", "Your authentication token could not be renewed. Try reconnecting to PlayerSync manually.",
                    NotificationType.Error));
                else
                    Mediator.Publish(new NotificationMessage("Error generating token", $"Your authentication token could not be generated. Check PlayerSync Main UI ({CommandAlias.Active} in chat) to see the error message.",
                    NotificationType.Error));
                Mediator.Publish(new DisconnectedMessage());
                throw new MareAuthFailureException(response);
            }

            throw;
        }

        var handler = new JwtSecurityTokenHandler();
        var jwtToken = handler.ReadJwtToken(response);
        var validUntil = jwtToken.ValidTo;
        _logger.LogDebug("GetNewToken: Valid until {date}, ValidClaim until {date}", jwtToken.ValidTo,
                new DateTime(long.Parse(jwtToken.Claims.Single(c => string.Equals(c.Type, "expiration_date", StringComparison.Ordinal)).Value), DateTimeKind.Utc));
        var dateTimeMinus10 = DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(10));
        var dateTimePlus10 = DateTime.UtcNow.Add(TimeSpan.FromMinutes(10));
        var tokenTime = validUntil.Subtract(TimeSpan.FromHours(6));
        if (tokenTime <= dateTimeMinus10 || tokenTime >= dateTimePlus10)
        {
            if (isRenewal)
            {
                _tokenCache.TryRemove(new(identifier, cachedToken));
            }
            Mediator.Publish(new NotificationMessage("Invalid system clock", "The clock of your computer is invalid. " +
                "PlayerSync will not function properly if the time zone is not set correctly. " +
                "Please set your computers time zone correctly and keep your clock synchronized with the internet.",
                NotificationType.Error));
            throw new InvalidOperationException($"JwtToken is behind DateTime.UtcNow, DateTime.UtcNow is possibly wrong. DateTime.UtcNow is {DateTime.UtcNow}, JwtToken.ValidTo is {jwtToken.ValidTo}");
        }
        _tokenCache[identifier] = (response, validUntil);

        return response;
    }

    private Task<JwtIdentifier?> GetIdentifier(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_dalamudUtil.IsZoning)
        {
            return Task.FromResult(_lastJwtIdentifier);
        }

        return _dalamudUtil.RunOnFrameworkThread(() => GetIdentifierOnFramework(ct), ct);
    }

    private JwtIdentifier? GetIdentifierOnFramework(CancellationToken ct)
    {

        JwtIdentifier jwtIdentifier;
        try
        {
            // this throws if it's called while zoning, should probably just call this once on login and store in the API controller
            var playerIdentifier = _dalamudUtil.GetHashedCIDFromPlayerPointer();

            if (string.IsNullOrEmpty(playerIdentifier))
            {
                _logger.LogTrace("GetIdentifier: PlayerIdentifier was null, returning last identifier {identifier}", _lastJwtIdentifier);
                return _lastJwtIdentifier;
            }

            if (_serverManager.CurrentServer.UseOAuth2)
            {
                var (OAuthToken, UID) = _serverManager.GetOAuth2(out _) ?? throw new InvalidOperationException("Requested OAuth2 but received null");

                jwtIdentifier = new(_serverManager.RealApiUrl, playerIdentifier, UID, OAuthToken);
            }
            else
            {
                var secretKey = _serverManager.GetSecretKey(out _) ?? throw new InvalidOperationException("Requested SecretKey but received null");

                jwtIdentifier = new(_serverManager.RealApiUrl, playerIdentifier, string.Empty, secretKey);
            }
            _lastJwtIdentifier = jwtIdentifier;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (_lastJwtIdentifier == null)
            {
                _logger.LogError("GetIdentifier: No last identifier found, aborting");
                return null;
            }

            _logger.LogWarning(ex, "GetIdentifier: Could not get JwtIdentifier for some reason or another, reusing last identifier {identifier}", _lastJwtIdentifier);
            jwtIdentifier = _lastJwtIdentifier;
        }

        _logger.LogDebug("GetIdentifier: Using identifier {identifier}", jwtIdentifier);
        return jwtIdentifier;
    }

    public async Task<string?> GetToken(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _dalamudUtil.ApplicationStopping);
        JwtIdentifier? jwtIdentifier = await GetIdentifier(linked.Token).ConfigureAwait(false);
        if (jwtIdentifier == null) return null;

        if (_tokenCache.TryGetValue(jwtIdentifier, out var token))
        {
            return token.Value;
        }

        throw new InvalidOperationException("No token present");
    }

    public async Task<string?> GetOrUpdateToken(CancellationToken ct)
    {
        JwtIdentifier? jwtIdentifier = await GetIdentifier(ct).ConfigureAwait(false);
        if (jwtIdentifier == null) return null;

        bool renewal = false;
        if (_tokenCache.TryGetValue(jwtIdentifier, out var token))
        {
            var now = DateTime.UtcNow;
            var validUntil = token.ValidUntilUtc;
            if (!_hasNotifiedOfRefresh && now >= validUntil.Subtract(TimeSpan.FromMinutes(10)) && now < validUntil)
            {
                _hasNotifiedOfRefresh = true;
                Mediator.Publish(new NotificationMessage("Token Refresh", "Your PlayerSync token will refresh in about 5 minutes.", NotificationType.Token));
            }
            if (validUntil == DateTime.MinValue || validUntil.Subtract(TimeSpan.FromMinutes(5)) > now)
            {
                return token.Value;
            }

            _logger.LogDebug("GetOrUpdate: Cached token requires renewal, token valid to: {valid}, UtcTime is {utcTime}", validUntil, now);
            
            renewal = true;
        }
        else
        {
            _logger.LogDebug("GetOrUpdate: Did not find token in cache, requesting a new one");
        }

        _logger.LogTrace("GetOrUpdate: Getting new token");
        return await GetNewToken(renewal, jwtIdentifier, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryUpdateOAuth2LoginTokenAsync(ServerStorage currentServer, CancellationToken ct, bool forced = false)
    {
        ct.ThrowIfCancellationRequested();
        var original = currentServer.OAuthToken;
        if (string.IsNullOrEmpty(original) || currentServer != _serverManager.CurrentServer)
        {
            return false;
        }

        var handler = new JwtSecurityTokenHandler();
        if (!handler.CanReadToken(original))
        {
            return false;
        }
        var jwt = handler.ReadJwtToken(original);
        if (!forced)
        {
            if (jwt.ValidTo == DateTime.MinValue || jwt.ValidTo.Subtract(TimeSpan.FromDays(7)) > DateTime.UtcNow)
            {
                return true;
            }
            if (jwt.ValidTo < DateTime.UtcNow)
            {
                return false;
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var tokenUri = MareAuth.RenewOAuthTokenFullPath(new Uri(_serverManager.CurrentAuthServiceUri));
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", original);
        var httpClient = _httpClientProvider.GetHttpClient();
        using var result = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
        var rejected = result.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
        string? newToken = null;
        if (!rejected)
        {
            result.EnsureSuccessStatusCode();
            newToken = await result.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!handler.CanReadToken(newToken) || handler.ReadJwtToken(newToken).ValidTo <= DateTime.UtcNow)
            {
                throw new HttpRequestException("Invalid OAuth2 renewal response");
            }
        }

        timeout.Token.ThrowIfCancellationRequested();
        lock (currentServer)
        {
            if (currentServer != _serverManager.CurrentServer || !string.Equals(currentServer.OAuthToken, original, StringComparison.Ordinal))
            {
                throw new OperationCanceledException("OAuth2 settings changed during renewal", ct);
            }

            currentServer.OAuthToken = newToken;
            _serverManager.Save();
        }

        return !rejected;
    }
}