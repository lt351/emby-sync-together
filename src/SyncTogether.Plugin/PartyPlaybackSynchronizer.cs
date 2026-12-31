using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;

namespace SyncTogether.Plugin;

/// <summary>
/// Adds the playback relay that Emby's Party API does not provide by itself.
/// </summary>
public sealed class PartyPlaybackSynchronizer : IServerEntryPoint
{
    private const long SoftDriftTicks = TimeSpan.TicksPerMillisecond * 1500;
    private const long HardDriftTicks = TimeSpan.TicksPerSecond * 3;
    private const int SoftDriftConfirmations = 2;
    private static readonly TimeSpan DriftCheckInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SeekCooldown = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MaxPositionExtrapolationAge = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SuppressionLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PlaybackTransitionLifetime = TimeSpan.FromSeconds(15);

    private readonly ISessionManager _sessionManager;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, PartyRelayState> _partyStates =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _suppressions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PlaybackTransition> _playbackTransitions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PlaybackPositionSnapshot> _positionSnapshots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seekCooldowns =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public static PartyPlaybackSynchronizer? Current { get; private set; }

    public PartyPlaybackSynchronizer(ISessionManager sessionManager, ILogger logger)
    {
        _sessionManager = sessionManager;
        _logger = logger;
        Current = this;
    }

