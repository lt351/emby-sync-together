using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Services;

namespace SyncTogether.Plugin;

public sealed class SyncTogetherService : IService, IRequiresRequest
{
    private readonly ISessionManager _sessionManager;
    private readonly IAuthorizationContext _authorizationContext;
    private readonly IHttpResultFactory _resultFactory;

    public SyncTogetherService(
        ISessionManager sessionManager,
        IAuthorizationContext authorizationContext,
        IHttpResultFactory resultFactory)
    {
        _sessionManager = sessionManager;
        _authorizationContext = authorizationContext;
        _resultFactory = resultFactory;
    }

    public IRequest Request { get; set; } = null!;

    public Task<object> Get(GetSyncTogetherApp request)
    {
        var resourceName = typeof(Plugin).Namespace + ".Web.app.html";
        return _resultFactory.GetStaticResult(
            Request,
            Guid.Empty,
            null,
            null,
            "text/html; charset=utf-8",
            (_, _, _) =>
            {
                Stream stream = typeof(Plugin).Assembly.GetManifestResourceStream(resourceName)
                    ?? throw new InvalidOperationException("Embedded SyncTogether standalone page was not found.");
                return Task.FromResult(new StreamHandler
                {
                    Stream = stream,
                    Length = stream.Length,
                    TotalLength = stream.Length
                });
            },
            null,
            false);
    }

    public object Get(GetSyncTogetherStatus request)
    {
        var auth = GetAuth();
        var allSessions = _sessionManager.Sessions.ToArray();
        var sessionsById = IndexSessions(allSessions);
        SyncRoomStore.Instance.PruneInactiveSessions(
            new HashSet<string>(sessionsById.Keys, StringComparer.OrdinalIgnoreCase));

        var userSessions = allSessions
            .Where(session => session.UserInternalId == auth.UserId)
            .OrderByDescending(session => session.LastActivityDate)
            .ToArray();

        var sessions = userSessions
            .Select(MapSession)
            .ToArray();

        // Only return rooms that already contain one of the caller's own
        // sessions so Status cannot be used to enumerate other users'
        // private rooms or devices.
        var parties = SyncRoomStore.Instance
            .GetRoomsForSessions(userSessions.Select(session => session.Id))
            .Select(room => MapParty(room, sessionsById))
            .ToArray();

        return new SyncTogetherStatusDto
        {
            PluginVersion = Plugin.Instance?.Version.ToString()
                ?? typeof(Plugin).Assembly.GetName().Version?.ToString()
                ?? "0.5.0",
            Sessions = sessions,
            Parties = parties
        };
    }

    public object Post(CreateSyncTogetherParty request)
    {
        var auth = GetAuth();
        var session = GetOwnedSession(auth, request.SessionId);
        EnsureControllable(session);

        var name = NormalizeName(request.Name, auth.User?.Name ?? "Watch Party");
        var room = SyncRoomStore.Instance.CreateRoom(session.Id, name);
        var sessionsById = IndexSessions(_sessionManager.Sessions);

        return new SyncPartyResultDto { Party = MapParty(room, sessionsById) };
    }

    public object Post(JoinSyncTogetherParty request)
    {
        var auth = GetAuth();
        var session = GetOwnedSession(auth, request.SessionId);
        EnsureControllable(session);

        if (string.IsNullOrWhiteSpace(request.PartyId))
        {
            throw new ArgumentException("PartyId is required.", nameof(request));
        }

        var partyId = request.PartyId.Trim();
        var room = SyncRoomStore.Instance.JoinRoom(session.Id, partyId);
        var sessionsById = IndexSessions(_sessionManager.Sessions);

        return new SyncPartyResultDto { Party = MapParty(room, sessionsById) };
    }

    public object Post(LeaveSyncTogetherParty request)
    {
        var auth = GetAuth();
        var session = GetOwnedSession(auth, request.SessionId);
        SyncRoomStore.Instance.LeaveRoom(session.Id);

        return new { Success = true };
    }

