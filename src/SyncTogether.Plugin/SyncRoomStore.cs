using System;
using System.Collections.Generic;
using System.Linq;

namespace SyncTogether.Plugin;

/// <summary>
/// Manages watch-party room membership in memory independently of Emby's
/// internal Party API, avoiding breaking PartyInfo/PartyEventArgs changes
/// and native relay conflicts in Emby 4.11+.
/// </summary>
public sealed class SyncRoomStore
{
    public static SyncRoomStore Instance { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, SyncRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sessionToRoom = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, string>? SessionJoined;

    public event Action<string, string>? SessionLeft;

    public SyncRoomSnapshot CreateRoom(string sessionId, string name)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("SessionId is required.", nameof(sessionId));
        }

        var normalizedSessionId = sessionId.Trim();
        var normalizedName = string.IsNullOrWhiteSpace(name) ? "Watch Party" : name.Trim();

        string? previousRoomId;
        SyncRoomSnapshot created;

        lock (_gate)
        {
            previousRoomId = RemoveSessionLocked(normalizedSessionId);

            var roomId = Guid.NewGuid().ToString("N");
            var room = new SyncRoom(roomId, normalizedName);
            room.SessionIds.Add(normalizedSessionId);

            _rooms[roomId] = room;
            _sessionToRoom[normalizedSessionId] = roomId;
            created = room.ToSnapshot();
        }

        if (previousRoomId != null)
        {
            SessionLeft?.Invoke(previousRoomId, normalizedSessionId);
        }

        SessionJoined?.Invoke(created.Id, normalizedSessionId);
        return created;
    }

    public SyncRoomSnapshot JoinRoom(string sessionId, string roomId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("SessionId is required.", nameof(sessionId));
        }

        if (string.IsNullOrWhiteSpace(roomId))
        {
            throw new ArgumentException("PartyId is required.", nameof(roomId));
        }

        var normalizedSessionId = sessionId.Trim();
        var normalizedRoomId = roomId.Trim();

        string? previousRoomId = null;
        bool newlyJoined = false;
        SyncRoomSnapshot snapshot;

        lock (_gate)
        {
            if (!_rooms.TryGetValue(normalizedRoomId, out var targetRoom))
            {
                throw new ArgumentException("房间不存在或已关闭，请确认口令是否正确。", nameof(roomId));
            }

            if (_sessionToRoom.TryGetValue(normalizedSessionId, out var existingRoomId))
            {
                if (string.Equals(existingRoomId, targetRoom.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return targetRoom.ToSnapshot();
                }

                previousRoomId = RemoveSessionLocked(normalizedSessionId);
            }

            targetRoom.SessionIds.Add(normalizedSessionId);
            _sessionToRoom[normalizedSessionId] = targetRoom.Id;
            newlyJoined = true;
            snapshot = targetRoom.ToSnapshot();
        }

        if (previousRoomId != null)
        {
            SessionLeft?.Invoke(previousRoomId, normalizedSessionId);
        }

        if (newlyJoined)
        {
            SessionJoined?.Invoke(snapshot.Id, normalizedSessionId);
        }

        return snapshot;
    }

    public bool LeaveRoom(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        var normalizedSessionId = sessionId.Trim();
        string? previousRoomId;

        lock (_gate)
        {
            previousRoomId = RemoveSessionLocked(normalizedSessionId);
        }

        if (previousRoomId != null)
        {
            SessionLeft?.Invoke(previousRoomId, normalizedSessionId);
            return true;
        }

        return false;
    }

    public string GetRoomId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        lock (_gate)
        {
            return _sessionToRoom.TryGetValue(sessionId!.Trim(), out var roomId)
                ? roomId
                : string.Empty;
        }
    }

    public bool TryGetRoomId(string? sessionId, out string roomId)
    {
        roomId = GetRoomId(sessionId);
        return !string.IsNullOrWhiteSpace(roomId);
    }

    public IReadOnlyList<string> GetRoomSessionIds(string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId))
        {
            return Array.Empty<string>();
        }

        lock (_gate)
        {
            return _rooms.TryGetValue(roomId.Trim(), out var room)
                ? room.SessionIds.ToArray()
                : Array.Empty<string>();
        }
    }

    public IReadOnlyList<SyncRoomSnapshot> GetRoomsForSessions(IEnumerable<string> sessionIds)
    {
        var idSet = new HashSet<string>(
            sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        if (idSet.Count == 0)
        {
            return Array.Empty<SyncRoomSnapshot>();
        }

        lock (_gate)
        {
            var matchedRoomIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sessionId in idSet)
            {
                if (_sessionToRoom.TryGetValue(sessionId, out var roomId))
                {
                    matchedRoomIds.Add(roomId);
                }
            }

            return matchedRoomIds
                .Select(roomId => _rooms.TryGetValue(roomId, out var room) ? room.ToSnapshot() : null)
                .Where(snapshot => snapshot != null)
                .Cast<SyncRoomSnapshot>()
                .ToArray();
        }
    }

    public void PruneInactiveSessions(ISet<string> activeSessionIds)
    {
        List<(string RoomId, string SessionId)> removed = new();

        lock (_gate)
        {
            var staleSessionIds = _sessionToRoom.Keys
                .Where(sessionId => !activeSessionIds.Contains(sessionId))
                .ToArray();

            foreach (var staleSessionId in staleSessionIds)
            {
                var roomId = RemoveSessionLocked(staleSessionId);
                if (roomId != null)
                {
                    removed.Add((roomId, staleSessionId));
                }
            }
        }

        foreach (var (roomId, sessionId) in removed)
        {
            SessionLeft?.Invoke(roomId, sessionId);
        }
    }

    private string? RemoveSessionLocked(string sessionId)
    {
        if (!_sessionToRoom.TryGetValue(sessionId, out var roomId))
        {
            return null;
        }

        _sessionToRoom.Remove(sessionId);

        if (_rooms.TryGetValue(roomId, out var room))
        {
            room.SessionIds.Remove(sessionId);
            if (room.SessionIds.Count == 0)
            {
                _rooms.Remove(roomId);
            }
        }

        return roomId;
    }

    private sealed class SyncRoom
    {
        public SyncRoom(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public string Id { get; }

        public string Name { get; }

        public HashSet<string> SessionIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public SyncRoomSnapshot ToSnapshot()
        {
            return new SyncRoomSnapshot(Id, Name, SessionIds.ToArray());
        }
    }
}

public sealed class SyncRoomSnapshot
{
    public SyncRoomSnapshot(string id, string name, IReadOnlyList<string> sessionIds)
    {
        Id = id;
        Name = name;
        SessionIds = sessionIds;
    }

    public string Id { get; }

    public string Name { get; }

    public IReadOnlyList<string> SessionIds { get; }
}
