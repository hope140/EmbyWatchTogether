using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Services;

namespace Emby.Plugins.WatchTogether
{
    [Route("/WatchTogether/Rooms", "GET")]
    public class GetRoomsRequest
    {
        public string Scope { get; set; }
        public bool IncludePlayback { get; set; }
    }

    [Route("/WatchTogether/Rooms", "POST")]
    public class CreateRoomRequest
    {
        public string Name { get; set; }

        public string[] ParticipantUserIds { get; set; }

        public string PrimaryUserId { get; set; }

        public string Language { get; set; }
    }

    [Route("/WatchTogether/Invitations", "POST")]
    public class CreateInvitationRequest
    {
        public string Name { get; set; }
    }

    [Route("/WatchTogether/Invitations", "GET")]
    public class GetInvitationsRequest { }

    [Route("/WatchTogether/Invitations/{Id}", "DELETE")]
    public class DeleteInvitationRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Invitations/{Code}/Accept", "POST")]
    public class AcceptInvitationRequest
    {
        public string Code { get; set; }

        public string Language { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}", "DELETE")]
    public class DeleteRoomRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/Action", "POST")]
    public class ControlRoomRequest
    {
        public string Id { get; set; }

        public string Action { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/State", "GET")]
    public class GetRoomStateRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/Diagnostics", "GET")]
    public class GetRoomDiagnosticsRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/Resync", "POST")]
    public class ParticipantResyncRoomRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/Join", "POST")]
    public class JoinRoomRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/Leave", "POST")]
    public class LeaveRoomRequest
    {
        public string Id { get; set; }
    }

    [Route("/WatchTogether/Rooms/{Id}/Message", "POST")]
    public class SendRoomMessageRequest
    {
        public string Id { get; set; }

        public string Text { get; set; }
    }

    [Route("/WatchTogether/NotificationLanguage", "POST")]
    public class SetNotificationLanguageRequest
    {
        public string Language { get; set; }
    }

    [Route("/WatchTogether/Users", "GET")]
    public class GetUsersRequest { }

    [Route("/WatchTogether/Info", "GET")]
    public class GetPluginInfoRequest { }

    [Route("/WatchTogether/GitHubToken", "GET")]
    public class GetGitHubTokenRequest { }

    [Route("/WatchTogether/GitHubToken", "POST")]
    public class SetGitHubTokenRequest
    {
        public string Token { get; set; }
    }

    [Route("/WatchTogether/GitHubToken", "DELETE")]
    public class DeleteGitHubTokenRequest { }

    /// <summary>
    /// REST API for room management and remote control. Admin endpoints verify
    /// the caller's user policy; participant endpoints verify membership.
    /// </summary>
    [Authenticated]
    public class WatchTogetherService : BaseApiService, IService
    {
        internal Plugin RuntimePlugin { get; set; }

        public object Post(SetNotificationLanguageRequest request)
        {
            var userId = CurrentUserId();
            if (string.IsNullOrWhiteSpace(userId)) throw new UnauthorizedAccessException("authenticated user required");
            if (!NotificationText.IsLanguage(request?.Language))
                throw new ArgumentException("unsupported language");
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false);
            if (plugin.NotificationLanguages == null) throw new ServiceUnavailableException("notification language storage unavailable");
            plugin.NotificationLanguages.SetLanguage(userId, request.Language);
            return new { Language = request.Language };
        }

        public object Get(GetRoomsRequest request)
        {
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false);

            string currentUserId = CurrentUserId();
            bool admin = IsAdmin();
            var scope = request?.Scope;
            if (!string.IsNullOrEmpty(scope) && scope != "mine" && scope != "all")
                throw new ArgumentException("unsupported room scope");
            if (scope == "all" && !admin)
                throw new UnauthorizedAccessException("administrator required");
            bool cards = request?.IncludePlayback == true;
            if (cards && (!admin || scope != "all"))
                throw new UnauthorizedAccessException("administrator overview required");
            bool mine = scope == "mine" || !admin;
            var rooms = plugin.Rooms.ListRooms();
            var sync = plugin.RealtimeSync;
            // One optional, read-only host query outside room locks. Playback
            // positions and pause state still come from the two bound devices.
            var sessions = cards && sync?.ActiveRealtimeRoomCount > 0
                ? CardSessions(plugin.Bridge, rooms) : null;
            return rooms.Select(r =>
            {
                if (mine && !r.HasParticipant(currentUserId)) return null;
                // Read the selected pair and the room phase from the same engine cycle.
                using var access = cards ? plugin.Rooms.TryEnterRoom(r.Id) : null;
                var runtime = cards ? access?.Runtime : plugin.Rooms.GetRuntime(r.Id);
                if (runtime == null) return null;
                var state = runtime.State;
                var error = runtime.Error;
                var statusReason = GetStatusReason(plugin, r, runtime, state, error);
                return new
                {
                    Playback = cards ? CardPlayback(r, runtime, statusReason, sync?.ReadCardSample(r), sessions) : null,
                    RoomId = r.Id,
                    Name = r.Name,
                    State = state.ToString(),
                    SyncMode = runtime.RealtimeSyncActive ? RealtimeSyncProtocol.ModeRealtime : "idle",
                    Error = ToPublicError(error),
                    StatusReason = statusReason,
                    PrimaryUserId = r.PrimaryUserId,
                    ParticipantUserIds = r.ParticipantUserIds,
                    JoinedParticipantUserIds = r.JoinedParticipantUserIds,
                    Participants = BuildParticipantSummaries(r),
                    CurrentUserIsParticipant = r.HasParticipant(currentUserId),
                    CurrentUserJoined = r.IsJoined(currentUserId),
                    IsAdmin = admin,
                    IsSelfService = r.IsSelfService,
                    CanEnd = admin || r.HasParticipant(currentUserId),
                    CreatedAtUtc = r.CreatedAtUtc,
                };
            }).Where(x => x != null).ToList();
        }

