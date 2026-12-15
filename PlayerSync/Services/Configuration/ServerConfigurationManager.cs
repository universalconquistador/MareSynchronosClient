using Dalamud.Utility;
using MareSynchronos.API.Data;
using MareSynchronos.API.Routes;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace MareSynchronos.Services.Configuration;

public class ServerConfigurationManager
{
    private readonly ServerConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareConfigService _mareConfigService;
    private readonly HttpClientProvider _httpClientProvider;
    private readonly ILogger<ServerConfigurationManager> _logger;
    private readonly MareMediator _mareMediator;
    private readonly NotesConfigService _notesConfig;
    private readonly ServerTagConfigService _serverTagConfig;

    public ServerConfigurationManager(ILogger<ServerConfigurationManager> logger, ServerConfigService configService,
        ServerTagConfigService serverTagConfig, NotesConfigService notesConfig, DalamudUtilService dalamudUtil,
        MareConfigService mareConfigService, HttpClientProvider httpClientProvider, MareMediator mareMediator)
    {
        _logger = logger;
        _configService = configService;
        _serverTagConfig = serverTagConfig;
        _notesConfig = notesConfig;
        _dalamudUtil = dalamudUtil;
        _mareConfigService = mareConfigService;
        _httpClientProvider = httpClientProvider;
        _mareMediator = mareMediator;
        EnsureMainExists();
    }

    public string CurrentApiUrl => EnableGatewayDiscovery && !string.IsNullOrWhiteSpace(ActiveServericeUri)
        ? ActiveServericeUri : _configService.Current.ServerStorage[CurrentServerIndex].ServerUri;

    public string RealApiUrl => _configService.Current.ServerStorage[CurrentServerIndex].ServerUri;

    public ServerStorage CurrentServer => _configService.Current.ServerStorage[CurrentServerIndex];

    public string ActiveServericeUri { get; set; } = null;
    public string? CurrentProxyServer => !string.IsNullOrWhiteSpace(ServiceGatewayProxyHost) ? $"{ServiceGatewayProxyHost}.{ServiceDomain}" : null;

    public string ServiceDomain
    {
        get
        {
            Uri uri = new(_configService.Current.ServerStorage[CurrentServerIndex].ServerUri);
            string host = uri.Host;
            return string.Join('.', host.Split('.').Skip(1));
        }
    }

    public bool EnableGatewayDiscovery
    {
        get
        {
            return _configService.Current.EnableGatewayDiscovery;
        }
        set
        {
            _configService.Current.EnableGatewayDiscovery = value;
            _configService.Save();
        }
    }

    public string ManualGatewaySelection
    {
        get
        {
            return _configService.Current.ManualGatewayServer;
        }
        set
        {
            _configService.Current.ManualGatewayServer = value;
            _configService.Save();
        }
    }

    public bool OverrideGatewaySelection
    {
        get
        {
            return _configService.Current.OverrideGatewaySelection;
        }
        set
        {
            _configService.Current.OverrideGatewaySelection = value;
            _configService.Save();
        }
    }

    public bool UseServiceGatewayProxy
    {
        get
        {
            return _configService.Current.UseServiceGatewayProxy;
        }
        set
        {
            _configService.Current.UseServiceGatewayProxy = value;
            _configService.Save();
        }
    }

    public string ServiceGatewayProxyHost
    {
        get
        {
            return _configService.Current.ServiceGatewayProxyHost;
        }
        set
        {
            _configService.Current.ServiceGatewayProxyHost = value;
            _configService.Save();
        }
    }

    public int CurrentServerIndex
    {
        set
        {
            _configService.Current.CurrentServer = value;
            _configService.Save();
        }
        get
        {
            if (_configService.Current.CurrentServer < 0)
            {
                _configService.Current.CurrentServer = 0;
                _configService.Save();
            }

            // some how users are getting their configs messed up
            if (_configService.Current.CurrentServer >= _configService.Current.ServerStorage.Count)
            {
                _configService.Current.CurrentServer = 0;
                _configService.Save();
            }

            return _configService.Current.CurrentServer;
        }
    }

