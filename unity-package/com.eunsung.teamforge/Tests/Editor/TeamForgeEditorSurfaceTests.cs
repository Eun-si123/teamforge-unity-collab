using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeEditorSurfaceTests
    {
        [Test]
        [Category("Trial")] public void EmbeddedPackageAssemblyAndMenuSurfaceMatchVersion050()
        {
            var editorAssembly = typeof(TeamForgeProjectContract).Assembly;
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(editorAssembly);
            var homeMethod = typeof(TeamForgeHomeWindow).GetMethod(
                nameof(TeamForgeHomeWindow.Open),
                BindingFlags.Public | BindingFlags.Static);
            var homeMenu = homeMethod?.GetCustomAttribute<MenuItem>();
            var advancedMethod = typeof(TeamForgeWindow).GetMethod(
                nameof(TeamForgeWindow.Open),
                BindingFlags.Public | BindingFlags.Static);
            var advancedMenu = advancedMethod?.GetCustomAttribute<MenuItem>();

            Assert.That(editorAssembly.GetName().Name, Is.EqualTo("EunSung.TeamForge.Editor"));
            Assert.That(packageInfo, Is.Not.Null);
            Assert.That(packageInfo.name, Is.EqualTo("com.eunsung.teamforge"));
            Assert.That(packageInfo.version, Is.EqualTo("0.5.1"));
            Assert.That(TeamForgeProjectContract.ProductVersion, Is.EqualTo(packageInfo.version));
            Assert.That(homeMenu, Is.Not.Null);
            Assert.That(homeMenu.menuItem, Is.EqualTo("Window/TeamForge/Collaboration"));
            Assert.That(advancedMenu, Is.Not.Null);
            Assert.That(advancedMenu.menuItem, Is.EqualTo("Window/TeamForge/Advanced"));
        }

        [Test]
        [Category("Trial")] public void RecoveryResubmitRequiresTheLastPaintedTargetAndBothReviewedValues()
        {
            var rows = new TeamForgeSessionRecoveryWindow.RenderedReviews();
            bool Matches(int index = 0, string key = "a", string path = "Assets/S.unity", bool review = true,
                string desired = "Tree", string shared = "Oak", long revision = 42,
                string epoch = "epoch", string operation = "request", string before = "Elm", long created = 12) =>
                rows.Matches(index, key, path, review, desired, shared, revision, (epoch, operation, null, before, created), null);

            rows.Begin(EventType.Layout, 0, default);
            Assert.That(Matches(), Is.False, "A layout pass did not show this proposal.");
            rows.Begin(EventType.Repaint, 0, default);
            Matches();
            rows.Begin(EventType.MouseUp, 8, default);
            Assert.That(Matches(), Is.True);
            Assert.That(Matches(index: 1), Is.False);
            Assert.That(Matches(key: "b"), Is.False);
            Assert.That(Matches(path: "Assets/Other.unity"), Is.False);
            Assert.That(Matches(review: false), Is.False);
            Assert.That(Matches(desired: "tree"), Is.False);
            Assert.That(Matches(shared: "oak"), Is.False);
            Assert.That(Matches(revision: 43), Is.False);
            Assert.That(Matches(epoch: "new"), Is.False);
            Assert.That(Matches(operation: "next"), Is.False);
            Assert.That(Matches(before: "Pine"), Is.False);
            Assert.That(Matches(created: 13), Is.False);

            rows.Begin(EventType.Repaint, 8, default);
            Matches(desired: "Pine", revision: 43);
            rows.Begin(EventType.MouseUp, 8, default);
            Assert.That(Matches(desired: "Pine", revision: 43), Is.False, "A repaint under the held button is not consent.");
            rows.Begin(EventType.Repaint, 0, default);
            Matches(desired: "Pine", revision: 43);
            rows.Begin(EventType.MouseUp, 8, default);
            Assert.That(Matches(desired: "Pine", revision: 43), Is.True);
            rows.Begin(EventType.Repaint, 0, (true, "first", "epoch"));
            Matches();
            rows.Begin(EventType.MouseUp, 8, (true, "second", "epoch"));
            Assert.That(Matches(), Is.False, "A new connection must repaint even if it rejoined the same Session.");
            rows.Begin(EventType.Repaint, 0, (true, "second", "epoch"));
            Matches();
            rows.Begin(EventType.MouseUp, 8, (true, "second", "next"));
            Assert.That(Matches(), Is.False, "A new live authority must repaint even if the archive is unchanged.");
            rows.Begin(EventType.Repaint, 0, default); // no shared target
            rows.Begin(EventType.MouseUp, 8, default);
            Assert.That(Matches(desired: "Pine", revision: 43), Is.False);
        }

        [Test]
        [Category("Trial")] public void OfflineRecoveryDiscardRequiresPaintedIntentAndUnchangedDialogSnapshot()
        {
            var rendered = new TeamForgeSessionRecoveryWindow.RenderedReviews();
            var name = new TeamForgeHierarchyRenameRecoveryRow { objectId = "a", desiredName = "Tree" }.Copy();
            bool Matches(string desired) => rendered.Matches(0, "a", "Assets/S.unity", true,
                desired, null, 0, ("epoch", null, null, name.beforeName, name.createdRevision), name);
            rendered.Begin(EventType.Repaint, 0, default);
            Matches("Tree");
            rendered.Begin(EventType.Repaint, 8, default);
            Matches("Pine");
            rendered.Begin(EventType.MouseUp, 8, default);
            Assert.That(Matches("Pine"), Is.False);
            Assert.That(Matches("Tree"), Is.True);

            var current = name.Copy();
            Assert.That(rendered.CanDiscard(0, current), Is.True);
            current.beforeName = "Elm";
            Assert.That(rendered.CanDiscard(0, current), Is.False);
            current = name.Copy();
            Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, name, new[] { current }), Is.True);
            current.desiredName = "Pine";
            Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, name, new[] { current }), Is.False);
            current = name.Copy();
            current.objectId = "b";
            Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, name, new[] { current }), Is.False);

            var pose = new TeamForgeTransformRecoveryRow { objectId = "a",
                desired = new TeamForgeTransformState { LocalPosition = Vector3.one } }.Copy();
            pose.before = new TeamForgeTransformState { HasRectLayout = true, SizeDelta = new Vector2(260, 80) };
            bool MatchesPose(TeamForgeTransformRecoveryRow value) => rendered.Matches(0, "a", "Assets/S.unity", true,
                TeamForgeSessionRecoveryWindow.Pose(value.desired), null, 0,
                ("epoch", null, value.parentObjectId, TeamForgeSessionRecoveryWindow.Pose(value.before), 0), value);
            rendered.Begin(EventType.Repaint, 0, default);
            MatchesPose(pose);
            rendered.Begin(EventType.MouseUp, 8, default);
            var latest = pose.Copy();
            latest.parentObjectId = "newParent";
            Assert.That(MatchesPose(latest), Is.False);
            Assert.That(rendered.CanDiscard(0, latest), Is.False);
            latest = pose.Copy();
            latest.before.LocalPosition.x = -900;
            Assert.That(MatchesPose(latest), Is.True, "A derived viewport position is not an authored change.");
            latest.before.SizeDelta.x = 260.00003f;
            Assert.That(MatchesPose(latest), Is.False);
            latest = pose.Copy();
            Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, pose, new[] { latest }), Is.True);
            latest.desired.LocalPosition.x = 1.0000001f;
            Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, pose, new[] { latest }), Is.False);
            Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, pose,
                System.Array.Empty<TeamForgeTransformRecoveryRow>()), Is.False);
        }

        [Test]
        [Category("Trial")] public void HierarchyDiscardRechecksPaintedIntentAndDialogSnapshotWithoutASharedTarget()
        {
            void Check<T>(T painted, T same, T replacement)
            {
                var rendered = new TeamForgeSessionRecoveryWindow.RenderedReviews();
                rendered.Begin(EventType.Layout, 0, default);
                rendered.RecordIntent(0, painted);
                Assert.That(rendered.CanDiscard(0, same), Is.False);
                rendered.Begin(EventType.Repaint, 0, default);
                rendered.RecordIntent(0, painted);
                rendered.Begin(EventType.Repaint, 8, default);
                rendered.RecordIntent(0, replacement);
                rendered.Begin(EventType.MouseUp, 8, default);
                Assert.That(rendered.CanDiscard(0, same), Is.True);
                Assert.That(rendered.CanDiscard(0, replacement), Is.False);
                Assert.That(rendered.CanDiscard(1, same), Is.False);
                Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, painted, new[] { same }), Is.True);
                Assert.That(TeamForgeSessionRecoveryWindow.StillPreserved(0, painted, new[] { replacement }), Is.False);
                rendered.Begin(EventType.MouseUp, 8, (true, "reconnected", "new epoch"));
                Assert.That(rendered.CanDiscard(0, same), Is.False);
            }

            var move = new TeamForgeHierarchyReparentRecoveryRow { objectId = "a", operationId = "first" }.Copy();
            var newerMove = move.Copy();
            newerMove.operationId = "second";
            Check(move, move.Copy(), newerMove);

            var order = new TeamForgeHierarchySiblingRecoveryRow { objectId = "a",
                desiredOrder = new[] { new TeamForgeSiblingRecoveryMember { objectId = "b", createdRevision = 1 } } }.Copy();
            var newerOrder = order.Copy();
            newerOrder.desiredOrder[0].createdRevision++;
            Check(order, order.Copy(), newerOrder);

            var deletion = new TeamForgePrimitiveDeleteRecoveryRow { objectId = "a",
                submissionState = TeamForgePrimitiveDeleteRecoveryRow.Unsubmitted }.Copy();
            var submitted = deletion.Copy();
            submitted.submissionState = TeamForgePrimitiveDeleteRecoveryRow.MayBeSubmitted;
            Check(deletion, deletion.Copy(), submitted);
        }

        [Test]
        [Category("Trial")] public void SiblingResubmitRequiresTheSamePaintedOrderOriginAndSharedRevisions()
        {
            var rendered = new TeamForgeSessionRecoveryWindow.RenderedReviews();
            var a = new TeamForgeSiblingRecoveryMember { objectId = "a", createdRevision = 1 };
            var b = new TeamForgeSiblingRecoveryMember { objectId = "b", createdRevision = 2 };
            var c = new TeamForgeSiblingRecoveryMember { objectId = "c", createdRevision = 3 };
            var order = new TeamForgeHierarchySiblingRecoveryRow { objectId = "a", operationId = "first",
                beforeOrder = new[] { a, b, c }, desiredOrder = new[] { b, c, a }, desiredIndex = 2 }.Copy();
            var next = order.Copy();
            next.desiredOrder = new[] { b, a, c };
            next.desiredIndex = 1;
            var replaced = order.Copy();
            replaced.operationId = "second";
            var live = (true, "first", "epoch");

            rendered.Begin(EventType.Repaint, 0, live);
            rendered.RecordIntent(0, order, (42, 7));
            rendered.Begin(EventType.Repaint, 8, live);
            rendered.RecordIntent(0, next, (43, 8));
            rendered.Begin(EventType.MouseUp, 8, live);
            Assert.That(rendered.CanResubmitOrder(0, order.Copy(), (42, 7)), Is.True);
            Assert.That(rendered.CanResubmitOrder(1, order, (42, 7)), Is.False);
            Assert.That(rendered.CanResubmitOrder(0, next, (43, 8)), Is.False);
            Assert.That(rendered.CanResubmitOrder(0, next, (42, 7)), Is.False);
            Assert.That(rendered.CanResubmitOrder(0, replaced, (42, 7)), Is.False);
            Assert.That(rendered.CanResubmitOrder(0, order, (43, 7)), Is.False);
            Assert.That(rendered.CanResubmitOrder(0, order, (42, 8)), Is.False);
            Assert.That(rendered.CanResubmitOrder(0, order, null), Is.False);

            rendered.Begin(EventType.Repaint, 0, live);
            rendered.RecordIntent(0, next);
            rendered.Begin(EventType.MouseUp, 8, live);
            Assert.That(rendered.CanDiscard(0, next), Is.True);
            Assert.That(rendered.CanResubmitOrder(0, next, (43, 8)), Is.False, "No shared group was available for review.");
            rendered.Begin(EventType.Repaint, 0, live);
            rendered.RecordIntent(0, next, (43, 8));
            rendered.Begin(EventType.MouseUp, 8, live);
            Assert.That(rendered.CanResubmitOrder(0, next, (43, 8)), Is.True, "A fresh review should work.");
            rendered.Begin(EventType.MouseUp, 8, (true, "second", "epoch"));
            Assert.That(rendered.CanResubmitOrder(0, next, (43, 8)), Is.False);
        }

        [Test]
        [Category("Trial")] public void RecoveryPoseComparisonDistinguishesTinyEditsButNotTheViewport()
        {
            var value = new TeamForgeTransformState { LocalPosition = Vector3.one };
            var prior = TeamForgeSessionRecoveryWindow.Pose(value);
            value.LocalPosition.x = 1.0000001f;
            Assert.That(TeamForgeSessionRecoveryWindow.Pose(value), Is.Not.EqualTo(prior));
            value.HasRectLayout = true;
            value.SizeDelta = new Vector2(260, 80);
            prior = TeamForgeSessionRecoveryWindow.Pose(value);
            value.LocalPosition.x = -900;
            Assert.That(TeamForgeSessionRecoveryWindow.Pose(value), Is.EqualTo(prior));
            value.SizeDelta.x = 260.00003f;
            Assert.That(TeamForgeSessionRecoveryWindow.Pose(value), Is.Not.EqualTo(prior));
        }

        [Test]
        [Category("Trial")] public void BootstrapAvailabilityAndStatusTextSeparateMissingBaselineFromOfflineSeed()
        {
            Assert.That((int)TeamForgeProjectBootstrapState.Ready, Is.EqualTo(6));
            Assert.That((int)TeamForgeProjectBootstrapState.InvitationMismatch, Is.EqualTo(9));
            Assert.That((int)TeamForgeProjectBootstrapState.BaselineAvailableNoSeed, Is.EqualTo(10));

            Assert.That(
                TeamForgeProjectBootstrapPolicy.ResolveAvailability(false, false),
                Is.EqualTo(TeamForgeProjectBootstrapState.BaselineUnavailable));
            Assert.That(
                TeamForgeProjectBootstrapPolicy.ResolveAvailability(true, false),
                Is.EqualTo(TeamForgeProjectBootstrapState.BaselineAvailableNoSeed));
            Assert.That(
                TeamForgeProjectBootstrapPolicy.ResolveAvailability(true, true),
                Is.EqualTo(TeamForgeProjectBootstrapState.Ready));

            Assert.That(
                TeamForgeQuickStartUtility.ProjectBootstrapSummary(
                    TeamForgeProjectBootstrapState.BaselineUnavailable, string.Empty),
                Is.EqualTo("No verified baseline has been published."));
            Assert.That(
                TeamForgeQuickStartUtility.ProjectBootstrapSummary(
                    TeamForgeProjectBootstrapState.BaselineAvailableNoSeed, string.Empty),
                Is.EqualTo("Local baseline metadata matches · no direct Seed is online for Project Transfer."));
        }

        [Test]
        [Category("Trial")] public void DescriptorCompatibilityAccepts050AndRejects040()
        {
            var compatible = new TeamForgeProjectDescriptor
            {
                schemaVersion = TeamForgeProjectContract.DescriptorSchemaVersion,
                projectUuid = TestProjectData.ProjectUuid,
                baselineRevision = 1,
                manifestHash = TestProjectData.ManifestHash,
                descriptorHash = TestProjectData.DescriptorHash,
                unityVersion = "6000.3.21f1",
                teamForgePackageVersion = "0.5.1",
                realtimeProtocolVersion = TeamForgeProtocol.Version,
                transferProtocolVersion = TeamForgeProjectContract.TransferProtocolVersion,
                manifestSchemaVersion = TeamForgeProjectContract.ManifestSchemaVersion,
            };

            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(compatible, out var compatibleError),
                Is.True,
                compatibleError);

            compatible.teamForgePackageVersion = "0.4.0";
            Assert.That(
                TeamForgeProjectValidation.TryValidateDescriptor(compatible, out var incompatibleError),
                Is.False);
            Assert.That(incompatibleError, Is.Not.Empty);
        }
    }
}