        private static ILookup<string, SessionInfo> CardSessions(SessionBridge bridge, IReadOnlyList<Room> rooms)
        {
            try
            {
                return bridge?.FindSessionsForUsers(rooms.Select(r => r.PrimaryUserId))
                    .ToLookup(s => s.UserId, StringComparer.OrdinalIgnoreCase);
            }
            catch { return null; } // A missing duration only hides the percentage.
        }

        private static long? CardDuration(RealtimeCardSample sample, string user, ILookup<string, SessionInfo> sessions)
        {
            if (sessions == null) return null;
            var oldest = DateTime.UtcNow.AddSeconds(-SessionSelector.StaleSessionTimeoutSeconds);
            long? duration = null;
            foreach (var s in sessions[user])
            {
                var item = s.NowPlayingItem;
                var play = s.PlayState;
                if (s.LastActivityDate < oldest || !string.Equals(s.UserId, user, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(s.DeviceId, sample.DeviceId, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(sample.SessionId) && !string.Equals(s.Id, sample.SessionId, StringComparison.OrdinalIgnoreCase)) ||
                    !string.Equals(item?.Id, sample.ItemId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(play?.MediaSourceId, sample.MediaSourceId, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(play, s.PlayState) || !ReferenceEquals(item, s.NowPlayingItem)) continue;
                if (duration.HasValue || !(item.RunTimeTicks > 0)) return null;
                duration = item.RunTimeTicks;
            }
            return duration;
        }

        private static int? CardPercent(long position, long? duration) => duration > 0
            ? (int?)Math.Round(100 * Math.Min(1d, position / (double)duration.Value), MidpointRounding.AwayFromZero)
            : null;

        private static object CardPlayback(Room room, RoomRuntime runtime, string reason, RealtimeCardSample realtime,
            ILookup<string, SessionInfo> sessions)
        {
            if (reason != "watching" && reason != "aligning") return null;
            if (realtime != null)
            {
                if (!string.Equals(runtime.SyncItemId, realtime.ItemId, StringComparison.OrdinalIgnoreCase)) return null;
                return new
                {
                    realtime.ItemId, realtime.PrimaryPaused, realtime.OtherPaused,
                    Percent = CardPercent(realtime.PositionMs * TimeSpan.TicksPerMillisecond,
                        CardDuration(realtime, room.PrimaryUserId, sessions)),
                    realtime.ValidForMs
                };
            }
            if (runtime.RealtimeSyncActive) return null;
            var pair = runtime.CommandSnapshots;
            if (pair == null || pair.Count != 2 || room.JoinedParticipantUserIds.Count != 2 ||
                !RoomEligibility.IsPairEligible(pair) || string.IsNullOrEmpty(runtime.SyncItemId) ||
                !pair.TryGetValue(room.PrimaryUserId, out var primary)) return null;

            var now = DateTimeOffset.UtcNow;
            var oldest = now.AddSeconds(-10);
            var activeSince = now.AddSeconds(-SessionSelector.StaleSessionTimeoutSeconds);
            if (!room.JoinedParticipantUserIds.All(id => pair.TryGetValue(id, out var sample) &&
                sample.Online && sample.HasPlayState && sample.ObservedAtUtc >= oldest &&
                sample.LastActivityDateUtc >= activeSince &&
                string.Equals(sample.ItemId, runtime.SyncItemId, StringComparison.OrdinalIgnoreCase))) return null;

            string otherUserId = room.GetOtherJoinedUserId(room.PrimaryUserId);
            if (string.IsNullOrEmpty(otherUserId) || !pair.TryGetValue(otherUserId, out var other)) return null;
            var expires = pair.Values.Min(s => new[] {
                s.ObservedAtUtc.AddSeconds(10),
                s.LastActivityDateUtc.AddSeconds(SessionSelector.StaleSessionTimeoutSeconds),
            }.Min());
            return new
            {
                ItemId = primary.ItemId,
                PrimaryPaused = primary.IsPaused,
                OtherPaused = other.IsPaused,
                Percent = primary.HasPosition ? CardPercent(primary.PositionTicks, primary.RunTimeTicks) : null,
                ValidForMs = Math.Max(0, (int)(expires - now).TotalMilliseconds),
            };
        }

        public object Post(CreateRoomRequest request)
        {
            RequireAdmin();
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false);
            string serverId = plugin.ResolveServerId();
            if (string.IsNullOrWhiteSpace(serverId))
            {
                throw new ServiceUnavailableException(
                    "Watch Together is still initializing. Please retry shortly.");
            }

            var room = plugin.Rooms.CreateRoom(
                serverId: serverId,
                serverUrl: string.Empty,
                name: request.Name,
                adminUserId: CurrentUserId(),
                participantUserIds: request.ParticipantUserIds ?? Array.Empty<string>(),
                primaryUserId: request.PrimaryUserId,
                language: request.Language);

            return new
            {
                RoomId = room.Id,
                State = "Waiting",
                Name = room.Name,
                PrimaryUserId = room.PrimaryUserId,
                ParticipantUserIds = room.ParticipantUserIds,
                Participants = BuildParticipantSummaries(room),
            };
        }

        public object Delete(DeleteRoomRequest request)
        {
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false);
            var room = plugin.Rooms.GetRoom(request.Id);
            if (!IsAdmin() && (room == null || !room.HasParticipant(CurrentUserId())))
            {
                throw new UnauthorizedAccessException("room participant required");
            }
            return new { Deleted = plugin.Rooms.DeleteRoom(request.Id) };
        }

        public object Post(CreateInvitationRequest request)
        {
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false, requireInvitations: true);
            if (string.IsNullOrWhiteSpace(plugin.ResolveServerId()))
            {
                throw new ServiceUnavailableException("Watch Together is still initializing. Please retry shortly.");
            }
            if (plugin.Rooms.IsUserInAnyRoom(CurrentUserId()))
            {
                return new
                {
                    Created = false,
                    Status = RoomInvitationManager.CreatorAlreadyInRoomStatus,
                    Reason = RoomInvitationManager.CreatorAlreadyInRoomStatus,
                };
            }
            try
            {
                var invitation = plugin.Invitations.Create(CurrentUserId(), request?.Name);
                return new
                {
                    InvitationId = invitation.Id,
                    Code = invitation.Code,
                    Name = invitation.Name,
                    CreatedAtUtc = invitation.CreatedAtUtc,
                    ExpiresAtUtc = invitation.ExpiresAtUtc,
                    Created = true,
                    Status = "created",
                };
            }
            catch (InvalidOperationException)
            {
                return new
                {
                    Created = false,
                    Status = RoomInvitationManager.InvitationUnavailableStatus,
                    Reason = RoomInvitationManager.InvitationUnavailableStatus,
                };
            }
        }