    public string CurrentPlayerName
    {
        get
        {
            return _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        }
    }

    public string CurrentAuthServiceUri
    {
        get
        {
            var authServiceUri = "";
            if (!string.IsNullOrWhiteSpace(_configService.Current.ServerStorage[CurrentServerIndex].ServerAuth))
            {
                authServiceUri = _configService.Current.ServerStorage[CurrentServerIndex].ServerAuth;
            }
            else
            {
                authServiceUri = ConvertToAuthUrl(_configService.Current.ServerStorage[CurrentServerIndex].ServerUri);
            }

            return authServiceUri;
        }
    }

    public static string ConvertToAuthUrl(string input)
    {
        var builder = new UriBuilder(input)
        {
            Scheme = Uri.UriSchemeHttps,
            Port = -1
        };

        var hostParts = builder.Host.Split('.');
        if (hostParts.Length == 0)
            throw new InvalidOperationException("Host is invalid.");

        hostParts[0] = "auth";
        builder.Host = string.Join('.', hostParts);

        return builder.Uri.ToString();
    }

    public (string OAuthToken, string UID)? GetOAuth2(out bool hasMulti, int serverIdx = -1)
    {
        ServerStorage? currentServer;
        currentServer = serverIdx == -1 ? CurrentServer : GetServerByIndex(serverIdx);
        if (currentServer == null)
        {
            currentServer = new();
            Save();
        }
        hasMulti = false;

        var charaName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var cid = _dalamudUtil.GetCIDAsync().GetAwaiter().GetResult();

        var auth = currentServer.Authentications.FindAll(f => string.Equals(f.CharacterName, charaName) && f.WorldId == worldId);
        if (auth.Count >= 2)
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because multiple ({count}) identical characters.", auth.Count);
            hasMulti = true;
            return null;
        }