    public async Task<PartyResyncResult> ForceResynchronizeAsync(SessionInfo requester)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PartyPlaybackSynchronizer));
        }

        if (!TryGetPartyId(requester, out var partyId))
        {
            throw new InvalidOperationException("The selected session is not in a watch party.");
        }

        var state = _partyStates.GetOrAdd(partyId, _ => new PartyRelayState());
        await state.Gate.WaitAsync(_stopping.Token).ConfigureAwait(false);
        try
        {
            var source = ResolveResyncSource(partyId, state, requester);
            if (source?.FullNowPlayingItem == null)
            {
                throw new InvalidOperationException(
                    "No device in this watch party is currently playing anything.");
            }

            var item = source.FullNowPlayingItem;
            var now = DateTimeOffset.UtcNow;
            state.LeaderSessionId = source.Id;
            state.LastDriftCheck = now;
            var positionTicks = EstimateLivePositionTicks(
                source.Id, item.InternalId, source.PlayState?.PositionTicks, now);
            var sourcePaused = source.PlayState?.IsPaused ?? false;
            var targets = GetPartySessions(partyId)
                .Where(target => !SameSession(source, target) && IsControllable(target))
                .ToArray();

            foreach (var target in targets)
            {
                state.DriftBreaches.TryRemove(target.Id, out _);
                if (target.FullNowPlayingItem?.InternalId == item.InternalId)
                {
                    if (positionTicks.HasValue)
                    {
                        await SendPlaystateAsync(
                                source, target, PlaystateCommand.Seek, positionTicks,
                                RelayEvent.StateChange)
                            .ConfigureAwait(false);
                    }

                    await AlignPauseStateAsync(source, target, sourcePaused)
                        .ConfigureAwait(false);
                }
                else
                {
                    // The in-flight guard exists to stop automatic relays from
                    // restarting remote playback. An explicit calibration must
                    // still get through, otherwise the button reports success
                    // while doing nothing for up to 15 seconds.
                    CancelPlaybackTransition(target.Id);
                    await BringTargetToPlaybackAsync(
                            source,
                            target,
                            item,
                            positionTicks,
                            source.PlayState?.MediaSourceId,
                            sourcePaused)
                        .ConfigureAwait(false);
                }
            }

            _logger.Info(
                "SyncTogether manually calibrated {0} target(s) from {1}",
                targets.Length, source.DeviceName);
            return new PartyResyncResult(
                targets.Length, source.Id, positionTicks.GetValueOrDefault());
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>
    /// Picks the party member that calibration should copy playback from. The
    /// member who notices drift is usually the one that is *not* playing, so
    /// falling back to another playing member keeps the button useful from
    /// either side of the room.
    /// </summary>
    private SessionInfo? ResolveResyncSource(
        string partyId,
        PartyRelayState state,
        SessionInfo requester)
    {
        var members = GetPartySessions(partyId).ToArray();
        if (IsPlaying(requester) &&
            members.Any(member => SameSession(member, requester)))
        {
            return requester;
        }

        return members.FirstOrDefault(member =>
                   IsPlaying(member) &&
                   string.Equals(member.Id, state.LeaderSessionId,
                       StringComparison.OrdinalIgnoreCase)) ??
               members.Where(IsPlaying)
                   .OrderByDescending(member => member.LastActivityDate)
                   .FirstOrDefault();
    }

    public void Run()
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _sessionManager.SessionEnded += OnSessionEnded;
        SyncRoomStore.Instance.SessionJoined += OnSessionJoinedRoom;
        SyncRoomStore.Instance.SessionLeft += OnSessionLeftRoom;
        _logger.Info("SyncTogether playback relay started", Array.Empty<object>());
    }

    private void OnPlaybackStart(object sender, PlaybackProgressEventArgs e)
    {
        if (!TryGetPartyId(e.Session, out var partyId) ||
            e.Item == null)
        {
            return;
        }

        var item = e.Item;
        var positionTicks = e.PlaybackPositionTicks ?? e.Session.PlayState?.PositionTicks;
        var mediaSourceId = e.MediaSourceId ?? e.Session.PlayState?.MediaSourceId;
        var paused = e.IsPaused || (e.Session.PlayState?.IsPaused ?? false);
        RecordPositionSnapshot(e.Session.Id, item.InternalId, positionTicks, paused);

        // A remote PlayNow command can make Emby Web report more than one
        // start while it tears down the old player and waits for an external
        // transcode. Treat every matching report inside the transition window
        // as an acknowledgement instead of relaying it back to the sender.
        if (IsExpectedPlaybackTransition(e.Session.Id, item.InternalId))
        {
            return;
        }

        CancelPlaybackTransition(e.Session.Id);

        QueuePartyWork(partyId, state => RelayPlaybackAsync(
            partyId,
            state,
            e.Session,
            item,
            positionTicks,
            mediaSourceId,
            paused));
    }

    private void OnPlaybackProgress(object sender, PlaybackProgressEventArgs e)
    {
        if (!TryGetPartyId(e.Session, out var partyId))
        {
            return;
        }

        var itemId = e.Item?.InternalId ?? e.Session.FullNowPlayingItem?.InternalId;
        var reportedPosition = e.PlaybackPositionTicks ?? e.Session.PlayState?.PositionTicks;
        var reportedPaused = e.EventName == ProgressEvent.Pause ||
            (e.EventName != ProgressEvent.Unpause && (e.IsPaused || (e.Session.PlayState?.IsPaused ?? false)));
        if (itemId.HasValue)
        {
            RecordPositionSnapshot(e.Session.Id, itemId.Value, reportedPosition, reportedPaused);
        }

        switch (e.EventName)
        {
            case ProgressEvent.Pause:
                if (!IsSuppressed(e.Session.Id, RelayEvent.Pause))
                {
                    QueuePartyWork(partyId, state => RelayPlaystateAsync(
                        partyId, state, e.Session, PlaystateCommand.Pause,
                        e.PlaybackPositionTicks));
                }
                break;

            case ProgressEvent.Unpause:
                if (!IsSuppressed(e.Session.Id, RelayEvent.Unpause))
                {
                    QueuePartyWork(partyId, state => RelayPlaystateAsync(
                        partyId, state, e.Session, PlaystateCommand.Unpause,
                        e.PlaybackPositionTicks));
                }
                break;

            case ProgressEvent.StateChange:
                if (!IsPlaybackTransitionActive(e.Session.Id) &&
                    !IsSuppressed(e.Session.Id, RelayEvent.StateChange) &&
                    e.PlaybackPositionTicks.HasValue)
                {
                    QueuePartyWork(partyId, state => RelayPlaystateAsync(
                        partyId, state, e.Session, PlaystateCommand.Seek,
                        e.PlaybackPositionTicks));
                }
                break;

            case ProgressEvent.TimeUpdate:
                QueuePartyWork(partyId, state => CorrectDriftAsync(
                    partyId, state, e.Session, reportedPosition));
                break;
        }
    }

    private void OnPlaybackStopped(object sender, PlaybackStopEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.Session?.Id))
        {
            _positionSnapshots.TryRemove(e.Session!.Id, out _);
        }

        if (e.IsAutomated || e.PlayedToCompletion ||
            !TryGetPartyId(e.Session, out var partyId) ||
            IsPlaybackTransitionActive(e.Session!.Id) ||
            IsSuppressed(e.Session.Id, RelayEvent.Stop))
        {
            return;
        }

        QueuePartyWork(partyId, state => RelayStopAsync(partyId, state, e.Session));
    }

    private void OnSessionEnded(object sender, SessionEventArgs e)
    {
        var sessionId = e.SessionInfo?.Id;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        ClearSessionTracking(sessionId!);
        SyncRoomStore.Instance.LeaveRoom(sessionId!);
    }

    private void OnSessionJoinedRoom(string partyId, string joinedSessionId)
    {
        if (string.IsNullOrWhiteSpace(partyId) || string.IsNullOrWhiteSpace(joinedSessionId))
        {
            return;
        }

        QueuePartyWork(partyId, state => SynchronizeJoinedSessionAsync(
            partyId, state, joinedSessionId));
    }

    private void OnSessionLeftRoom(string partyId, string removedSessionId)
    {
        if (string.IsNullOrWhiteSpace(partyId))
        {
            return;
        }

        ClearSessionTracking(removedSessionId);
        QueuePartyWork(partyId, state =>
        {
            if (string.Equals(state.LeaderSessionId, removedSessionId,
                    StringComparison.OrdinalIgnoreCase))
            {
                state.LeaderSessionId = string.Empty;
            }

            state.DriftBreaches.TryRemove(removedSessionId, out _);

            if (!GetPartySessions(partyId).Any())
            {
                _partyStates.TryRemove(partyId, out _);
            }

            return Task.CompletedTask;
        });
    }

    private async Task RelayPlaybackAsync(
        string partyId,
        PartyRelayState state,
        SessionInfo source,
        BaseItem item,
        long? positionTicks,
        string? mediaSourceId,
        bool paused)
    {
        state.LeaderSessionId = source.Id;
        var targets = GetPartySessions(partyId)
            .Where(target => !SameSession(source, target))
            .ToArray();

        // A room that never received a second member looks identical to a
        // broken relay from the outside, so say so once per playback start.
        if (targets.Length == 0)
        {
            _logger.Info(
                "SyncTogether has no relay target for party {0}: {1} is its only active member",
                partyId, source.DeviceName);
            return;
        }

        foreach (var target in targets)
        {
            await BringTargetToPlaybackAsync(
                    source, target, item, positionTicks, mediaSourceId, paused)
                .ConfigureAwait(false);
        }
    }

    private async Task SynchronizeJoinedSessionAsync(
        string partyId,
        PartyRelayState state,
        string joinedSessionId)
    {
        var sessions = GetPartySessions(partyId).ToArray();
        var target = sessions.FirstOrDefault(session =>
            string.Equals(session.Id, joinedSessionId, StringComparison.OrdinalIgnoreCase));
        if (!IsControllable(target))
        {
            _logger.Info(
                "SyncTogether cannot sync session {0} joining party {1}: it does not accept remote control",
                joinedSessionId, partyId);
            return;
        }

        var source = sessions.FirstOrDefault(session =>
                         string.Equals(session.Id, state.LeaderSessionId,
                             StringComparison.OrdinalIgnoreCase) &&
                         session.FullNowPlayingItem != null) ??
                     sessions.FirstOrDefault(session =>
                         !SameSession(session, target) && session.FullNowPlayingItem != null);

        if (source?.FullNowPlayingItem == null)
        {
            _logger.Info(
                "SyncTogether has nothing to send to {0}: no other member of party {1} is playing",
                target!.DeviceName, partyId);
            return;
        }

        state.LeaderSessionId = source.Id;
        await BringTargetToPlaybackAsync(
                source,
                target!,
                source.FullNowPlayingItem,
                source.PlayState?.PositionTicks,
                source.PlayState?.MediaSourceId,
                source.PlayState?.IsPaused ?? false)
            .ConfigureAwait(false);
    }

    private async Task BringTargetToPlaybackAsync(
        SessionInfo source,
        SessionInfo target,
        BaseItem item,
        long? positionTicks,
        string? mediaSourceId,
        bool paused)
    {
        if (!IsControllable(target))
        {
            return;
        }

        if (target.FullNowPlayingItem?.InternalId == item.InternalId)
        {
            await CorrectTargetStateAsync(source, target, positionTicks, paused)
                .ConfigureAwait(false);
            return;
        }

        // Until the remote client reports its new item, SessionInfo still
        // describes the old playback. Without an in-flight guard, every time
        // update sends PlayNow again. That is mostly invisible on a LAN but
        // repeatedly restarts HLS playback over a higher-latency public URL.
        if (!TryBeginPlaybackTransition(target.Id, item.InternalId))
        {
            return;
        }

        Suppress(target.Id, RelayEvent.Stop);
        Suppress(target.Id, RelayEvent.StateChange);
        Suppress(target.Id, RelayEvent.Unpause);
        if (paused)
        {
            Suppress(target.Id, RelayEvent.Pause);
        }

        MarkSeekCooldown(target.Id);

        var request = new PlayRequest
        {
            ItemIds = new[] { item.InternalId },
            StartPositionTicks = positionTicks,
            PlayCommand = PlayCommand.PlayNow,
            AudioStreamIndex = source.PlayState?.AudioStreamIndex,
            SubtitleStreamIndex = source.PlayState?.SubtitleStreamIndex,
            MediaSourceId = mediaSourceId,
            IsPaused = paused
        };

        try
        {
            await _sessionManager.SendPlayCommand(
                    source.Id, target.Id, request, _stopping.Token)
                .ConfigureAwait(false);
            _logger.Info(
                "SyncTogether relayed Play from {0} to {1} at {2} ticks",
                source.DeviceName, target.DeviceName, positionTicks.GetValueOrDefault());

            if (paused)
            {
                await Task.Delay(600, _stopping.Token).ConfigureAwait(false);
                if (!(target.PlayState?.IsPaused ?? false))
                {
                    await SendPlaystateAsync(
                            source, target, PlaystateCommand.Pause, null, RelayEvent.Pause)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CancelPlaybackTransition(target.Id, item.InternalId);
            _logger.ErrorException(
                "SyncTogether failed to relay Play to {0}", ex, target.DeviceName);
        }
    }

    private async Task RelayPlaystateAsync(
        string partyId,
        PartyRelayState state,
        SessionInfo source,
        PlaystateCommand command,
        long? positionTicks)
    {
        state.LeaderSessionId = source.Id;
        var targets = GetPartySessions(partyId)
            .Where(target => !SameSession(source, target))
            .ToArray();

        foreach (var target in targets)
        {
            if (!IsControllable(target))
            {
                continue;
            }

            if (source.FullNowPlayingItem != null &&
                target.FullNowPlayingItem?.InternalId != source.FullNowPlayingItem.InternalId)
            {
                await BringTargetToPlaybackAsync(
                        source,
                        target,
                        source.FullNowPlayingItem,
                        positionTicks ?? source.PlayState?.PositionTicks,
                        source.PlayState?.MediaSourceId,
                        command == PlaystateCommand.Pause || (source.PlayState?.IsPaused ?? false))
                    .ConfigureAwait(false);
                continue;
            }

            // Pause and resume are the in-player manual calibration gestures.
            // Seek peers first so the user never has to leave the player and
            // open the room page just to correct drift.
            if ((command == PlaystateCommand.Pause ||
                 command == PlaystateCommand.Unpause) &&
                positionTicks.HasValue)
            {
                await SendPlaystateAsync(
                        source, target, PlaystateCommand.Seek, positionTicks,
                        RelayEvent.StateChange)
                    .ConfigureAwait(false);
            }

            var targetPaused = target.PlayState?.IsPaused ?? false;
            if (command == PlaystateCommand.Seek ||
                (command == PlaystateCommand.Pause && !targetPaused) ||
                (command == PlaystateCommand.Unpause && targetPaused))
            {
                var relayEvent = command == PlaystateCommand.Pause
                    ? RelayEvent.Pause
                    : command == PlaystateCommand.Unpause
                        ? RelayEvent.Unpause
                        : RelayEvent.StateChange;

                await SendPlaystateAsync(source, target, command, positionTicks, relayEvent)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task RelayStopAsync(
        string partyId,
        PartyRelayState state,
        SessionInfo source)
    {
        state.LeaderSessionId = source.Id;
        foreach (var target in GetPartySessions(partyId).Where(target => !SameSession(source, target)))
        {
            if (!IsControllable(target) || target.FullNowPlayingItem == null)
            {
                continue;
            }

            await SendPlaystateAsync(
                    source, target, PlaystateCommand.Stop, null, RelayEvent.Stop)
                .ConfigureAwait(false);
        }
    }

    private async Task CorrectDriftAsync(
        string partyId,
        PartyRelayState state,
        SessionInfo source,
        long? sourcePositionTicks)
    {
        if (string.IsNullOrWhiteSpace(state.LeaderSessionId))
        {
            state.LeaderSessionId = source.Id;
        }
        else if (!string.Equals(state.LeaderSessionId, source.Id,
                     StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - state.LastDriftCheck < DriftCheckInterval)
        {
            return;
        }

        state.LastDriftCheck = now;
        if (source.FullNowPlayingItem == null)
        {
            return;
        }

        var sourceItemId = source.FullNowPlayingItem.InternalId;
        var sourcePaused = source.PlayState?.IsPaused ?? false;
        var estimatedSourceTicks = EstimateLivePositionTicks(
            source.Id, sourceItemId, sourcePositionTicks, now);

        foreach (var target in GetPartySessions(partyId).Where(target => !SameSession(source, target)))
        {
            if (!IsControllable(target))
            {
                continue;
            }

            if (target.FullNowPlayingItem?.InternalId != sourceItemId)
            {
                state.DriftBreaches.TryRemove(target.Id, out _);
                await BringTargetToPlaybackAsync(
                        source,
                        target,
                        source.FullNowPlayingItem,
                        estimatedSourceTicks,
                        source.PlayState?.MediaSourceId,
                        sourcePaused)
                    .ConfigureAwait(false);
                continue;
            }

            if (IsPlaybackTransitionActive(target.Id) || IsInSeekCooldown(target.Id, now))
            {
                state.DriftBreaches.TryRemove(target.Id, out _);
                continue;
            }

            await CorrectTargetDriftAsync(
                    state, source, target, sourceItemId, estimatedSourceTicks, sourcePaused, now)
                .ConfigureAwait(false);
        }
    }

    private async Task CorrectTargetDriftAsync(
        PartyRelayState state,
        SessionInfo source,
        SessionInfo target,
        long itemId,
        long? sourcePositionTicks,
        bool sourcePaused,
        DateTimeOffset now)
    {
        // Emby clients report TimeUpdate every 5-10 seconds on independent timers.
        // Comparing raw SessionInfo.PlayState.PositionTicks without extrapolating
        // elapsed playback time makes perfectly synced followers appear several
        // seconds behind, causing constant false seeks and rebuffering loops.
        if (sourcePositionTicks.HasValue &&
            TryEstimateTargetLivePositionTicks(target.Id, itemId, now, out var targetPositionTicks))
        {
            var driftTicks = Math.Abs(targetPositionTicks - sourcePositionTicks.Value);
            var shouldSeek = false;

            if (driftTicks > HardDriftTicks)
            {
                shouldSeek = true;
                state.DriftBreaches.TryRemove(target.Id, out _);
            }
            else if (driftTicks > SoftDriftTicks)
            {
                var confirmations = state.DriftBreaches.AddOrUpdate(
                    target.Id, 1, (_, current) => current + 1);
                if (confirmations >= SoftDriftConfirmations)
                {
                    shouldSeek = true;
                    state.DriftBreaches.TryRemove(target.Id, out _);
                }
            }
            else
            {
                state.DriftBreaches.TryRemove(target.Id, out _);
            }

            if (shouldSeek)
            {
                await SendPlaystateAsync(
                        source,
                        target,
                        PlaystateCommand.Seek,
                        sourcePositionTicks,
                        RelayEvent.StateChange,
                        seekToleranceTicks: SoftDriftTicks)
                    .ConfigureAwait(false);
            }
        }

        await AlignPauseStateAsync(source, target, sourcePaused).ConfigureAwait(false);
    }

    private async Task CorrectTargetStateAsync(
        SessionInfo source,
        SessionInfo target,
        long? sourcePositionTicks,
        bool sourcePaused)
    {
        var now = DateTimeOffset.UtcNow;
        var itemId = source.FullNowPlayingItem?.InternalId;
        var estimatedTargetTicks = itemId.HasValue &&
            TryEstimateTargetLivePositionTicks(target.Id, itemId.Value, now, out var liveTargetTicks)
            ? liveTargetTicks
            : target.PlayState?.PositionTicks ?? 0;

        if (sourcePositionTicks.HasValue &&
            Math.Abs(estimatedTargetTicks - sourcePositionTicks.Value) > HardDriftTicks)
        {
            await SendPlaystateAsync(
                    source,
                    target,
                    PlaystateCommand.Seek,
                    sourcePositionTicks,
                    RelayEvent.StateChange,
                    seekToleranceTicks: SoftDriftTicks)
                .ConfigureAwait(false);
        }

        await AlignPauseStateAsync(source, target, sourcePaused).ConfigureAwait(false);
    }

    private async Task AlignPauseStateAsync(
        SessionInfo source,
        SessionInfo target,
        bool sourcePaused)
    {
        var targetPaused = target.PlayState?.IsPaused ?? false;
        if (sourcePaused != targetPaused)
        {
            var command = sourcePaused ? PlaystateCommand.Pause : PlaystateCommand.Unpause;
            var relayEvent = sourcePaused ? RelayEvent.Pause : RelayEvent.Unpause;
            await SendPlaystateAsync(source, target, command, null, relayEvent)
                .ConfigureAwait(false);
        }
    }

    private async Task SendPlaystateAsync(
        SessionInfo source,
        SessionInfo target,
        PlaystateCommand command,
        long? positionTicks,
        string relayEvent,
        long? seekToleranceTicks = null)
    {
        Suppress(target.Id, relayEvent);
        if (command == PlaystateCommand.Seek)
        {
            MarkSeekCooldown(target.Id);
        }

        try
        {
            await _sessionManager.SendPlaystateCommand(
                    source.Id,
                    target.Id,
                    new PlaystateRequest
                    {
                        Command = command,
                        SeekPositionTicks = positionTicks,
                        SeekToleranceTicks = seekToleranceTicks
                    },
                    _stopping.Token)
                .ConfigureAwait(false);
            _logger.Debug(
                "SyncTogether relayed {0} from {1} to {2}",
                command, source.DeviceName, target.DeviceName);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.ErrorException(
                "SyncTogether failed to relay {0} to {1}",
                ex, command, target.DeviceName);
        }
    }

    private void QueuePartyWork(
        string partyId,
        Func<PartyRelayState, Task> work)
    {
        var state = _partyStates.GetOrAdd(partyId, _ => new PartyRelayState());
        _ = Task.Run(async () =>
        {
            var entered = false;
            try
            {
                await state.Gate.WaitAsync(_stopping.Token).ConfigureAwait(false);
                entered = true;
                await work(state).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.ErrorException(
                    "SyncTogether party relay failed for {0}", ex, partyId);
            }
            finally
            {
                if (entered)
                {
                    state.Gate.Release();
                }
            }
        });
    }

    private IEnumerable<SessionInfo> GetPartySessions(string partyId)
    {
        var memberIds = SyncRoomStore.Instance.GetRoomSessionIds(partyId);
        if (memberIds.Count == 0)
        {
            return Array.Empty<SessionInfo>();
        }

        var memberSet = new HashSet<string>(memberIds, StringComparer.OrdinalIgnoreCase);
        return _sessionManager.Sessions.Where(session =>
            !string.IsNullOrWhiteSpace(session.Id) &&
            memberSet.Contains(session.Id) &&
            session.IsActive);
    }

    private static bool TryGetPartyId(SessionInfo? session, out string partyId)
    {
        return SyncRoomStore.Instance.TryGetRoomId(session?.Id, out partyId);
    }

    private void ClearSessionTracking(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _playbackTransitions.TryRemove(sessionId, out _);
        _positionSnapshots.TryRemove(sessionId, out _);
        _seekCooldowns.TryRemove(sessionId, out _);
        _suppressions.TryRemove(SuppressionKey(sessionId, RelayEvent.Stop), out _);
        _suppressions.TryRemove(SuppressionKey(sessionId, RelayEvent.Pause), out _);
        _suppressions.TryRemove(SuppressionKey(sessionId, RelayEvent.Unpause), out _);
        _suppressions.TryRemove(SuppressionKey(sessionId, RelayEvent.StateChange), out _);
    }

    private void RecordPositionSnapshot(
        string? sessionId,
        long itemId,
        long? positionTicks,
        bool isPaused)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !positionTicks.HasValue)
        {
            return;
        }

        _positionSnapshots[sessionId!] = new PlaybackPositionSnapshot(
            itemId,
            positionTicks.Value,
            isPaused,
            DateTimeOffset.UtcNow);
    }

    private long? EstimateLivePositionTicks(
        string sessionId,
        long itemId,
        long? fallbackTicks,
        DateTimeOffset now)
    {
        if (TryEstimateTargetLivePositionTicks(sessionId, itemId, now, out var liveTicks))
        {
            return liveTicks;
        }

        return fallbackTicks;
    }

    private bool TryEstimateTargetLivePositionTicks(
        string sessionId,
        long itemId,
        DateTimeOffset now,
        out long estimatedTicks)
    {
        if (_positionSnapshots.TryGetValue(sessionId, out var snapshot) &&
            snapshot.ItemId == itemId)
        {
            var age = now - snapshot.ReportedAt;
            if (age >= TimeSpan.Zero && age <= MaxPositionExtrapolationAge)
            {
                estimatedTicks = snapshot.IsPaused
                    ? snapshot.PositionTicks
                    : snapshot.PositionTicks + age.Ticks;
                return true;
            }
        }

        estimatedTicks = 0;
        return false;
    }

    private void MarkSeekCooldown(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _seekCooldowns[sessionId] = DateTimeOffset.UtcNow.Add(SeekCooldown);
    }

    private bool IsInSeekCooldown(string sessionId, DateTimeOffset now)
    {
        if (!_seekCooldowns.TryGetValue(sessionId, out var until))
        {
            return false;
        }

        if (until > now)
        {
            return true;
        }

        _seekCooldowns.TryRemove(sessionId, out _);
        return false;
    }

    private static bool SameSession(SessionInfo left, SessionInfo right)
    {
        return string.Equals(left.Id, right.Id, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsControllable(SessionInfo? session)
    {
        return session != null && session.IsActive && session.SupportsRemoteControl;
    }

    private static bool IsPlaying(SessionInfo? session)
    {
        return session?.FullNowPlayingItem != null;
    }

    private void Suppress(string sessionId, string relayEvent)
    {
        _suppressions[SuppressionKey(sessionId, relayEvent)] =
            DateTime.UtcNow.Add(SuppressionLifetime).Ticks;
    }

    private bool IsSuppressed(string sessionId, string relayEvent)
    {
        var key = SuppressionKey(sessionId, relayEvent);
        if (!_suppressions.TryGetValue(key, out var expiryTicks))
        {
            return false;
        }

        if (expiryTicks < DateTime.UtcNow.Ticks)
        {
            _suppressions.TryRemove(key, out _);
            return false;
        }

        // Stopping or replacing a player can produce several stop reports
        // (old item, empty player, aborted transcode). Keep stop suppression
        // alive for the full window; other commands consume one response.
        if (!string.Equals(relayEvent, RelayEvent.Stop, StringComparison.Ordinal))
        {
            _suppressions.TryRemove(key, out _);
        }

        return true;
    }

    private bool TryBeginPlaybackTransition(string sessionId, long itemId)
    {
        var now = DateTimeOffset.UtcNow;
        while (true)
        {
            if (_playbackTransitions.TryGetValue(sessionId, out var current))
            {
                if (current.ExpiresAt > now && current.ItemId == itemId)
                {
                    return false;
                }

                var replacement = new PlaybackTransition(
                    itemId, now.Add(PlaybackTransitionLifetime));
                if (_playbackTransitions.TryUpdate(sessionId, replacement, current))
                {
                    return true;
                }

                continue;
            }

            if (_playbackTransitions.TryAdd(
                    sessionId,
                    new PlaybackTransition(itemId, now.Add(PlaybackTransitionLifetime))))
            {
                return true;
            }
        }
    }

    private bool IsExpectedPlaybackTransition(string sessionId, long itemId)
    {
        if (!_playbackTransitions.TryGetValue(sessionId, out var transition))
        {
            return false;
        }

        if (transition.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _playbackTransitions.TryRemove(sessionId, out _);
            return false;
        }

        return transition.ItemId == itemId;
    }

    private bool IsPlaybackTransitionActive(string sessionId)
    {
        if (!_playbackTransitions.TryGetValue(sessionId, out var transition))
        {
            return false;
        }

        if (transition.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return true;
        }

        _playbackTransitions.TryRemove(sessionId, out _);
        return false;
    }

    private void CancelPlaybackTransition(string sessionId, long? expectedItemId = null)
    {
        if (expectedItemId.HasValue &&
            _playbackTransitions.TryGetValue(sessionId, out var transition) &&
            transition.ItemId != expectedItemId.Value)
        {
            return;
        }

        _playbackTransitions.TryRemove(sessionId, out _);
    }

    private static string SuppressionKey(string sessionId, string relayEvent)
    {
        return sessionId + ":" + relayEvent;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _sessionManager.SessionEnded -= OnSessionEnded;
        SyncRoomStore.Instance.SessionJoined -= OnSessionJoinedRoom;
        SyncRoomStore.Instance.SessionLeft -= OnSessionLeftRoom;
        _stopping.Cancel();
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }
        _logger.Info("SyncTogether playback relay stopped", Array.Empty<object>());
    }

    private sealed class PartyRelayState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string LeaderSessionId { get; set; } = string.Empty;

        public DateTimeOffset LastDriftCheck { get; set; } = DateTimeOffset.MinValue;

        public ConcurrentDictionary<string, int> DriftBreaches { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class PlaybackTransition
    {
        public PlaybackTransition(long itemId, DateTimeOffset expiresAt)
        {
            ItemId = itemId;
            ExpiresAt = expiresAt;
        }

        public long ItemId { get; }

        public DateTimeOffset ExpiresAt { get; }
    }

    private sealed class PlaybackPositionSnapshot
    {
        public PlaybackPositionSnapshot(
            long itemId,
            long positionTicks,
            bool isPaused,
            DateTimeOffset reportedAt)
        {
            ItemId = itemId;
            PositionTicks = positionTicks;
            IsPaused = isPaused;
            ReportedAt = reportedAt;
        }

        public long ItemId { get; }

        public long PositionTicks { get; }

        public bool IsPaused { get; }

        public DateTimeOffset ReportedAt { get; }
    }

    private static class RelayEvent
    {
        public const string Stop = "stop";
        public const string Pause = "pause";
        public const string Unpause = "unpause";
        public const string StateChange = "state";
    }
}

/// <summary>
/// Describes which session calibration synchronized the room from.
/// </summary>
public sealed class PartyResyncResult
{
    public PartyResyncResult(int targetCount, string leaderSessionId, long positionTicks)
    {
        TargetCount = targetCount;
        LeaderSessionId = leaderSessionId;
        PositionTicks = positionTicks;
    }

    public int TargetCount { get; }

    public string LeaderSessionId { get; }

    public long PositionTicks { get; }
}
