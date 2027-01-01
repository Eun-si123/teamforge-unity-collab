using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // Multi-object Transform sharing keeps one authority state per selected
    // object. These tests drive the routing and bookkeeping without a server;
    // the per-object authority checks themselves are the single-object ones
    // covered by TeamForgeTransformConflictRecoveryTests.
    public sealed class TeamForgeTransformMultiSelectionTests
    {
        private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
        private const string SceneId = "multi-selection-scene";
        private const string PrimaryId = "multi-selection-primary";
        private const string SecondaryId = "multi-selection-secondary";
        private static readonly Type ServiceType = typeof(TeamForgeTransformSyncService);

        [TestCase("Auto", SystemLanguage.Korean, true)]
        [TestCase("Auto", SystemLanguage.English, false)]
        [TestCase("English", SystemLanguage.Korean, false)]
        [TestCase("Korean", SystemLanguage.English, true)]
        [TestCase("unknown", SystemLanguage.Korean, true)]
        public void SharedEditorLanguageUsesTheExistingPreference(string preference, SystemLanguage language, bool expected)
        {
            Assert.That(TeamForgeEditorLanguage.ResolveKorean(preference, language), Is.EqualTo(expected));
        }

        [Test]
        public void SceneLockNoticesFollowLiveLanguagePreferenceAndNameOnlyTheLockedObject()
        {
            var key = TeamForgeEditorLanguage.PreferenceKey;
            var hadPreference = EditorPrefs.HasKey(key);
            var originalPreference = EditorPrefs.GetString(key);
            var originalSelection = Selection.objects;
            var locked = new GameObject("Locked");
            var unlocked = new GameObject("Unrelated");
            try
            {
                foreach (var preference in new[] { "English", "Korean" })
                {
                    EditorPrefs.SetString(key, preference);
                    var korean = preference == "Korean";
                    Selection.objects = new UnityEngine.Object[] { locked };
                    var single = TeamForgeTransformSyncService.SceneViewForeignLockBanner(locked, "Peer B");
                    Assert.That(single, Does.Contain(korean ? "잠금: Peer B" : "Locked by Peer B"));
                    Assert.That(single, Does.Contain(korean ? "되돌려집니다" : "will be reverted"));
                    Assert.That(TeamForgeTransformSyncService.SceneViewForeignLockBadge("Peer B"),
                        Is.EqualTo(korean ? "보기 전용 · Peer B" : "VIEW ONLY · Peer B"));
                    Selection.objects = new UnityEngine.Object[] { unlocked, locked };
                    var mixed = TeamForgeTransformSyncService.SceneViewForeignLockBanner(locked, "Peer B");
                    Assert.That(mixed, Does.Contain(korean ? "Locked (잠금: Peer B)" : "Locked is locked by Peer B"));
                    Assert.That(mixed, Does.Not.Contain(unlocked.name));
                    Assert.That(mixed, Does.Contain(korean ? "되돌려집니다" : "will be reverted"));
                }
            }
            finally
            {
                Selection.objects = originalSelection;
                if (hadPreference) EditorPrefs.SetString(key, originalPreference);
                else EditorPrefs.DeleteKey(key);
                UnityEngine.Object.DestroyImmediate(locked);
                UnityEngine.Object.DestroyImmediate(unlocked);
            }
        }

        [Test]
        public void WithoutABatchingServerTheSelectionLimitIsTheOlderLockLimit()
        {
            Assert.That(TeamForgeConnectionService.RealtimeBatchAvailable, Is.False);
            Assert.That(TeamForgeTransformSyncService.MaximumTrackedSelection, Is.EqualTo(8));
        }

        [Test]
        public void LookupsSkipDestroyedTargetsAndUseTheCurrentFocusBeforeSelectionChanges()
        {
            var primary = new GameObject("Primary");
            var removed = new GameObject("Removed");
            var secondary = new GameObject("Secondary");
            try
            {
                ResetAll();
                ConfigurePrimary(primary, "initial");
                AddSecondary(removed, SecondaryId, TeamForgeTransformState.Capture(removed.transform), "shared");
                var live = AddSecondary(secondary, SecondaryId,
                    TeamForgeTransformState.Capture(secondary.transform), "shared");
                UnityEngine.Object.DestroyImmediate(removed);

                var byId = ServiceType.GetMethod("TargetFor", StaticNonPublic, null,
                    new[] { typeof(string), typeof(string) }, null);
                var byObject = ServiceType.GetMethod("TargetFor", StaticNonPublic, null,
                    new[] { typeof(GameObject) }, null);
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(2));
                Assert.That(byId.Invoke(null, new object[] { SceneId, SecondaryId }), Is.SameAs(live));
                Assert.That(byObject.Invoke(null, new object[] { removed }), Is.Null);
                Assert.That(byObject.Invoke(null, new object[] { secondary }), Is.SameAs(live));
                Assert.That(Invoke("TargetForLockRequest", "shared"), Is.SameAs(live));

                using ((IDisposable)Invoke("FocusOn", live))
                {
                    Set("_pendingLockRequestId", "changed");
                    Assert.That(Invoke("TargetForLockRequest", "shared"), Is.Null);
                    Assert.That(Invoke("TargetForLockRequest", "changed"), Is.SameAs(live));
                    Set("_selectedObject", null);
                    Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(1));
                    Assert.That(byId.Invoke(null, new object[] { SceneId, SecondaryId }), Is.Null);
                }
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(primary));
                Assert.That(Field<string>("_pendingLockRequestId"), Is.EqualTo("initial"));
            }
            finally
            {
                ResetAll();
                if (removed != null) UnityEngine.Object.DestroyImmediate(removed);
                UnityEngine.Object.DestroyImmediate(secondary);
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        [Test]
        public void LockDenialIsRoutedToTheSelectedObjectItNames()
        {
            var primary = new GameObject("Multi Selection Primary");
            var secondary = new GameObject("Multi Selection Secondary");
            try
            {
                ResetAll();
                ConfigurePrimary(primary, "primary-request");
                secondary.transform.localPosition = new Vector3(1f, 2f, 3f);
                var confirmed = TeamForgeTransformState.Capture(secondary.transform);
                secondary.transform.localPosition = new Vector3(40f, 50f, 60f);
                var target = AddSecondary(secondary, SecondaryId, confirmed, "secondary-request");

                var denial = new LockDeniedMessage
                {
                    type = "lock_denied",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = "secondary-request",
                    reason = "locked_by_other_user",
                    lockState = PeerLock(SecondaryId),
                };
                Invoke("OnTransformMessageReceived", "lock_denied", TeamForgeProtocol.Serialize(denial));

                Assert.That(TargetValue<string>(target, "PendingLockRequestId"), Is.Empty);
                Assert.That(TargetValue<string>(target, "Status"), Is.EqualTo("Locked by Peer B."));
                Assert.That(secondary.transform.localPosition, Is.EqualTo(confirmed.LocalPosition));
                Assert.That(Field<string>("_pendingLockRequestId"), Is.EqualTo("primary-request"),
                    "A denial for another selected object must not touch the active selection.");
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(primary));
            }
            finally
            {
                ResetAll();
                UnityEngine.Object.DestroyImmediate(secondary);
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        [Test]
        public void LockLimitRefusalStopsRetriesForThatObjectOnly()
        {
            var primary = new GameObject("Multi Selection Primary");
            var secondary = new GameObject("Multi Selection Secondary");
            try
            {
                ResetAll();
                ConfigurePrimary(primary, "primary-request");
                var target = AddSecondary(
                    secondary,
                    SecondaryId,
                    TeamForgeTransformState.Capture(secondary.transform),
                    "limited-request");

                Invoke("OnProtocolErrorReceived", new ProtocolErrorMessage
                {
                    type = "protocol_error",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = "limited-request",
                    code = "connection_lock_limit",
                    message = "This connection's lock safety limit was reached.",
                });

                Assert.That(TargetValue<bool>(target, "LockLimitRefused"), Is.True);
                Assert.That(TargetValue<string>(target, "PendingLockRequestId"), Is.Empty);
                Assert.That(TargetValue<string>(target, "Status"), Does.Contain("connection_lock_limit"));
                Assert.That(Field<bool>("_lockLimitRefused"), Is.False);
                Assert.That(Field<string>("_pendingLockRequestId"), Is.EqualTo("primary-request"));
                Assert.That(TeamForgeTransformSyncService.SelectedLockStatus, Does.Contain("connection_lock_limit"),
                    "The selection summary must name the object whose edits are not shared.");
            }
            finally
            {
                ResetAll();
                UnityEngine.Object.DestroyImmediate(secondary);
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        [Test]
        public void ExplicitLockRequestClearsTheActiveSelectionsLimitRefusal()
        {
            var primary = new GameObject("Multi Selection Primary");
            try
            {
                ResetAll();
                ConfigurePrimary(primary, "primary-request");
                Invoke("OnProtocolErrorReceived", new ProtocolErrorMessage
                {
                    type = "protocol_error",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = "primary-request",
                    code = "session_lock_limit",
                    message = "The session lock safety limit was reached.",
                });
                Assert.That(Field<bool>("_lockLimitRefused"), Is.True);
                Assert.That((bool)Invoke("SendLockRequest", false), Is.False);

                TeamForgeTransformSyncService.RequestSelectedLock();
                Assert.That(Field<bool>("_lockLimitRefused"), Is.False);

                Invoke("OnProtocolErrorReceived", new ProtocolErrorMessage
                {
                    type = "protocol_error",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = "unrelated-request",
                    code = "connection_lock_limit",
                    message = "Unrelated.",
                });
                Assert.That(Field<bool>("_lockLimitRefused"), Is.False);
            }
            finally
            {
                ResetAll();
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        [Test]
        public void SelectionSummaryCountsSharedLockedAndUntrackedObjects()
        {
            var primary = new GameObject("Multi Selection Primary");
            var secondary = new GameObject("Multi Selection Secondary");
            try
            {
                ResetAll();
                ConfigurePrimary(primary, string.Empty);
                Set("_selectedLockGranted", true);
                Set("_selectedLockStatus", "Lock owned.");
                Assert.That(TeamForgeTransformSyncService.SelectedLockStatus, Is.EqualTo("Lock owned."));

                AddSecondary(secondary, SecondaryId, TeamForgeTransformState.Capture(secondary.transform), string.Empty);
                Assert.That(
                    TeamForgeTransformSyncService.SelectedLockStatus,
                    Is.EqualTo("Lock owned. · 2 of 2 selected objects shared, 1 locked"));

                ((IList)Field<object>("UntrackedSelectionNotes")).Add(
                    new System.Collections.Generic.KeyValuePair<GameObject, string>(
                        null, "Unsaved: not in the clean Scene baseline"));
                Assert.That(
                    TeamForgeTransformSyncService.SelectedLockStatus,
                    Is.EqualTo(
                        "Lock owned. · 2 of 3 selected objects shared, 1 locked · " +
                        "Unsaved: not in the clean Scene baseline"));
                Assert.That(TeamForgeTransformSyncService.TrackedObjects, Is.EqualTo(new[] { primary, secondary }));
            }
            finally
            {
                ResetAll();
                UnityEngine.Object.DestroyImmediate(secondary);
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        [Test]
        public void SelectedObjectsShareOneTransformUpdateBudget()
        {
            var primary = new GameObject("Multi Selection Primary");
            var secondary = new GameObject("Multi Selection Secondary");
            try
            {
                ResetAll();
                var rate = Math.Max(1, TeamForgeConnectionService.ResolvedProfile.Connection.TransformUpdatesPerSecond);
                ConfigurePrimary(primary, string.Empty);
                Assert.That((double)Invoke("SharedTransformSendInterval"), Is.EqualTo(1.0 / rate).Within(1e-9));

                AddSecondary(secondary, SecondaryId, TeamForgeTransformState.Capture(secondary.transform), string.Empty);
                Assert.That((double)Invoke("SharedTransformSendInterval"), Is.EqualTo(2.0 / rate).Within(1e-9));

                // A batch costs one rate unit per eight items, so both objects
                // fit one unit and each updates as often as a lone object.
                SetBatching(true);
                Assert.That((double)Invoke("SharedTransformSendInterval"), Is.EqualTo(1.0 / rate).Within(1e-9));
            }
            finally
            {
                SetBatching(false);
                ResetAll();
                UnityEngine.Object.DestroyImmediate(secondary);
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        [Test]
        [Category("Trial")] public void SelectionAboveTheLimitIsRefusedAsAWholeButTwoObjectsAreNot()
        {
            var previousSelection = Selection.objects;
            var objects = new GameObject[TeamForgeTransformSyncService.MaximumTrackedSelection + 1];
            try
            {
                for (var index = 0; index < objects.Length; index += 1)
                {
                    objects[index] = new GameObject($"Multi Selection {index}");
                }

                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                {
                    Selection.objects = new UnityEngine.Object[] { objects[0], objects[1] };
                }
                Assert.That(
                    TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(objects[0]).Rejection,
                    Is.Not.EqualTo(TeamForgeTransformSelectionRejection.MultipleSelection));

                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                {
                    Selection.objects = objects;
                }
                Assert.That(
                    TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(objects[0]).Rejection,
                    Is.EqualTo(TeamForgeTransformSelectionRejection.MultipleSelection));
            }
            finally
            {
                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                {
                    Selection.objects = previousSelection;
                }
                foreach (var gameObject in objects)
                {
                    if (gameObject != null) UnityEngine.Object.DestroyImmediate(gameObject);
                }
            }
        }

        [Test]
        public void ResetClearsEverySelectedObject()
        {
            var primary = new GameObject("Multi Selection Primary");
            var secondary = new GameObject("Multi Selection Secondary");
            try
            {
                ResetAll();
                ConfigurePrimary(primary, string.Empty);
                AddSecondary(secondary, SecondaryId, TeamForgeTransformState.Capture(secondary.transform), string.Empty);
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(2));

                Invoke("ResetAllSelectionTracking");

                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(0));
                Assert.That(((IList)Field<object>("SecondaryTargets")).Count, Is.EqualTo(0));
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.Null);
            }
            finally
            {
                ResetAll();
                UnityEngine.Object.DestroyImmediate(secondary);
                UnityEngine.Object.DestroyImmediate(primary);
            }
        }

        private static void ConfigurePrimary(GameObject target, string pendingLockRequestId)
        {
            var state = TeamForgeTransformState.Capture(target.transform);
            Set("_selectedObject", target);
            Set("_selectedSceneId", SceneId);
            Set("_selectedObjectId", PrimaryId);
            Set("_lastConfirmedState", state.Clone());
            Set("_lastObservedState", state.Clone());
            Set("_pendingLockRequestId", pendingLockRequestId);
        }

        private static object AddSecondary(
            GameObject target,
            string objectId,
            TeamForgeTransformState confirmed,
            string pendingLockRequestId)
        {
            var targetType = ServiceType.GetNestedType("TrackedTransformTarget", BindingFlags.NonPublic) ??
                             throw new MissingMemberException(ServiceType.FullName, "TrackedTransformTarget");
            var tracked = Activator.CreateInstance(targetType, true);
            SetTarget(tracked, "Object", target);
            SetTarget(tracked, "SceneId", SceneId);
            SetTarget(tracked, "ObjectId", objectId);
            SetTarget(tracked, "LastConfirmed", confirmed.Clone());
            SetTarget(tracked, "LastObserved", confirmed.Clone());
            SetTarget(tracked, "PendingLockRequestId", pendingLockRequestId);
            ((IList)Field<object>("SecondaryTargets")).Add(tracked);
            return tracked;
        }

        private static TeamForgeLockRecord PeerLock(string objectId)
        {
            return new TeamForgeLockRecord
            {
                sceneId = SceneId,
                objectId = objectId,
                ownerUserId = "peer-b-user",
                ownerConnectionId = "peer-b-connection",
                ownerDisplayName = "Peer B",
                ownerColor = "#3366FF",
                expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
            };
        }

        private static void ResetAll()
        {
            Invoke("ResetAllSelectionTracking");
            ((IDictionary)Field<object>("SecondaryHierarchyRecoveries")).Clear();
            ((IDictionary)Field<object>("PendingOperationByRequestId")).Clear();
            var authorityType = ServiceType.Assembly.GetType("EunSung.TeamForge.TeamForgeAuthorityView", true);
            (authorityType.GetMethod("ResetSession", StaticNonPublic) ??
             throw new MissingMethodException(authorityType.FullName, "ResetSession")).Invoke(null, null);
        }

        private static T TargetValue<T>(object target, string name)
        {
            var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public) ??
                        throw new MissingFieldException(target.GetType().FullName, name);
            return (T)field.GetValue(target);
        }

        private static void SetTarget(object target, string name, object value)
        {
            var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public) ??
                        throw new MissingFieldException(target.GetType().FullName, name);
            field.SetValue(target, value);
        }

        private static T Field<T>(string name)
        {
            var field = ServiceType.GetField(name, StaticNonPublic) ??
                        throw new MissingFieldException(ServiceType.FullName, name);
            return (T)field.GetValue(null);
        }

        private static void Set(string name, object value)
        {
            var field = ServiceType.GetField(name, StaticNonPublic) ??
                        throw new MissingFieldException(ServiceType.FullName, name);
            field.SetValue(null, value);
        }

        [Test]
        public void WithBatchingObjectsSendOnlyOnTheSharedTick()
        {
            try
            {
                SetField("_nextTransformSendAt", 0d);
                Assert.That((bool)Invoke("TransformSendDue", 1d), Is.True);
                SetBatching(true);
                // The object's own schedule no longer opens the gate; only
                // the shared tick does, for every tracked object at once.
                SetField("_sharedTransformTickOpen", false);
                Assert.That((bool)Invoke("TransformSendDue", 1d), Is.False);
                SetField("_sharedTransformTickOpen", true);
                Assert.That((bool)Invoke("TransformSendDue", 1d), Is.True);
            }
            finally
            {
                SetField("_sharedTransformTickOpen", false);
                SetBatching(false);
            }
        }

        private static void SetBatching(bool batching)
        {
            foreach (var (name, value) in new (string, object)[]
                         { ("RealtimeBatchAvailable", batching), ("MaxLocksPerConnection", batching ? 64 : 0) })
            {
                var property = typeof(TeamForgeConnectionService).GetProperty(name,
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.That(property, Is.Not.Null, name);
                property.SetValue(null, value);
            }
        }

        private static void SetField(string name, object value)
        {
            var field = ServiceType.GetField(name, StaticNonPublic);
            Assert.That(field, Is.Not.Null, name);
            field.SetValue(null, value);
        }

        private static object Invoke(string name, params object[] arguments)
        {
            var method = ServiceType.GetMethod(name, StaticNonPublic) ??
                         throw new MissingMethodException(ServiceType.FullName, name);
            return method.Invoke(null, arguments);
        }
    }
}