        if (auth.Count == 0)
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because no set up characters for {chara} on {world}", charaName, worldId);
            return null;
        }

        if (auth.Single().LastSeenCID != cid)
        {
            auth.Single().LastSeenCID = cid;
            _logger.LogTrace("GetOAuth2 accessed, updating CID for {chara} on {world} to {cid}", charaName, worldId, cid);
            Save();
        }

        if (!string.IsNullOrEmpty(auth.Single().UID) && !string.IsNullOrEmpty(currentServer.OAuthToken))
        {
            _logger.LogTrace("GetOAuth2 accessed, returning {key} ({keyValue}) for {chara} on {world}", auth.Single().UID, string.Join("", currentServer.OAuthToken.Take(10)), charaName, worldId);
            return (currentServer.OAuthToken, auth.Single().UID!);
        }

        _logger.LogTrace("GetOAuth2 accessed, returning null because no UID found for {chara} on {world} or OAuthToken is not configured.", charaName, worldId);

        return null;
    }

    public string? GetSecretKey(out bool hasMulti, int serverIdx = -1)
    {
        ServerStorage? currentServer;
        currentServer = serverIdx == -1 ? CurrentServer : GetServerByIndex(serverIdx);
        if (currentServer == null)
        {
            currentServer = new();
            Save();
        }
        hasMulti = false;

        var charaName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var cid = _dalamudUtil.GetCIDAsync().GetAwaiter().GetResult();
        if (!currentServer.Authentications.Any() && currentServer.SecretKeys.Any())
        {
            currentServer.Authentications.Add(new Authentication()
            {
                CharacterName = charaName,
                WorldId = worldId,
                LastSeenCID = cid,
                SecretKeyIdx = currentServer.SecretKeys.Last().Key,
            });

            Save();
        }

        var auth = currentServer.Authentications.FindAll(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);
        if (auth.Count >= 2)
        {
            _logger.LogTrace("GetSecretKey accessed, returning null because multiple ({count}) identical characters.", auth.Count);
            hasMulti = true;
            return null;
        }

        if (auth.Count == 0)
        {
            _logger.LogTrace("GetSecretKey accessed, returning null because no set up characters for {chara} on {world}", charaName, worldId);
            return null;
        }

        if (auth.Single().LastSeenCID != cid)
        {
            auth.Single().LastSeenCID = cid;
            _logger.LogTrace("GetSecretKey accessed, updating CID for {chara} on {world} to {cid}", charaName, worldId, cid);
            Save();
        }

        if (currentServer.SecretKeys.TryGetValue(auth.Single().SecretKeyIdx, out var secretKey))
        {
            _logger.LogTrace("GetSecretKey accessed, returning {key} ({keyValue}) for {chara} on {world}", secretKey.FriendlyName, string.Join("", secretKey.Key.Take(10)), charaName, worldId);
            return secretKey.Key;
        }

        _logger.LogTrace("GetSecretKey accessed, returning null because no fitting key found for {chara} on {world} for idx {idx}.", charaName, worldId, auth.Single().SecretKeyIdx);

        return null;
    }

    public string[] GetServerApiUrls()
    {
        return _configService.Current.ServerStorage.Select(v => v.ServerUri).ToArray();
    }

    public ServerStorage GetServerByIndex(int idx)
    {
        try
        {
            return _configService.Current.ServerStorage[idx];
        }
        catch
        {
            _configService.Current.CurrentServer = 0;
            EnsureMainExists();
            return CurrentServer!;
        }
    }

    public string GetDiscordUserFromToken(ServerStorage server)
    {
        JwtSecurityTokenHandler handler = new JwtSecurityTokenHandler();
        if (string.IsNullOrEmpty(server.OAuthToken)) return string.Empty;
        try
        {
            var token = handler.ReadJwtToken(server.OAuthToken);
            return token.Claims.First(f => string.Equals(f.Type, "discord_user", StringComparison.Ordinal)).Value!;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read jwt, resetting it");
            server.OAuthToken = null;
            Save();
            return string.Empty;
        }
    }

    public string[] GetServerNames()
    {
        return _configService.Current.ServerStorage.Select(v => v.ServerName).ToArray();
    }

    public bool HasValidConfig()
    {
        return CurrentServer != null && CurrentServer.Authentications.Count > 0;
    }

    public void Save()
    {
        var caller = new StackTrace().GetFrame(1)?.GetMethod()?.ReflectedType?.Name ?? "Unknown";
        _logger.LogDebug("{caller} Calling config save", caller);
        _configService.Save();
    }

    public void SelectServer(int idx)
    {
        _configService.Current.CurrentServer = idx;
        CurrentServer!.FullPause = false;
        Save();
    }

    internal void AddCurrentCharacterToServer(int serverSelectionIndex = -1)
    {
        if (serverSelectionIndex == -1) serverSelectionIndex = CurrentServerIndex;
        var server = GetServerByIndex(serverSelectionIndex);
        if (server.Authentications.Any(c => string.Equals(c.CharacterName, _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult(), StringComparison.Ordinal)
                && c.WorldId == _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult()))
            return;

        server.Authentications.Add(new Authentication()
        {
            CharacterName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult(),
            WorldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult(),
            SecretKeyIdx = !server.UseOAuth2 ? server.SecretKeys.Last().Key : -1,
            LastSeenCID = _dalamudUtil.GetCIDAsync().GetAwaiter().GetResult()
        });
        Save();
    }

    internal void AddEmptyCharacterToServer(int serverSelectionIndex)
    {
        var server = GetServerByIndex(serverSelectionIndex);
        server.Authentications.Add(new Authentication()
        {
            SecretKeyIdx = server.SecretKeys.Any() ? server.SecretKeys.First().Key : -1,
        });
        Save();
    }

    internal void AddOpenPairTag(string tag)
    {
        CurrentServerTagStorage().OpenPairTags.Add(tag);
        _serverTagConfig.Save();
    }

    internal void AddServer(ServerStorage serverStorage)
    {
        _configService.Current.ServerStorage.Add(serverStorage);
        Save();
    }

    internal void AddTag(string tag)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Add(tag);
        _serverTagConfig.Save();
        _mareMediator.Publish(new RefreshUiMessage());
    }

    internal void AddTagForUid(string uid, string tagName)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            tags.Add(tagName);
            _mareMediator.Publish(new RefreshUiMessage());
        }
        else
        {
            CurrentServerTagStorage().UidServerPairedUserTags[uid] = [tagName];
        }

        _serverTagConfig.Save();
    }

    internal bool ContainsOpenPairTag(string tag)
    {
        return CurrentServerTagStorage().OpenPairTags.Contains(tag);
    }

    internal bool ContainsTag(string uid, string tag)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            return tags.Contains(tag, StringComparer.Ordinal);
        }

        return false;
    }

    internal void DeleteServer(ServerStorage selectedServer)
    {
        if (Array.IndexOf(_configService.Current.ServerStorage.ToArray(), selectedServer) <
            _configService.Current.CurrentServer)
        {
            _configService.Current.CurrentServer--;
        }

        _configService.Current.ServerStorage.Remove(selectedServer);
        Save();
    }

    internal string? GetNoteForGid(string gID)
    {
        if (CurrentNotesStorage().GidServerComments.TryGetValue(gID, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }

        return null;
    }

    internal string? GetNoteForUid(string uid)
    {
        if (CurrentNotesStorage().UidServerComments.TryGetValue(uid, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }
        return null;
    }

    internal string? GetProfileNoteForUid(string uid)
    {
        if (CurrentNotesStorage().UidServerProfileNotes.TryGetValue(uid, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }
        return null;
    }

    internal string? GetPauseNoteForUid(string uid) => CurrentNotesStorage().PauseNotes.GetValueOrDefault(uid);

    internal PauseReason GetPauseReasonForUid(string uid)
    {
        if (CurrentNotesStorage().PausedUids.TryGetValue(uid, out var reason))
        {
            return reason;
        }
        return PauseReason.None;
    }

    internal Dictionary<string, DateTimeOffset> GetPendingPausedPairUIDs()
    {
        try
        {
            return CurrentNotesStorage().PendingPausedPairs;
        }
        catch
        {
            return [];
        }
    }

    internal string? GetPendingRequestNameForIdent(string ident)
    {
        if (CurrentNotesStorage().PendingRequests.TryGetValue(ident, out var name))
        {
            return name;
        }
        return null;
    }

    internal List<string> GetAllPendingPairRequestIdent()
    {
        return CurrentNotesStorage().PendingRequests.Keys.ToList();
    }

    internal bool IsUidBlacklistedForPairRequest(string uid)
    {
        return CurrentNotesStorage().PairingBlacklistUids.Contains(uid);
    }

    internal HashSet<string> GetServerAvailablePairTags()
    {
        return CurrentServerTagStorage().ServerAvailablePairTags;
    }

    internal Dictionary<string, List<string>> GetUidServerPairedUserTags()
    {
        return CurrentServerTagStorage().UidServerPairedUserTags;
    }

    internal HashSet<string> GetUidsForTag(string tag)
    {
        return CurrentServerTagStorage().UidServerPairedUserTags.Where(p => p.Value.Contains(tag, StringComparer.Ordinal)).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
    }

    internal bool HasTags(string uid)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            return tags.Any();
        }

        return false;
    }

    internal List<string> GetAllBlacklistUidForPairRequest()
    {
        return CurrentNotesStorage().PairingBlacklistUids.ToList();
    }

    internal void RemoveCharacterFromServer(int serverSelectionIndex, Authentication item)
    {
        var server = GetServerByIndex(serverSelectionIndex);
        server.Authentications.Remove(item);
        Save();
    }

    internal void RemoveOpenPairTag(string tag)
    {
        CurrentServerTagStorage().OpenPairTags.Remove(tag);
        _serverTagConfig.Save();
    }

    internal void RemoveTag(string tag)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Remove(tag);
        foreach (var uid in GetUidsForTag(tag))
        {
            RemoveTagForUid(uid, tag, save: false);
        }
        _serverTagConfig.Save();
        _mareMediator.Publish(new RefreshUiMessage());
    }

    internal void RemoveTagForUid(string uid, string tagName, bool save = true)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            tags.Remove(tagName);

            if (save)
            {
                _serverTagConfig.Save();
                _mareMediator.Publish(new RefreshUiMessage());
            }
        }
    }

    internal void RemovePauseReasonForUid(string uid)
    {
        var notes = CurrentNotesStorage();
        var removedReason = notes.PausedUids.Remove(uid);
        var removedNote = notes.PauseNotes.Remove(uid);
        if (removedReason || removedNote)
        {
            _notesConfig.Save();
        }
    }

    internal void RemovePendingPauseForUid(string uid)
    {
        if (CurrentNotesStorage().PendingPausedPairs.Remove(uid))
        {
            _notesConfig.Save();
        }
    }

    internal void RemovePendingRequestForIdent(string ident)
    {
        CurrentNotesStorage().PendingRequests.Remove(ident);
        _notesConfig.Save();
    }

    internal void RemovePairingRequestBlacklistUid(string uid)
    {
        CurrentNotesStorage().PairingBlacklistUids.Remove(uid);
        _notesConfig.Save();
    }

    internal void RenameTag(string oldName, string newName)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Remove(oldName);
        CurrentServerTagStorage().ServerAvailablePairTags.Add(newName);
        foreach (var existingTags in CurrentServerTagStorage().UidServerPairedUserTags.Select(k => k.Value))
        {
            if (existingTags.Remove(oldName))
                existingTags.Add(newName);
        }
    }

    public void SaveNotes()
    {
        _notesConfig.Save();
    }

    internal void SetNoteForGid(string gid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(gid)) return;

        CurrentNotesStorage().GidServerComments[gid] = note;
        if (save)
            _notesConfig.Save();
    }

    internal void SetNoteForUid(string uid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(uid)) return;

        CurrentNotesStorage().UidServerComments[uid] = note;
        if (save)
            _notesConfig.Save();
    }

    internal void SetPauseReasonForUid(string uid, PauseReason reason, bool save = true, string? pauseNote = null)
    {
        if (string.IsNullOrEmpty(uid)) return;

        var notes = CurrentNotesStorage();
        notes.PausedUids[uid] = reason;
        if (reason is PauseReason.Manual or PauseReason.Permanent)
        {
            notes.PauseNotes[uid] = string.IsNullOrWhiteSpace(pauseNote) ? string.Empty : pauseNote;
        }
        else
        {
            notes.PauseNotes.Remove(uid);
        }

        if (save)
            _notesConfig.Save();
    }

    internal void SetPauseReasonForUid(List<string> uids, PauseReason reason, bool save = true)
    {
        if (uids.Count == 0) return;

        foreach (string uid in uids)
        {
            SetPauseReasonForUid(uid, reason, save: false);
        }
        if (save)
            _notesConfig.Save();
    }

    internal void SetPauseTimeoutForUid(string uid, PauseDuration pairPauseDuration)
    {
        if (string.IsNullOrEmpty(uid)) return;
        int minutes = (int)pairPauseDuration;
        if (minutes <= 0) return;

        var pauseDuration = TimeSpan.FromMinutes(minutes);

        CurrentNotesStorage().PendingPausedPairs[uid] = DateTimeOffset.UtcNow.Add(pauseDuration);
        _notesConfig.Save();
    }

    internal void AddPendingRequestForIdent(string ident, string name)
    {
        CurrentNotesStorage().PendingRequests[ident] = name;
        _notesConfig.Save();
    }

    internal void AddPairingRequestBlacklistUid(string uid)
    {
        var currentList = CurrentNotesStorage().PairingBlacklistUids;
        if (!currentList.Contains(uid))
        {
            currentList.Add(uid);
            _notesConfig.Save();
        }
    }

    internal void SetProfileNoteForUid(string uid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(uid)) return;

        CurrentNotesStorage().UidServerProfileNotes[uid] = note;
        if (save)
            _notesConfig.Save();
    }

    internal void AutoPopulateNoteForUid(string uid, string note)
    {
        if (!_mareConfigService.Current.AutoPopulateEmptyNotesFromCharaName
            || GetNoteForUid(uid) != null)
            return;

        SetNoteForUid(uid, note, save: true);
    }

    public ServerNotesStorage CurrentNotesStorage()
    {
        var notes = _notesConfig.Current.ServerNotes;
        var service = RealApiUrl;
        if (!notes.TryGetValue(service, out var storage))
        {
            storage = new();
            notes[service] = storage;
        }

        return storage;
    }

    private ServerTagStorage CurrentServerTagStorage()
    {
        TryCreateCurrentServerTagStorage();
        return _serverTagConfig.Current.ServerTagStorage[RealApiUrl];
    }

    private void EnsureMainExists()
    {
        var servers = _configService.Current.ServerStorage;
        var selected = servers.ElementAtOrDefault(_configService.Current.CurrentServer);
        var main = servers.Find(server => string.Equals(server.ServerUri, ApiController.MainServiceUri, StringComparison.OrdinalIgnoreCase));

        if (main == null)
        {
            servers.Insert(0, new ServerStorage { ServerUri = ApiController.MainServiceUri, ServerName = ApiController.MainServer, UseOAuth2 = true });
        }
        else if (main != servers[0])
        {
            servers.Remove(main);
            servers.Insert(0, main);
        }

        _configService.Current.CurrentServer = selected == null ? 0 : servers.IndexOf(selected);
        Save();
    }

    private void TryCreateCurrentServerTagStorage()
    {
        if (!_serverTagConfig.Current.ServerTagStorage.ContainsKey(RealApiUrl))
        {
            _serverTagConfig.Current.ServerTagStorage[RealApiUrl] = new();
        }
    }

    public async Task<Dictionary<string, string>> GetUIDsWithDiscordToken(string serverUri, string token)
    {
        try
        {
            //var baseUri = serverUri.Replace("wss://", "https://").Replace("ws://", "http://");
            var oauthCheckUri = MareAuth.GetUIDsFullPath(new Uri(serverUri));
            var httpClient = _httpClientProvider.GetHttpClient();
            var response = await httpClient.GetWithBearerAuthAsync(oauthCheckUri, token).ConfigureAwait(false);
            var responseStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(responseStream).ConfigureAwait(false) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure getting UIDs");
            return [];
        }
    }

    public async Task<Uri?> CheckDiscordOAuth(string serverUri)
    {
        try
        {
            //var baseUri = serverUri.Replace("wss://", "https://").Replace("ws://", "http://");
            //var authUri = ApiController.ConvertToAuthUrl(serverUri);
            var oauthCheckUri = MareAuth.GetDiscordOAuthEndpointFullPath(new Uri(serverUri));
            var httpClient = _httpClientProvider.GetHttpClient();
            var response = await httpClient.GetFromJsonAsync<Uri?>(oauthCheckUri).ConfigureAwait(false);
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure checking for Discord Auth");
            return null;
        }
    }

    public async Task<string?> GetDiscordOAuthToken(Uri discordAuthUri, string serverUri, CancellationToken token)
    {
        var sessionId = BitConverter.ToString(RandomNumberGenerator.GetBytes(64)).Replace("-", "").ToLower();
        Util.OpenLink(discordAuthUri.ToString() + "?sessionId=" + sessionId);

        string? discordToken = null;
        using CancellationTokenSource timeOutCts = new();
        timeOutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeOutCts.Token, token);
        try
        {
            //var baseUri = serverUri.Replace("wss://", "https://").Replace("ws://", "http://");
            var oauthCheckUri = MareAuth.GetDiscordOAuthTokenFullPath(new Uri(serverUri), sessionId);
            var httpClient = _httpClientProvider.GetHttpClient();
            var response = await httpClient.GetAsync(oauthCheckUri, linkedCts.Token).ConfigureAwait(false);
            discordToken = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure getting Discord Token");
            return null;
        }

        if (discordToken == null)
            return null;

        return discordToken;
    }

    public HttpTransportType GetTransport()
    {
        return CurrentServer.HttpTransportType;
    }

    public void SetTransportType(HttpTransportType httpTransportType)
    {
        CurrentServer.HttpTransportType = httpTransportType;
        Save();
    }
}

internal static class HttpClientExtensions
{
    public static Task<HttpResponseMessage> GetWithBearerAuthAsync(this HttpClient client, Uri? requestUri, string? bearerToken, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client.SendAsync(request);
    }
}