        public object Get(GetInvitationsRequest request)
        {
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false, requireInvitations: true);
            return plugin.Invitations.List(CurrentUserId()).Select(i => new
            {
                InvitationId = i.Id,
                Name = i.Name,
                CreatedAtUtc = i.CreatedAtUtc,
                ExpiresAtUtc = i.ExpiresAtUtc,
            }).ToList();
        }

        public object Delete(DeleteInvitationRequest request)
        {
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false, requireInvitations: true);
            return new { Deleted = plugin.Invitations.Revoke(request?.Id, CurrentUserId(), IsAdmin()) };
        }

        public object Post(AcceptInvitationRequest request)
        {
            var plugin = RequireRuntime(requireBridge: false, requireIssuer: false, requireInvitations: true);
            string serverId = plugin.ResolveServerId();
            if (string.IsNullOrWhiteSpace(serverId))
            {
                throw new ServiceUnavailableException("Watch Together is still initializing. Please retry shortly.");
            }

            var result = plugin.Invitations.Accept(
                request?.Code,
                CurrentUserId(),
                invitation => plugin.Rooms.CreateSelfServiceRoom(
                    serverId,
                    string.Empty,
                    invitation.Name,
                    invitation.CreatorUserId,
                    CurrentUserId(),
                    language: request?.Language),
                DateTimeOffset.UtcNow);
            if (!result.Succeeded)
            {
                return new { Accepted = false, Status = result.Status, Reason = result.Reason };
            }
            return new
            {
                Accepted = true,
                Status = result.Status,
                RoomId = result.Room.Id,
                Name = result.Room.Name,
                PrimaryUserId = result.Room.PrimaryUserId,
                IsSelfService = result.Room.IsSelfService,
                Participants = BuildParticipantSummaries(result.Room),
            };
        }

        public object Post(ControlRoomRequest request)
        {
            RequireAdmin();
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: true);
            var room = plugin.Rooms.GetRoom(request.Id);
            if (room == null)
            {
                throw new KeyNotFoundException("room not found");
            }

