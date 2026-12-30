using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // A purely local, opt-in camera-view convenience. Does not take locks,
    // modify Scenes or send operations to the authoritative Server.
    public static class TeamForgeCameraFollowPolicy
    {
        public static bool TryValidateTarget(
            PresenceRecord member,
            string expectedUserId,
            string expectedConnectionId,
            string localSceneGuid,
            out string error)
        {
            if (string.IsNullOrWhiteSpace(localSceneGuid))
            {
                error = "Save and open the same Scene as your teammate before following.";
                return false;
            }
            if (!TeamForgePresenceValidation.TryValidate(member, out _))
            {
                error = "The teammate has no valid Presence state.";
                return false;
            }
            if (string.IsNullOrEmpty(expectedUserId) ||
                !string.Equals(member.userId, expectedUserId, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(expectedConnectionId) ||
                !string.Equals(member.connectionId, expectedConnectionId, StringComparison.Ordinal))
            {
                error = "The teammate has changed connection. Choose Follow again.";
                return false;
            }
            if (string.IsNullOrEmpty(member.sceneId) ||
                !string.Equals(member.sceneId, localSceneGuid, StringComparison.Ordinal))
            {
                error = "Camera follow requires the same saved Scene identity; it will not switch Scenes.";
                return false;
            }
            // With domain reload disabled, a teammate can enter Play without
            // changing the connection, saved Scene or advertised Scene View.
            if (string.Equals(member.activity, "Play Mode", StringComparison.Ordinal))
            {
                error = "The teammate is in Play Mode. Choose Follow again after they return to Edit Mode.";
                return false;
            }
            if (!member.hasSceneView)
            {
                error = "The teammate is not sharing a Scene View camera right now.";
                return false;
            }
            var rotation = member.cameraRotation;
            var lengthSquared = (double)rotation.x * rotation.x +
                                (double)rotation.y * rotation.y +
                                (double)rotation.z * rotation.z +
                                (double)rotation.w * rotation.w;
            if (lengthSquared < 0.25 || lengthSquared > 4)
            {
                error = "The teammate's Scene View rotation is not a usable quaternion.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        // We cannot know the sender's 2..60-second Presence heartbeat from
        // the received record. Using the *local* Editor setting can falsely
        // retire a healthy 60-second sender after just 12..15 seconds.
        // Allow bounded jitter around the maximum supported remote period,
        // while still retiring an unreachable/stale teammate after 150s.
        public static bool IsFresh(double now, double lastObserved)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) ||
                double.IsNaN(lastObserved) || double.IsInfinity(lastObserved) ||
                now < lastObserved)
            {
                return false;
            }
            const double MaximumPresenceSilenceSeconds = 150;
            return now - lastObserved <= MaximumPresenceSilenceSeconds;
        }
    }

    [InitializeOnLoad]
    public static class TeamForgeCameraFollowService
    {
        private const double ApplyIntervalSeconds = 0.2;
        private const string StaleReason = "Teammate Presence updates went stale; camera follow stopped.";
        private const float OverlayTop = 58f;
        private static readonly Rect OverlayArea = new Rect(12, OverlayTop, 360, 50);

        private static string _userId = string.Empty;
        private static string _remoteConnectionId = string.Empty;
        private static string _localConnectionId = string.Empty;
        private static string _sceneGuid = string.Empty;
        private static string _displayName = string.Empty;
        private static SceneView _targetView;
        private static FollowCursor _cursor;

        // Server wall-clock milliseconds can repeat or step backwards. Each
        // accepted Presence message replaces its member record; changes from
        // other members leave that reference alone.
        internal struct FollowCursor
        {
            private PresenceRecord _observed;
            private PresenceRecord _applied;
            private double _nextApplyAt;
            public double LastObservedAt { get; private set; }

            public FollowCursor(PresenceRecord initial, double now)
            {
                _observed = _applied = initial;
                LastObservedAt = now;
                _nextApplyAt = 0;
            }

            internal static bool TryStart(TeamForgePresenceRegistry registry, PresenceRecord member,
                double now, out FollowCursor cursor)
            {
                cursor = default;
                if (!registry.TryGetObservedAt(member, out var observedAt) ||
                    !TeamForgeCameraFollowPolicy.IsFresh(now, observedAt)) return false;
                cursor = new FollowCursor(member, observedAt);
                return true;
            }

            public bool TryObserve(PresenceRecord member, double observedAt)
            {
                if (ReferenceEquals(member, _observed)) return true;
                // A queued Presence callback can run before Update after an Editor stall.
                // A fresh pose permits a new Follow, not a silent restart of an expired one.
                if (!TeamForgeCameraFollowPolicy.IsFresh(observedAt, LastObservedAt)) return false;
                _observed = member;
                LastObservedAt = observedAt;
                return true;
            }

            public bool TryAdvance(double now)
            {
                if (now < _nextApplyAt || ReferenceEquals(_observed, _applied)) return false;
                _nextApplyAt = now + ApplyIntervalSeconds;
                _applied = _observed;
                return true;
            }
        }

        private static string _message = "Select Follow Camera beside a teammate to start.";

        static TeamForgeCameraFollowService()
        {
            EditorApplication.update += Update;
            SceneView.duringSceneGui += DuringSceneGui;
            TeamForgeConnectionService.Changed += CheckConnection;
            TeamForgePresenceService.Registry.Changed += OnPresenceChanged;
            EditorSceneManager.activeSceneChangedInEditMode += (_, __) => Stop("Scene changed; camera follow stopped.");
            EditorApplication.playModeStateChanged += _ => Stop("Editor mode changed; camera follow stopped.");
            AssemblyReloadEvents.beforeAssemblyReload += () => Stop("Camera follow ended for assembly reload.");
            EditorApplication.quitting += () => Stop("Editor closing; camera follow stopped.");
        }

        public static event Action Changed;
        public static long Version { get; private set; }
        public static bool IsFollowing => !string.IsNullOrEmpty(_userId);
        public static string Status => IsFollowing
            ? $"Following {_displayName} · Esc / Scene View input / Stop to exit"
            : _message;

        public static bool IsFollowingUser(string userId) =>
            IsFollowing && string.Equals(_userId, userId, StringComparison.Ordinal);

        public static bool CanFollow(PresenceRecord member)
        {
            return TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                   TeamForgeConnectionService.PresenceAvailable &&
                   !EditorApplication.isPlayingOrWillChangePlaymode &&
                   member != null &&
                   member.userId != TeamForgePresenceService.LocalUserId &&
                   FollowCursor.TryStart(TeamForgePresenceService.Registry, member,
                       EditorApplication.timeSinceStartup, out _) &&
                   TeamForgeCameraFollowPolicy.TryValidateTarget(
                       member, member.userId, member.connectionId, CurrentSceneGuid(), out _);
        }

        public static bool TryStart(string userId, out string error)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Connected ||
                !TeamForgeConnectionService.PresenceAvailable ||
                EditorApplication.isPlayingOrWillChangePlaymode ||
                string.IsNullOrWhiteSpace(userId) ||
                userId == TeamForgePresenceService.LocalUserId ||
                !TeamForgePresenceService.Registry.TryGet(userId, out var member))
            {
                error = "Connect to a Presence-capable session with an active teammate first.";
                return false;
            }

            var sceneGuid = CurrentSceneGuid();
            if (!TeamForgeCameraFollowPolicy.TryValidateTarget(
                    member, userId, member.connectionId, sceneGuid, out error))
            {
                return false;
            }

            if (!FollowCursor.TryStart(TeamForgePresenceService.Registry, member,
                    EditorApplication.timeSinceStartup, out var cursor))
            {
                error = "The teammate's camera is stale. Wait for a new Presence update.";
                return false;
            }

            var view = SceneView.lastActiveSceneView ?? EditorWindow.GetWindow<SceneView>();
            if (view == null)
            {
                error = "Open a Scene View to follow your teammate.";
                return false;
            }

            var localConnectionId = TeamForgeConnectionService.ConnectionId;
            if (string.IsNullOrEmpty(localConnectionId))
            {
                error = "Wait until the local connection is ready.";
                return false;
            }

            // A deliberate switch to a different teammate retires the old
            // SceneView overlay before binding the new viewport owner.
            if (IsFollowing) Stop("Switched to a different teammate.");

            _userId = member.userId;
            _remoteConnectionId = member.connectionId;
            _localConnectionId = localConnectionId;
            _sceneGuid = sceneGuid;
            _displayName = member.displayName;
            _targetView = view;
            _cursor = cursor;
            _message = string.Empty;
            Version++;
            Changed?.Invoke();
            Apply(member);
            view.ShowNotification(new GUIContent(TeamForgeEditorLanguage.UseKorean()
                ? "팀원의 카메라를 따라가는 중 · Esc를 누르거나 Scene 뷰를 움직이면 멈춥니다"
                : "Following teammate camera · Esc or use Scene View to stop"));
            error = string.Empty;
            return true;
        }

        public static void Stop()
        {
            Stop("Camera follow stopped.");
        }

        private static void Stop(string reason)
        {
            if (!IsFollowing) return;

            var previousView = _targetView;
            _userId = string.Empty;
            _remoteConnectionId = string.Empty;
            _localConnectionId = string.Empty;
            _sceneGuid = string.Empty;
            _displayName = string.Empty;
            _targetView = null;
            _cursor = default;
            _message = reason;
            Version++;
            Changed?.Invoke();
            if (previousView != null) previousView.Repaint();
        }

        private static void CheckConnection()
        {
            if (!IsFollowing) return;
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Connected ||
                !TeamForgeConnectionService.PresenceAvailable ||
                TeamForgeConnectionService.ConnectionId != _localConnectionId)
            {
                Stop("Connection changed; camera follow stopped.");
            }
        }

        private static void OnPresenceChanged()
        {
            if (!IsFollowing) return;
            if (!TeamForgePresenceService.Registry.TryGet(_userId, out var member) ||
                !TeamForgePresenceService.Registry.TryGetObservedAt(member, out var observedAt))
            {
                Stop("Teammate unavailable; camera follow stopped.");
                return;
            }
            if (!TeamForgeCameraFollowPolicy.TryValidateTarget(
                    member, _userId, _remoteConnectionId, _sceneGuid, out var reason))
            {
                Stop("Camera follow stopped. " + reason);
                return;
            }
            if (!_cursor.TryObserve(member, observedAt)) Stop(StaleReason);
        }

        private static void Update()
        {
            if (!IsFollowing) return;
            CheckConnection();
            if (!IsFollowing) return;

            if (_targetView == null || EditorApplication.isPlayingOrWillChangePlaymode ||
                !string.Equals(CurrentSceneGuid(), _sceneGuid, StringComparison.Ordinal))
            {
                Stop("Local Scene or Editor mode changed; camera follow stopped.");
                return;
            }

            if (!TeamForgePresenceService.Registry.TryGet(_userId, out var member) ||
                !TeamForgeCameraFollowPolicy.TryValidateTarget(
                    member, _userId, _remoteConnectionId, _sceneGuid, out _))
            {
                Stop("Teammate camera unavailable; camera follow stopped.");
                return;
            }

            var now = EditorApplication.timeSinceStartup;
            if (!TeamForgeCameraFollowPolicy.IsFresh(now, _cursor.LastObservedAt))
            {
                Stop(StaleReason);
                return;
            }
            if (_cursor.TryAdvance(now)) Apply(member);
        }

        private static void Apply(PresenceRecord member)
        {
            if (!IsFollowing || _targetView == null) return;
            TeamForgePresenceService.ApplyRemoteCamera(_targetView, member);
        }

        private static string CurrentSceneGuid()
        {
            var scene = SceneManager.GetActiveScene();
            return scene.IsValid() && !string.IsNullOrEmpty(scene.path)
                ? AssetDatabase.AssetPathToGUID(scene.path)
                : string.Empty;
        }

        internal static bool IsManualPointerInput(EventType type, EventType rawType, Vector2 position)
        {
            // Editor handles can consume a drag before duringSceneGui. Observe the
            // original gesture without taking it away from the tool or the overlay.
            if (type == EventType.Used) type = rawType;
            return (type == EventType.MouseDown || type == EventType.MouseDrag ||
                    type == EventType.ScrollWheel) && !OverlayArea.Contains(position);
        }

        private static void DuringSceneGui(SceneView view)
        {
            if (!IsFollowing || view == null || view != _targetView) return;
            var current = Event.current;
            if (current == null) return;

            if (current.type == EventType.KeyDown && current.keyCode == KeyCode.Escape)
            {
                Stop();
                current.Use();
                return;
            }
            if (IsManualPointerInput(current.type, current.rawType, current.mousePosition))
            {
                Stop("Local Scene View input; camera follow stopped.");
                return;
            }

            Handles.BeginGUI();
            GUI.Box(OverlayArea, GUIContent.none, EditorStyles.helpBox);
            GUI.Label(new Rect(24, OverlayTop + 6, 260, 32),
                $"TeamForge · following {_displayName}", EditorStyles.boldLabel);
            if (GUI.Button(new Rect(295, OverlayTop + 10, 66, 27), "Stop"))
            {
                Stop();
            }
            Handles.EndGUI();
        }
    }
}