    public async Task<SyncResyncResultDto> Post(ResyncSyncTogetherParty request)
    {
        var auth = GetAuth();
        var session = GetOwnedSession(auth, request.SessionId);
        EnsureControllable(session);

        var partyId = request.PartyId?.Trim() ?? string.Empty;
        var currentPartyId = SyncRoomStore.Instance.GetRoomId(session.Id);
        if (string.IsNullOrWhiteSpace(partyId) ||
            !string.Equals(currentPartyId, partyId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The selected session is not a member of this watch party.");
        }

        var synchronizer = PartyPlaybackSynchronizer.Current ??
            throw new InvalidOperationException("The playback synchronizer is not running.");
        var result = await synchronizer.ForceResynchronizeAsync(session)
            .ConfigureAwait(false);

        return new SyncResyncResultDto
        {
            Success = true,
            TargetCount = result.TargetCount,
            LeaderSessionId = result.LeaderSessionId,
            PositionTicks = result.PositionTicks
        };
    }

    private AuthorizationInfo GetAuth()
    {
        var auth = _authorizationContext.GetAuthorizationInfo(Request);
        if (auth.User == null || auth.UserId <= 0)
        {
            throw new UnauthorizedAccessException("A signed-in Emby user is required.");
        }

        return auth;
    }

    private SessionInfo GetOwnedSession(AuthorizationInfo auth, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("SessionId is required.", nameof(sessionId));
        }

        var session = _sessionManager.Sessions.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, sessionId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (session == null)
        {
            throw new ArgumentException("The selected Emby session is no longer active.");
        }

        if (session.UserInternalId != auth.UserId)
        {
            throw new UnauthorizedAccessException(
                "A user may only manage their own playback sessions.");
        }

        return session;
    }

    private static void EnsureControllable(SessionInfo session)
    {
        if (!session.SupportsRemoteControl)
        {
            throw new InvalidOperationException(
                "The selected Emby client does not expose remote playback control.");
        }
    }

    private static string NormalizeName(string? value, string fallback)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? fallback : value!.Trim();
        return normalized.Length <= 64 ? normalized : normalized.Substring(0, 64);
    }

    private static Dictionary<string, SessionInfo> IndexSessions(IEnumerable<SessionInfo> sessions)
    {
        var indexed = new Dictionary<string, SessionInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in sessions)
        {
            if (!string.IsNullOrWhiteSpace(session.Id))
            {
                indexed[session.Id] = session;
            }
        }

        return indexed;
    }

    private static SyncPartyDto MapParty(
        SyncRoomSnapshot room,
        IReadOnlyDictionary<string, SessionInfo> sessionsById)
    {
        var members = new List<SyncSessionDto>(room.SessionIds.Count);
        foreach (var sessionId in room.SessionIds)
        {
            if (sessionsById.TryGetValue(sessionId, out var session))
            {
                members.Add(MapSession(session));
            }
        }

        return new SyncPartyDto
        {
            Id = room.Id,
            Name = room.Name,
            Sessions = members.ToArray()
        };
    }

    private static SyncSessionDto MapSession(SessionInfo session)
    {
        return new SyncSessionDto
        {
            Id = session.Id ?? string.Empty,
            UserId = session.UserId ?? string.Empty,
            UserName = session.UserName ?? string.Empty,
            Client = session.Client ?? string.Empty,
            DeviceName = session.DeviceName ?? string.Empty,
            IsActive = session.IsActive,
            SupportsRemoteControl = session.SupportsRemoteControl,
            PartyId = SyncRoomStore.Instance.GetRoomId(session.Id),
            LastActivityDate = session.LastActivityDate,
            NowPlayingItemId = session.NowPlayingItem?.Id ?? string.Empty,
            NowPlayingName = session.NowPlayingItem?.Name ?? string.Empty,
            PositionTicks = session.PlayState?.PositionTicks ?? 0,
            IsPaused = session.PlayState?.IsPaused ?? false
        };
    }
}