            IReadOnlyDictionary<string, SessionSnapshot> actionSnapshots = null;
            var result = plugin.Rooms.Action(
                request.Id,
                request.Action,
                null,
                plugin.Issuer,
                DateTimeOffset.UtcNow,
                plugin.ResolveServerId,
                (currentRoom, runtime) =>
                {
                    // Each send gets fresh eligibility, but the second send and
                    // both notices still belong to the pair chosen for this action.
                    var current = DeliveryTargets(plugin, currentRoom, runtime, actionSnapshots,
                        manualControl: actionSnapshots == null);
                    actionSnapshots ??= current;
                    return current;
                },
                commandClock: () => DateTimeOffset.UtcNow);
            if ((request.Action ?? string.Empty).Equals("pause", StringComparison.OrdinalIgnoreCase) ||
                (request.Action ?? string.Empty).Equals("resume", StringComparison.OrdinalIgnoreCase))
            {
                NotifyAdminPlaybackAction(plugin, result, request.Action, actionSnapshots);
            }
            else if ((request.Action ?? string.Empty).Equals("resync", StringComparison.OrdinalIgnoreCase))
            {
                if (result.Error == null)
                {
                    NotifyAdminResync(plugin, request.Id);
                }
            }
            return new
            {
                RoomId = result.RoomId,
                State = result.State.ToString(),
                Command = result.Command,
                Users = result.Users,
                Error = ToPublicError(result.Error),
            };
        }

        public object Get(GetRoomStateRequest request)
        {
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: false);
            var room = plugin.Rooms.GetRoom(request.Id);
            if (room == null)
            {
                throw new KeyNotFoundException("room not found");
            }

            string userId = CurrentUserId();
            bool admin = IsAdmin();
            bool participant = room.HasParticipant(userId);
            if (!admin && !participant)
            {
                throw new UnauthorizedAccessException("not a room participant");
            }

            var sampledUserIds = new HashSet<string>(
                (room.ParticipantUserIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
            var preSampledCandidates = SampleRoomCandidates(plugin, sampledUserIds);

            using var access = plugin.Rooms.TryEnterRoom(request.Id);
            if (access == null || !ReferenceEquals(room, access.Room))
            {
                throw new KeyNotFoundException("room not found");
            }

            var runtime = access.Runtime;
            var now = DateTimeOffset.UtcNow;
            bool covered = room.JoinedParticipantUserIds != null &&
                room.JoinedParticipantUserIds.All(id => sampledUserIds.Contains(id));
            var snapshots = covered
                ? SelectSnapshots(preSampledCandidates, room, runtime, now)
                : BuildSnapshots(plugin, room, runtime);
            var state = runtime.State;
            var error = runtime.Error;
            return new
            {
                RoomId = room.Id,
                Name = room.Name,
                State = state.ToString(),
                SyncMode = runtime.RealtimeSyncActive ? RealtimeSyncProtocol.ModeRealtime : "idle",
                Error = ToPublicError(error),
                StatusReason = GetStatusReason(plugin, room, runtime, state, error),
                Realtime = plugin.RealtimeSync?.Describe(room.Id),
                LastSyncExit = runtime.LastSyncExit,
                Eligible = runtime.RealtimeSyncActive || RoomEligibility.IsPairEligible(snapshots),
                SyncItemId = runtime.SyncItemId,
                PrimaryUserId = room.PrimaryUserId,
                ParticipantUserIds = room.ParticipantUserIds,
                JoinedParticipantUserIds = room.JoinedParticipantUserIds,
                IsSelfService = room.IsSelfService,
                CurrentUserIsParticipant = participant,
                IsAdmin = admin,
                CanEnd = admin || participant,
                Participants = BuildParticipantSummaries(room),
                CurrentUserJoined = room.IsJoined(userId),
                Sessions = snapshots.Values.Select(s => new
                {
                    UserId = s.UserId,
                    SessionId = s.SessionId,
                    ItemId = s.ItemId,
                    PositionTicks = s.PositionTicks,
                    RunTimeTicks = s.RunTimeTicks,
                    IsPaused = s.IsPaused,
                    Online = s.Online,
                    SupportsRemoteControl = s.SupportsRemoteControl,
                }),
            };
        }

        /// <summary>
        /// Returns a bounded, redacted diagnostic snapshot. This endpoint only
        /// reads the bridge and runtime; it never issues a remote command or
        /// overwrites engine-recorded snapshot telemetry.
        /// </summary>
        public object Get(GetRoomDiagnosticsRequest request)
        {
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: false);
            var room = plugin.Rooms.GetRoom(request.Id);
            if (room == null)
            {
                throw new KeyNotFoundException("room not found");
            }

            bool admin = IsAdmin();
            if (!admin && !room.HasParticipant(CurrentUserId()))
            {
                throw new UnauthorizedAccessException("not a room participant");
            }

            string serverId = plugin.ResolveServerId();
            if (!IsSameServer(room.ServerId, serverId))
            {
                throw new ServiceUnavailableException(
                    "Watch Together is unavailable on the current server. Please retry shortly.");
            }

            var sampledUserIds = new HashSet<string>(
                (room.ParticipantUserIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
            var preSampledCandidates = SampleRoomCandidates(plugin, sampledUserIds);

            using (var access = plugin.Rooms.TryEnterRoom(request.Id))
            {
                if (access == null || !ReferenceEquals(room, access.Room))
                {
                    throw new KeyNotFoundException("room not found");
                }

                serverId = plugin.ResolveServerId();
                if (!IsSameServer(room.ServerId, serverId))
                {
                    throw new ServiceUnavailableException(
                        "Watch Together is unavailable on the current server. Please retry shortly.");
                }

                var now = DateTimeOffset.UtcNow;
                bool covered = room.JoinedParticipantUserIds != null &&
                    room.JoinedParticipantUserIds.All(id => sampledUserIds.Contains(id));
                var snapshots = covered
                    ? SelectSnapshots(preSampledCandidates, room, access.Runtime, now)
                    : BuildSnapshots(plugin, room, access.Runtime);
                var state = access.Runtime.State;
                var error = access.Runtime.Error;
                var details = SyncDiagnostics.Build(
                    room,
                    access.Runtime,
                    serverId,
                    plugin.Version?.ToString(),
                    GetStatusReason(plugin, room, access.Runtime, state, error),
                    now,
                    snapshots);
                details.Realtime = plugin.RealtimeSync?.Describe(room.Id);
                details.LastSyncExit = access.Runtime.LastSyncExit;
                return details;
            }
        }

        public object Post(ParticipantResyncRoomRequest request)
        {
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: false);
            var result = plugin.Rooms.RequestParticipantResync(
                request.Id,
                CurrentUserId(),
                plugin.ResolveServerId,
                DateTimeOffset.UtcNow);

            if (string.Equals(result.Status, "accepted", StringComparison.Ordinal))
            {
                NotifyParticipantResync(plugin, request.Id, CurrentUserId());
            }

            return new
            {
                RoomId = result.RoomId,
                State = result.State.ToString(),
                Status = result.Status,
                Reason = result.Reason,
            };
        }

        public object Post(JoinRoomRequest request)
        {
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: false);
            string userId = CurrentUserId();
            var room = plugin.Rooms.GetRoom(request.Id);
            if (room == null || !room.HasParticipant(userId)) throw new UnauthorizedAccessException("not a room participant");
            var transition = plugin.Rooms.SetParticipantJoinedResult(request.Id, userId, true);
            if (transition.Changed)
            {
                NotifyMembershipChange(plugin, request.Id, userId,
                    "对方已加入房间，请打开同一视频");
            }
            return Get(new GetRoomStateRequest { Id = request.Id });
        }

        public object Post(LeaveRoomRequest request)
        {
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: false);
            string userId = CurrentUserId();
            IReadOnlyDictionary<string, SessionSnapshot> beforeLeaveSnapshots;
            ParticipantStateChangeResult transition;
            using (var access = plugin.Rooms.TryEnterRoom(request.Id))
            {
                if (access == null || !access.Room.HasParticipant(userId))
                    throw new UnauthorizedAccessException("not a room participant");

                // Leaving resets Previous. Capture the bound playback in the same
                // room gate as the membership change, and revalidate it afterwards.
                beforeLeaveSnapshots = DeliveryTargets(plugin, access.Room, access.Runtime);
                transition = plugin.Rooms.LeaveParticipantResult(request.Id, userId);
            }
            bool activeBeforeLeave = transition.PreviousState == RoomState.Barrier ||
                transition.PreviousState == RoomState.Watching;
            bool sameServer = !string.IsNullOrWhiteSpace(transition.ServerId) &&
                string.Equals(transition.ServerId, plugin.ResolveServerId(), StringComparison.OrdinalIgnoreCase);
            int pauseAttempted = 0;
            int pauseSucceeded = 0;
            int pauseFailed = 0;
            string pauseError = null;

            if (plugin.RealtimeSync == null && transition.Changed && activeBeforeLeave && sameServer)
            {
                using (var access = plugin.Rooms.TryEnterRoom(request.Id))
                {
                    if (access != null && plugin.Rooms.IsCurrentRoom(access.Room) &&
                        !access.Room.IsJoined(userId) &&
                        IsSameServer(access.Room.ServerId, plugin.ResolveServerId()))
                    {
                        var currentRoom = access.Room;
                        var currentSnapshots = DeliveryTargets(plugin, currentRoom, access.Runtime, beforeLeaveSnapshots);
                        if (!currentRoom.IsJoined(userId))
                        {
                            IReadOnlyList<string> targetUserIds = string.Equals(
                                userId,
                                currentRoom.PrimaryUserId,
                                StringComparison.OrdinalIgnoreCase)
                                ? currentRoom.JoinedParticipantUserIds
                                    .Where(targetUserId => !string.Equals(
                                        targetUserId,
                                        userId,
                                        StringComparison.OrdinalIgnoreCase))
                                    .ToList()
                                : new[] { currentRoom.PrimaryUserId }
                                    .Where(targetUserId => !string.Equals(
                                        targetUserId,
                                        userId,
                                        StringComparison.OrdinalIgnoreCase))
                                    .ToList();

                            foreach (var targetUserId in targetUserIds)
                            {
                                if (!plugin.Rooms.IsCurrentRoom(currentRoom) ||
                                    !currentRoom.IsJoined(targetUserId) ||
                                    !IsSameServer(currentRoom.ServerId, plugin.ResolveServerId()))
                                {
                                    break;
                                }

                                if (!currentSnapshots.TryGetValue(targetUserId, out var current))
                                {
                                    pauseError = pauseError ?? "target_session_unavailable";
                                    continue;
                                }

                                if (plugin.Issuer == null)
                                {
                                    pauseError = pauseError ?? "issuer_unavailable";
                                    continue;
                                }

                                pauseAttempted++;
                                try
                                {
                                    string error;
                                    if (plugin.Issuer.TryIssue(
                                        currentRoom.Id,
                                        currentRoom.AdminUserId,
                                        targetUserId,
                                        current,
                                        RemoteCommands.Pause,
                                        null,
                                        DateTimeOffset.UtcNow,
                                        out error))
                                    {
                                        pauseSucceeded++;
                                    }
                                    else
                                    {
                                        pauseFailed++;
                                        pauseError = pauseError ?? "pause_failed";
                                    }
                                }
                                catch
                                {
                                    pauseFailed++;
                                    pauseError = pauseError ?? "pause_failed";
                                }
                            }
                        }
                    }
                }
            }

            if (transition.Changed)
            {
                try
                {
                    NotifyMembershipChange(plugin, request.Id, userId,
                        "对方已退出房间，自动同步已停止", beforeLeaveSnapshots);
                }
                catch
                {
                    // A notice can fail while selecting a destination, before
                    // the best-effort transport even runs. Keep the leave result.
                }
            }

            return new
            {
                RoomId = request.Id,
                Joined = false,
                Changed = transition.Changed,
                PauseAttempted = pauseAttempted,
                PauseSucceeded = pauseSucceeded,
                PauseFailed = pauseFailed,
                PauseError = pauseError,
            };
        }

        public object Post(SendRoomMessageRequest request)
        {
            RequireAdmin();
            var plugin = RequireRuntime(requireBridge: true, requireIssuer: false);
            int sent = 0;
            int failed = 0;
            int skipped = 0;
            var messages = new List<DisplayMessageTarget>();
            string roomId;
            using (var access = plugin.Rooms.TryEnterRoom(request.Id))
            {
                if (access == null)
                {
                    throw new KeyNotFoundException("room not found");
                }

                var room = access.Room;
                roomId = room.Id;
                if (plugin.Bridge == null)
                {
                    throw new InvalidOperationException("session bridge is not initialized");
                }

                if (!plugin.Rooms.IsCurrentRoom(room) ||
                    !IsSameServer(room.ServerId, plugin.ResolveServerId()))
                {
                    return new { RoomId = room.Id, Sent = 0, Failed = 0, Skipped = 0 };
                }

                var snapshots = DeliveryTargets(plugin, room, access.Runtime);
                if (!plugin.Rooms.IsCurrentRoom(room) ||
                    !IsSameServer(room.ServerId, plugin.ResolveServerId()))
                {
                    return new { RoomId = room.Id, Sent = 0, Failed = 0, Skipped = 0 };
                }

                foreach (var userId in room.JoinedParticipantUserIds.ToList())
                {
                    if (!plugin.Rooms.IsCurrentRoom(room) ||
                        !room.IsJoined(userId) ||
                        !IsSameServer(room.ServerId, plugin.ResolveServerId()))
                    {
                        break;
                    }

                    if (!snapshots.TryGetValue(userId, out var snapshot) ||
                        snapshot == null ||
                        !snapshot.Online ||
                        snapshot.Capabilities == null ||
                        !snapshot.Capabilities.CanDisplayMessage)
                    {
                        skipped++;
                        continue;
                    }

                    messages.Add(new DisplayMessageTarget(
                        room,
                        room.AdminUserId,
                        userId,
                        snapshot,
                        "Watch Together",
                        request.Text ?? string.Empty,
                        3000));
                }
            }

            foreach (var message in messages)
            {
                var result = TrySendDisplayMessage(plugin, message);
                if (result == DisplayMessageResult.Sent)
                {
                    sent++;
                }
                else if (result == DisplayMessageResult.Skipped)
                {
                    skipped++;
                }
                else
                {
                    // A single display-message failure must not prevent the
                    // remaining current targets from receiving the message.
                    failed++;
                }
            }

            return new { RoomId = roomId, Sent = sent, Failed = failed, Skipped = skipped };
        }

        public object Get(GetUsersRequest request)
        {
            RequireAdmin();
            RequirePlugin();
            if (UserManager == null)
            {
                throw new ServiceUnavailableException(
                    "Watch Together is still initializing. Please retry shortly.");
            }
#pragma warning disable CS0618 // IUserManager.Users is obsolete but fine for an admin-only picker.
            return UserManager.Users
                .Select(u => new { Id = u.Id.ToString("N"), Name = u.Name })
                .OrderBy(u => u.Name)
                .ToList();
#pragma warning restore CS0618
        }

        public object Get(GetPluginInfoRequest request)
        {
            RequireAdmin();
            var plugin = RequirePlugin();
            return new
            {
                CurrentVersion = plugin.Version?.ToString(),
                RepositoryUrl = GitHubReleaseClient.RepositoryUrl,
            };
        }

        public object Get(GetGitHubTokenRequest request)
        {
            RequireAdmin();
            return new { Configured = RequireGitHubTokens().IsConfigured() };
        }

        public object Post(SetGitHubTokenRequest request)
        {
            RequireAdmin();
            var store = RequireGitHubTokens();
            store.SetToken(request?.Token);
            return new { Configured = true };
        }

        public object Delete(DeleteGitHubTokenRequest request)
        {
            RequireAdmin();
            var store = RequireGitHubTokens();
            store.Clear();
            return new { Configured = false };
        }

        private static IReadOnlyDictionary<string, SessionSnapshot> BuildSnapshots(
            Plugin plugin, Room room, RoomRuntime runtime = null)
        {
            var candidates = SampleRoomCandidates(plugin, room?.JoinedParticipantUserIds);
            return SelectSnapshots(candidates, room, runtime, DateTimeOffset.UtcNow);
        }

        private static IReadOnlyList<SessionSnapshot> SampleRoomCandidates(
            Plugin plugin, IEnumerable<string> userIds)
        {
            if (plugin?.Bridge == null || userIds == null)
            {
                return Array.Empty<SessionSnapshot>();
            }

            return new SessionBridgeSnapshotProvider(plugin.Bridge).GetSessionSnapshots(userIds);
        }

        private static IReadOnlyDictionary<string, SessionSnapshot> SelectSnapshots(
            IReadOnlyList<SessionSnapshot> candidates,
            Room room,
            RoomRuntime runtime,
            DateTimeOffset now)
        {
            return SessionSelector.SelectWithPreviousDiagnostics(
                candidates,
                room?.JoinedParticipantUserIds,
                now,
                SessionSelector.StaleSessionTimeoutSeconds,
                runtime?.Previous,
                preservePreviousRecovery: runtime != null &&
                    (runtime.State == RoomState.Watching || runtime.State == RoomState.Handoff)).Selected;
        }

        // Selection may legitimately choose a replacement for a future poll.
        // A side effect of the current room operation may not follow it there.
        private static IReadOnlyDictionary<string, SessionSnapshot> DeliveryTargets(
            Plugin plugin, Room room, RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> captured = null, bool manualControl = false)
        {
            var bound = captured ?? runtime.Previous;
            var candidates = SampleRoomCandidates(plugin, room.JoinedParticipantUserIds);
            var selected = SessionSelector.SelectWithPrevious(
                candidates, room.JoinedParticipantUserIds, DateTimeOffset.UtcNow, bound);

            foreach (var user in room.JoinedParticipantUserIds)
            {
                if (!selected.TryGetValue(user, out var current)) continue;
                // A new explicit admin action can target a restarted playback on
                // the same device. A delayed leave or message cannot inherit it.
                bool hasBinding = bound.TryGetValue(user, out var original) && original != null;
                if (current.PlaybackInvalidated || (!hasBinding && captured != null) ||
                    (hasBinding && (!HasSameSessionIdentity(original, current) ||
                        (original.SupportsRemoteControl && !current.SupportsRemoteControl) ||
                        (!manualControl && original.IsDifferentPlayback(current)))))
                {
                    selected.Remove(user);
                }
            }
            return selected;
        }

        private static void NotifyMembershipChange(
            Plugin plugin, string roomId, string changedUserId, string text,
            IReadOnlyDictionary<string, SessionSnapshot> beforeLeave = null)
        {
            bool participantLeft = beforeLeave != null;
            if (!IsSyncNotificationsEnabled(plugin) || plugin.Bridge == null)
            {
                return;
            }

            var messages = new List<DisplayMessageTarget>();
            using (var access = plugin.Rooms.TryEnterRoom(roomId))
            {
                if (access == null)
                {
                    return;
                }
                var room = access.Room;
                if (!plugin.Rooms.IsCurrentRoom(room) || !IsSameServer(room.ServerId, plugin.ResolveServerId()) ||
                    (participantLeft && room.IsJoined(changedUserId)))
                {
                    return;
                }
                var snapshots = DeliveryTargets(plugin, room, access.Runtime, beforeLeave);
                if (!plugin.Rooms.IsCurrentRoom(room) || !IsSameServer(room.ServerId, plugin.ResolveServerId()) ||
                    (participantLeft && room.IsJoined(changedUserId)))
                {
                    return;
                }
                foreach (var userId in room.JoinedParticipantUserIds.ToList())
                {
                    if (string.Equals(userId, changedUserId, StringComparison.OrdinalIgnoreCase) ||
                        !plugin.Rooms.IsCurrentRoom(room) || !room.IsJoined(userId))
                    {
                        continue;
                    }
                    if (!snapshots.TryGetValue(userId, out var snapshot) || snapshot == null || !snapshot.Online ||
                        snapshot.Capabilities == null || !snapshot.Capabilities.CanDisplayMessage)
                    {
                        continue;
                    }
                    messages.Add(new DisplayMessageTarget(
                        room,
                        room.AdminUserId,
                        userId,
                        snapshot,
                        "一起观看",
                        text,
                        3000));
                }
            }

            foreach (var message in messages)
            {
                TrySendDisplayMessage(plugin, message, requireSyncNotifications: true,
                    departedUserId: participantLeft ? changedUserId : null, captured: beforeLeave);
            }
        }

        private static void NotifyAdminPlaybackAction(Plugin plugin, RoomActionResult result, string action, IReadOnlyDictionary<string, SessionSnapshot> actionSnapshots)
        {
            if (actionSnapshots == null || !IsSyncNotificationsEnabled(plugin) || plugin.Bridge == null || result?.Users == null) return;
            var messages = new List<DisplayMessageTarget>();
            using (var access = plugin.Rooms.TryEnterRoom(result.RoomId))
            {
                if (access == null) return;
                var room = access.Room;
                if (!plugin.Rooms.IsCurrentRoom(room) || !IsSameServer(room.ServerId, plugin.ResolveServerId())) return;
                string text = string.Equals(action, "pause", StringComparison.OrdinalIgnoreCase)
                    ? "管理员已请求暂停播放" : "管理员已请求继续播放";
                var snapshots = DeliveryTargets(plugin, room, access.Runtime, actionSnapshots);
                if (!plugin.Rooms.IsCurrentRoom(room) || !IsSameServer(room.ServerId, plugin.ResolveServerId())) return;
                foreach (var userId in result.Users)
                {
                    if (!room.IsJoined(userId)) continue;
                    if (!snapshots.TryGetValue(userId, out var snapshot) || snapshot == null || !snapshot.Online || snapshot.Capabilities?.CanDisplayMessage != true) continue;
                    messages.Add(new DisplayMessageTarget(
                        room,
                        room.AdminUserId,
                        userId,
                        snapshot,
                        "一起观看",
                        text,
                        3000));
                }
            }

            foreach (var message in messages)
            {
                TrySendDisplayMessage(plugin, message, requireSyncNotifications: true, captured: actionSnapshots);
            }
        }

        private static DisplayMessageResult TrySendDisplayMessage(Plugin plugin, DisplayMessageTarget message,
            bool requireSyncNotifications = false, string departedUserId = null,
            IReadOnlyDictionary<string, SessionSnapshot> captured = null)
        {
            try
            {
                SessionSnapshot snapshot;
                var rooms = plugin.Rooms;
                using (var access = rooms?.TryEnterRoom(message.RoomId))
                {
                    if (access == null || !ReferenceEquals(access.Room, message.Room) ||
                        !ReferenceEquals(plugin.Rooms, rooms) || plugin.Bridge == null ||
                        (requireSyncNotifications && !IsSyncNotificationsEnabled(plugin)) ||
                        !access.Room.IsJoined(message.UserId) ||
                        (departedUserId != null && access.Room.IsJoined(departedUserId)) ||
                        !IsSameServer(message.ServerId, plugin.ResolveServerId()))
                    {
                        return DisplayMessageResult.Skipped;
                    }

                    var snapshots = DeliveryTargets(plugin, access.Room, access.Runtime, captured);
                    if (!snapshots.TryGetValue(message.UserId, out snapshot) ||
                        snapshot == null || !snapshot.Online ||
                        snapshot.Capabilities?.CanDisplayMessage != true ||
                        !HasSameSessionIdentity(message.Snapshot, snapshot) ||
                        message.Snapshot.IsDifferentPlayback(snapshot) ||
                        !ReferenceEquals(plugin.Rooms, rooms) || !rooms.IsCurrentRoom(message.Room) ||
                        !access.Room.IsJoined(message.UserId) ||
                        (departedUserId != null && access.Room.IsJoined(departedUserId)) ||
                        !IsSameServer(message.ServerId, plugin.ResolveServerId()))
                    {
                        return DisplayMessageResult.Skipped;
                    }
                }

                // A preceding send can block while membership or session identity
                // changes. Revalidate each unsent target, but keep transport outside
                // the gate so it cannot prevent those lifecycle transitions.
                // Explicit administrator messages remain independent of automatic notices.
                if (requireSyncNotifications && !IsSyncNotificationsEnabled(plugin))
                    return DisplayMessageResult.Skipped;
                // Custom administrator messages are sent verbatim.
                var language = requireSyncNotifications ? NotificationText.LanguageFor(message.UserId, plugin.GetNotificationLanguage) : "zh";
                string header = requireSyncNotifications ? NotificationText.Translate(message.Header, message.UserId, _ => language) : message.Header;
                string text = requireSyncNotifications ? NotificationText.Translate(message.Text, message.UserId, _ => language) : message.Text;
                var messageIssuer = plugin.Issuer as IMessageIssuer;
                if (messageIssuer != null)
                {
                    return messageIssuer.TryIssueMessage(
                        message.RoomId,
                        message.ControllingUserId,
                        message.UserId,
                        snapshot,
                        header,
                        text,
                        message.TimeoutMs,
                        DateTimeOffset.UtcNow,
                        out _) ? DisplayMessageResult.Sent : DisplayMessageResult.Failed;
                }

                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    plugin.Bridge.SendDisplayMessageAsync(
                            message.ControllingUserId,
                            snapshot.SessionId,
                            header,
                            text,
                            message.TimeoutMs,
                            timeout.Token)
                        .GetAwaiter().GetResult();
                    return DisplayMessageResult.Sent;
                }
            }
            catch
            {
                return DisplayMessageResult.Failed;
            }
        }

        private static void NotifyAdminResync(Plugin plugin, string roomId)
        {
            NotifyMembershipChange(plugin, roomId, null, "管理员已发起重新同步，请稍候");
        }

        private static void NotifyParticipantResync(Plugin plugin, string roomId, string requesterUserId)
        {
            NotifyMembershipChange(plugin, roomId, requesterUserId, "参与者已请求重新同步，请稍候");
        }

        private enum DisplayMessageResult
        {
            Sent,
            Failed,
            Skipped,
        }

        private sealed class DisplayMessageTarget
        {
            public DisplayMessageTarget(
                Room room,
                string controllingUserId,
                string userId,
                SessionSnapshot snapshot,
                string header,
                string text,
                int timeoutMs)
            {
                Room = room;
                ServerId = room.ServerId;
                ControllingUserId = controllingUserId;
                UserId = userId;
                Snapshot = snapshot;
                Header = header;
                Text = text;
                TimeoutMs = timeoutMs;
            }

            public Room Room { get; }

            public string RoomId => Room.Id;

            public string ServerId { get; }

            public string ControllingUserId { get; }

            public string UserId { get; }

            public SessionSnapshot Snapshot { get; }

            public string Header { get; }

            public string Text { get; }

            public int TimeoutMs { get; }
        }

        private static bool IsSyncNotificationsEnabled(Plugin plugin)
        {
            try
            {
                return plugin?.Configuration?.NotifyOnSyncActions != false;
            }
            catch
            {
                // Test doubles and partially initialized plugins have no
                // configuration object; retain the enabled default.
                return true;
            }
        }

        private static string GetStatusReason(Plugin plugin, Room room, RoomRuntime runtime)
        {
            return runtime == null
                ? "waiting_for_playback"
                : GetStatusReason(plugin, room, runtime, runtime.State, runtime.Error);
        }

        private static string GetStatusReason(
            Plugin plugin,
            Room room,
            RoomRuntime runtime,
            RoomState state,
            string error)
        {
            if (room == null || runtime == null) return "waiting_for_playback";
            if (!IsSameServer(room.ServerId, plugin.ResolveServerId())) return "server_unavailable";
            if (runtime.SnapshotUnavailable) return "snapshot_unavailable";
            if (state == RoomState.Handoff) return "media_handoff";
            if (state == RoomState.Recovering) return "transient_recovery";
            if (string.Equals(error, "停止后播放位置相差较大，请使用重新同步确认恢复", StringComparison.Ordinal)) return "stop_resume_confirmation_required";
            if (string.Equals(error, "两位参与者打开了不同视频，暂不发送同步指令", StringComparison.Ordinal)) return "different_video";
            if (string.Equals(error, "播放已停止，等待双方重新打开同一视频", StringComparison.Ordinal)) return "playback_stopped";
            if (error != null && error.StartsWith("media handoff ", StringComparison.Ordinal)) return "handoff_failed";
            if (error != null && error.StartsWith("participant resync ", StringComparison.Ordinal)) return "participant_resync_failed";
            if (!string.IsNullOrEmpty(error)) return "command_failed";
            if (room.JoinedParticipantUserIds.Count < room.ParticipantUserIds.Count) return "member_left";
            if (state == RoomState.Barrier) return "aligning";
            if (state == RoomState.Watching) return "watching";
            switch (runtime.LastEligibilityFailureReason)
            {
                case RoomEligibilityFailureReason.RemoteControlUnsupportedOrMismatch: return "remote_control_unavailable";
                case RoomEligibilityFailureReason.InvalidOrDifferentRuntime: return "media_mismatch";
                case RoomEligibilityFailureReason.PlaybackRateNotOne: return "unsupported_playback_rate";
                default: return "waiting_for_playback";
            }
        }

        private static bool HasSameSessionIdentity(SessionSnapshot expected, SessionSnapshot current)
        {
            return expected != null && current != null &&
                string.Equals(expected.UserId, current.UserId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(expected.SessionId, current.SessionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(expected.ItemId, current.ItemId, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameServer(string roomServerId, string currentServerId)
        {
            return !string.IsNullOrWhiteSpace(roomServerId) &&
                !string.IsNullOrWhiteSpace(currentServerId) &&
                string.Equals(roomServerId, currentServerId, StringComparison.OrdinalIgnoreCase);
        }

        private Plugin RequireRuntime(bool requireBridge, bool requireIssuer, bool requireInvitations = false)
        {
            var plugin = RequirePlugin();
            if (plugin.Rooms == null || (requireInvitations && plugin.Invitations == null) ||
                (requireBridge && plugin.Bridge == null) ||
                (requireIssuer && plugin.Issuer == null))
            {
                throw new ServiceUnavailableException(
                    "Watch Together is still initializing. Please retry shortly.");
            }

            return plugin;
        }

        private Plugin RequirePlugin()
        {
            return RuntimePlugin ?? Plugin.Instance ?? throw new ServiceUnavailableException(
                "Watch Together is still initializing. Please retry shortly.");
        }

        private GitHubTokenStore RequireGitHubTokens()
        {
            var plugin = RequirePlugin();
            return plugin.GitHubTokens ?? throw new ServiceUnavailableException(
                "Watch Together is still initializing. Please retry shortly.");
        }

        private object[] BuildParticipantSummaries(Room room)
        {
            return (room?.ParticipantUserIds ?? Array.Empty<string>())
                .Select(userId => new
                {
                    Id = userId,
                    Name = GetParticipantName(userId),
                    Joined = room.IsJoined(userId),
                    IsPrimary = string.Equals(userId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase),
                })
                .Cast<object>()
                .ToArray();
        }

        private string GetParticipantName(string userId)
        {
            try
            {
                var user = UserManager?.GetUserById(userId);
                if (!string.IsNullOrWhiteSpace(user?.Name))
                {
                    return user.Name;
                }
            }
            catch
            {
                // A missing/deleted user must not make a room response fail.
            }

            return null;
        }

        private static string ToPublicError(string error)
        {
            if (string.IsNullOrEmpty(error))
            {
                return null;
            }

            // Preserve only stable, intentionally user-facing room outcomes.
            switch (error)
            {
                case "room server is unavailable":
                case "manual action conflicts with active synchronization":
                case "两位参与者打开了不同视频，暂不发送同步指令":
                case "播放已停止，等待双方重新打开同一视频":
                    return error;
                default:
                    return "command_failed";
            }
        }

        private string CurrentUserId()
        {
            var auth = AuthorizationContext.GetAuthorizationInfo(Request);
            return auth.User?.Id.ToString("N");
        }

        private bool IsAdmin()
        {
            var auth = AuthorizationContext.GetAuthorizationInfo(Request);
            return auth.User?.Policy?.IsAdministrator == true;
        }

        private void RequireAdmin()
        {
            if (!IsAdmin())
            {
                throw new UnauthorizedAccessException("administrator privileges required");
            }
        }
    }
}
