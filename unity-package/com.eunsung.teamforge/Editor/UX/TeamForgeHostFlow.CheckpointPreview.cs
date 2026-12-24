using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace EunSung.TeamForge
{
    internal enum TeamForgeCheckpointPreviewState
    {
        Idle, Scanning, Cancelling, Ready, Cancelled, Unavailable, Failed, TimedOut, SourceChanged, BaselineChanged, FileListTooLarge,
        MissingPackageManifest, MissingPackageLock, InvalidPackageManifest, InvalidPackageLock, PackageManifestBom, PackageLockBom, CaseCollision, InvalidLocalPackage,
    }

    public static partial class TeamForgeHostFlow
    {
        private const int CheckpointReplyBytes = 65_536;
        private const int CheckpointPreviewPathCount = 20;
        private const long MaximumSafePeerInteger = 9_007_199_254_740_991L;

        private sealed class CheckpointContext
        {
            internal string LaunchPath;
            internal BaselinePart Baseline;
            internal TeamForgeRuntimeResolution Runtime;
        }

        [Serializable]
        internal sealed class CheckpointAssetMove
        {
            public string from;
            public string to;
        }

        [Serializable]
        internal sealed class CheckpointAssetReview
        {
            public int metaFiles;
            public int codeFiles;
            public int packageFiles;
            public int settingsFiles;
            public int moveCount;
            public CheckpointAssetMove[] moves;
        }

        internal static CheckpointAssetReview CheckpointAssetReviewResult { get; private set; }

        private static CheckpointContext _checkpointContext;
        private static CancellationTokenSource _checkpointPreviewCancellation;
        internal static TeamForgeCheckpointPreviewState CheckpointPreviewState { get; private set; }
        internal static Review CheckpointPreviewResult { get; private set; }
        internal static bool HasCheckpointPreviewContext => State == TeamForgeHostFlowState.Ready && _checkpointContext != null;
        internal static bool CanBeginCheckpointPreview => HasCheckpointPreviewContext && _checkpointPreviewCancellation == null;

        private static void PinCheckpointPreview(string launchPath, BaselinePart baseline, string projectUuid)
        {
            if (_bridgeRuntime == null || baseline == null || baseline.projectUuid != projectUuid ||
                baseline.revision < 1 || baseline.revision > MaximumSafePeerInteger ||
                !TeamForgeProjectValidation.TryValidateCanonicalProjectUuid(projectUuid, out _) ||
                !TeamForgeProjectValidation.TryValidateSha256(baseline.manifestHash, "Manifest hash", out _) ||
                !TeamForgeProjectValidation.TryValidateSha256(baseline.descriptorHash, "Descriptor hash", out _) ||
                !TeamForgeProjectValidation.TryValidateSha256(baseline.launchSettingsDigest, "Launch settings digest", out _)) return;

            _checkpointContext = new CheckpointContext { LaunchPath = launchPath, Baseline = baseline, Runtime = _bridgeRuntime };
        }

        private static void ClearCheckpointPreview()
        {
            _checkpointContext = null;
            CheckpointPreviewResult = null;
            CheckpointAssetReviewResult = null;
            CheckpointPreviewState = TeamForgeCheckpointPreviewState.Idle;
            _checkpointPreviewCancellation?.Cancel();
        }

        internal static void CancelCheckpointPreview()
        {
            if (CheckpointPreviewState != TeamForgeCheckpointPreviewState.Scanning) return;
            CheckpointPreviewState = TeamForgeCheckpointPreviewState.Cancelling;
            _checkpointPreviewCancellation?.Cancel();
            Changed?.Invoke();
        }

        internal static async void BeginCheckpointPreview()
        {
            if (!CanBeginCheckpointPreview) return;
            var context = _checkpointContext;
            using var cancellation = new CancellationTokenSource();
            _checkpointPreviewCancellation = cancellation;
            CheckpointPreviewResult = null;
            CheckpointAssetReviewResult = null;
            CheckpointPreviewState = TeamForgeCheckpointPreviewState.Scanning;
            try
            {
                Changed?.Invoke();
                var json = await Task.Run(() => RunCheckpointPreview(context, cancellation.Token));
                if (!IsCurrentCheckpoint(context)) return;
                cancellation.Token.ThrowIfCancellationRequested();
                if (json == null)
                {
                    CheckpointPreviewState = TeamForgeCheckpointPreviewState.Unavailable;
                    return;
                }

                CheckpointPreviewResult = DecodeCheckpointPreview(json, context.Baseline, out var previewState, out var assetReview);
                CheckpointAssetReviewResult = assetReview;
                CheckpointPreviewState = previewState;
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentCheckpoint(context)) CheckpointPreviewState = cancellation.IsCancellationRequested
                    ? TeamForgeCheckpointPreviewState.Cancelled : TeamForgeCheckpointPreviewState.TimedOut;
            }
            catch (TeamForgeRuntimeException)
            {
                if (IsCurrentCheckpoint(context)) CheckpointPreviewState = TeamForgeCheckpointPreviewState.Unavailable;
            }
            catch (Exception)
            {
                if (IsCurrentCheckpoint(context)) CheckpointPreviewState = TeamForgeCheckpointPreviewState.Failed;
            }
            finally
            {
                _checkpointPreviewCancellation = null;
                if (!_editorShuttingDown) Changed?.Invoke();
            }
        }

        private static bool IsCurrentCheckpoint(CheckpointContext context) =>
            !_editorShuttingDown && HasCheckpointPreviewContext && ReferenceEquals(context, _checkpointContext);

        private static async Task<string> RunCheckpointPreview(CheckpointContext context, CancellationToken cancellation)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            lifetime.CancelAfter(TimeSpan.FromMinutes(2));
            var token = lifetime.Token;
            token.ThrowIfCancellationRequested();
            var cli = TeamForgeRuntimeDiscovery.ResolveHostCheckpointPreview(context.Runtime, token);
            if (cli == null) return null;
            token.ThrowIfCancellationRequested();

            // Both arguments are absolute trusted file paths, never shell text.
            // Quotes and controls are excluded before using the Host's quoting helper.
            foreach (var path in new[] { cli, context.LaunchPath })
                foreach (var character in path)
                    if (character == '"' || char.IsControl(character)) throw new InvalidDataException();
            var baseline = context.Baseline;
            var start = new ProcessStartInfo
            {
                FileName = context.Runtime.NodeExecutable,
                WorkingDirectory = context.Runtime.WorkspaceRoot,
                Arguments = Quote(cli) + " --launch-settings " + Quote(context.LaunchPath) +
                    " --project-uuid " + baseline.projectUuid +
                    " --baseline-revision " + baseline.revision.ToString(CultureInfo.InvariantCulture) +
                    " --manifest-hash " + baseline.manifestHash + " --descriptor-hash " + baseline.descriptorHash +
                    " --launch-digest " + baseline.launchSettingsDigest,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // This separate read-only worker needs no inherited credentials or Node preloads.
            start.EnvironmentVariables.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR" })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(value)) start.EnvironmentVariables[name] = value;
            }

            using var worker = new Process { StartInfo = start };
            if (!worker.Start()) throw new InvalidOperationException();
            using var stop = token.Register(() => TerminateCheckpointWorker(worker));
            try
            {
                var stdout = ReadCheckpointReply(worker, token);
                var drain = worker.StandardError.BaseStream.CopyToAsync(Stream.Null, 4096, token);
                await Task.WhenAll(stdout, drain).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!worker.WaitForExit(2000) || worker.ExitCode != 0) throw new IOException();
                return await stdout.ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            finally
            {
                TerminateCheckpointWorker(worker);
            }
        }

        private static async Task<string> ReadCheckpointReply(Process worker, CancellationToken token)
        {
            var output = worker.StandardOutput.BaseStream;
            var frame = new byte[CheckpointReplyBytes + 1];
            var length = 0;
            while (length < frame.Length)
            {
                var read = await output.ReadAsync(frame, length, frame.Length - length, token).ConfigureAwait(false);
                if (read == 0) return new UTF8Encoding(false, true).GetString(frame, 0, length);
                length += read;
            }
            TerminateCheckpointWorker(worker);
            throw new InvalidDataException();
        }

        private static void TerminateCheckpointWorker(Process worker)
        {
            try { if (!worker.HasExited) worker.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        internal static Review DecodeCheckpointPreview(string json, BaselinePart expected) =>
            DecodeCheckpointPreview(json, expected, out _);

        internal static Review DecodeCheckpointPreview(string json, BaselinePart expected,
            out TeamForgeCheckpointPreviewState previewState) =>
            DecodeCheckpointPreview(json, expected, out previewState, out _);

        internal static Review DecodeCheckpointPreview(string json, BaselinePart expected,
            out TeamForgeCheckpointPreviewState previewState, out CheckpointAssetReview assetReview)
        {
            assetReview = null;
            previewState = TeamForgeCheckpointPreviewState.Failed;
            if (expected == null || string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > CheckpointReplyBytes) return null;
            // Unity may allocate nested DTOs for absent fields. Determine which
            // objects are actually on the wire before decoding any DTO.
            if (!TeamForgeColliderPropertyWire.TryReadBoundedTopLevelObject(json, CheckpointReplyBytes, out var fields) ||
                !TeamForgeColliderPropertyWire.TryReadStringField(fields, "state", out var state)) return null;

            // Only allow-listed runtime codes select local guidance.
            // Never display its message or trust a mixed success/failure reply.
            if (state == "needs_action" && !fields.ContainsKey("baseline") && !fields.ContainsKey("review") &&
                !fields.ContainsKey("assetReview") && !fields.ContainsKey("reviewedManifestHash"))
            {
                if (!fields.TryGetValue("failure", out var failureJson) ||
                    !TeamForgeColliderPropertyWire.TryReadBoundedTopLevelObject(failureJson, CheckpointReplyBytes, out var failure) ||
                    !TeamForgeColliderPropertyWire.TryReadStringField(failure, "rawCode", out var code)) return null;
                var hasBom = TeamForgeColliderPropertyWire.TryReadStringField(failure, "reason", out var reason) && reason == "utf8_bom";
                previewState = code switch
                {
                    "case_collision" => TeamForgeCheckpointPreviewState.CaseCollision,
                    "metadata_too_large" => TeamForgeCheckpointPreviewState.FileListTooLarge,
                    "source_changed" => TeamForgeCheckpointPreviewState.SourceChanged,
                    "host_preview_baseline_changed" => TeamForgeCheckpointPreviewState.BaselineChanged,
                    "required_packages_manifest_missing" => TeamForgeCheckpointPreviewState.MissingPackageManifest,
                    "required_packages_lock_missing" => TeamForgeCheckpointPreviewState.MissingPackageLock,
                    "invalid_packages_manifest" => hasBom ? TeamForgeCheckpointPreviewState.PackageManifestBom : TeamForgeCheckpointPreviewState.InvalidPackageManifest,
                    "invalid_packages_lock" => hasBom ? TeamForgeCheckpointPreviewState.PackageLockBom : TeamForgeCheckpointPreviewState.InvalidPackageLock,
                    "invalid_embedded_package" => TeamForgeCheckpointPreviewState.InvalidLocalPackage,
                    _ => TeamForgeCheckpointPreviewState.Failed,
                };
                return null;
            }
            if (state != "preview_ready" || fields.ContainsKey("failure") ||
                !fields.TryGetValue("baseline", out var baselineJson) ||
                !TeamForgeColliderPropertyWire.TryReadBoundedTopLevelObject(baselineJson, CheckpointReplyBytes, out _) ||
                !fields.TryGetValue("review", out var reviewJson) ||
                !TeamForgeColliderPropertyWire.TryReadBoundedTopLevelObject(reviewJson, CheckpointReplyBytes, out _)) return null;
            BaselinePart baseline;
            Review review;
            try
            {
                baseline = JsonUtility.FromJson<BaselinePart>(baselineJson);
                review = JsonUtility.FromJson<Review>(reviewJson);
            }
            catch (ArgumentException) { return null; }
            if (baseline == null || review == null ||
                baseline.revision != expected.revision || baseline.projectUuid != expected.projectUuid ||
                baseline.manifestHash != expected.manifestHash || baseline.descriptorHash != expected.descriptorHash ||
                review.firstPublish || review.added < 0 || review.changed < 0 || review.deleted < 0 || review.unchanged < 0 ||
                review.totalBytes < 0 || review.totalChunks < 0 ||
                review.totalFiles != (long)review.added + review.changed + review.unchanged ||
                review.reuseExistingBaseline != (review.added == 0 && review.changed == 0 && review.deleted == 0) ||
                !ValidCheckpointPaths(review.addedPreview, review.added, review.previewTruncated) ||
                !ValidCheckpointPaths(review.changedPreview, review.changed, review.previewTruncated) ||
                !ValidCheckpointPaths(review.deletedPreview, review.deleted, review.previewTruncated)) return null;
            // Legacy preview replies remain useful for read-only review.
            // Only the canonical hash of a changed successor can identify an
            // exact later local preparation. The pin does not grant approval.
            if (fields.ContainsKey("reviewedManifestHash"))
            {
                if (review.reuseExistingBaseline || baseline.revision >= MaximumSafePeerInteger ||
                    !TeamForgeColliderPropertyWire.TryReadStringField(fields, "reviewedManifestHash", out var reviewedHash) ||
                    !TeamForgeProjectValidation.TryValidateSha256(reviewedHash, "Reviewed Manifest hash", out _) ||
                    reviewedHash == baseline.manifestHash) return null;
                review.ReviewedManifestHash = reviewedHash;
            }
            // Older bundled runtimes have no asset summary. Preserve the
            // existing preview without presenting unknown counts as zero.
            if (fields.TryGetValue("assetReview", out var assetJson) &&
                !TryDecodeAssetReview(assetJson, review, out assetReview)) return null;
            previewState = TeamForgeCheckpointPreviewState.Ready;
            return review;
        }

        private static bool TryDecodeAssetReview(string json, Review review, out CheckpointAssetReview result)
        {
            result = null;
            if (!TeamForgeColliderPropertyWire.TryReadBoundedTopLevelObject(json, CheckpointReplyBytes, out var fields) ||
                fields.Count != 6 || !fields.TryGetValue("moves", out var movesJson) ||
                !movesJson.TrimStart().StartsWith("[", StringComparison.Ordinal)) return false;
            var total = (long)review.added + review.changed + review.deleted;
            foreach (var name in new[] { "metaFiles", "codeFiles", "packageFiles", "settingsFiles", "moveCount" })
                if (!fields.TryGetValue(name, out var raw) ||
                    !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                    count < 0 || count > total) return false;
            CheckpointAssetReview decoded;
            try { decoded = JsonUtility.FromJson<CheckpointAssetReview>(json); }
            catch (ArgumentException) { return false; }
            if (decoded == null || decoded.moves == null || decoded.moves.Length > Math.Min(8, decoded.moveCount) ||
                2L * decoded.moveCount > Math.Min(review.added, review.deleted) ||
                2L * decoded.moveCount > decoded.metaFiles) return false;
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var move in decoded.moves)
                if (move == null || move.from == move.to || !ValidMovePath(move.from) || !ValidMovePath(move.to) ||
                    !paths.Add(move.from) || !paths.Add(move.to)) return false;
            result = decoded;
            return true;
        }

        private static bool ValidMovePath(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                path.EndsWith(".meta", StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(path) > 256) return false;
            try
            {
                if (!TeamForgeProjectValidation.TryValidateRelativeProjectPath(path, false, out _)) return false;
                for (var index = 0; index < path.Length; index++)
                {
                    var category = CharUnicodeInfo.GetUnicodeCategory(path, index);
                    if (category == UnicodeCategory.Control || category == UnicodeCategory.Format ||
                        category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator ||
                        category == UnicodeCategory.Surrogate) return false;
                    if (char.IsSurrogatePair(path, index)) index++;
                }
                return true;
            }
            catch (ArgumentException) { return false; }
        }

        private static bool ValidCheckpointPaths(string[] paths, int total, bool truncated)
        {
            if (paths == null || paths.Length > Math.Min(total, CheckpointPreviewPathCount) ||
                (!truncated && paths.Length != total)) return false;
            foreach (var path in paths)
                if (!TeamForgeProjectValidation.TryValidateRelativeProjectPath(path, false, out _)) return false;
            return true;
        }
    }
}
