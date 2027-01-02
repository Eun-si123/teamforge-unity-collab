using System;
using System.IO;
using UnityEditor;

namespace EunSung.TeamForge
{
    // What the Host is asked before it publishes, in both languages.
    public static partial class TeamForgeHostFlow
    {
        private static string T(string english, string korean) => TeamForgeEditorLanguage.T(english, korean);

        internal static string ContinueSessionText(Review review, bool knowsLastSession) => TeamForgeEditorLanguage.UseKorean()
            ? KoreanContinueSessionText(review, knowsLastSession) :
            (review.reuseExistingBaseline ? "The saved files are the ones that the last Session started from.\n\n"
                : $"Since the last Session started, {review.added} files were added, {review.changed} changed and {review.deleted} deleted.\n\n") +
            "Continue Session: it goes on where it ended. Edits that were shared but not saved in their Scenes come back, " +
            "and teammates who are still in it rejoin by themselves. " +
            (review.reuseExistingBaseline ? "\n\n"
                : knowsLastSession ? "What you saved without a connection is shared with them, unless it is a kind of file that is only shared with a new Session.\n\n"
                : "Unity was not closed normally after the last Session, or you joined another one since. So files that you changed after it are not sent. " +
                  "If there are any, start a new Session.\n\n") +
            "Start New Session: it starts from the saved files alone. Those edits stay in the last Session on this PC, " +
            "and everyone needs a new invitation." + OmittedText(review) + LfsUnverifiedText(review) + LfsMissingText(review) + (review.requiresCompactGuest ? "\n\n" + CompactGuestNotice : string.Empty);

        internal static string KoreanContinueSessionText(Review review, bool knowsLastSession) =>
            (review.reuseExistingBaseline ? "저장된 파일은 지난 세션을 시작할 때와 같습니다.\n\n"
                : $"지난 세션을 시작한 뒤로 파일 {review.added}개가 생기고 {review.changed}개가 바뀌고 {review.deleted}개가 지워졌습니다.\n\n") +
            "이어서 하기: 끝난 곳에서 계속합니다. 공유했지만 Scene에 저장하지 않은 작업도 돌아오고, 아직 세션에 있는 팀원은 저절로 다시 들어옵니다. " +
            (review.reuseExistingBaseline ? "\n\n"
                : knowsLastSession ? "연결 없이 저장한 것도 팀원에게 갑니다. 새 세션으로만 보낼 수 있는 종류의 파일은 빠집니다.\n\n"
                : "지난 세션 뒤에 Unity가 비정상으로 꺼졌거나 다른 세션에 참가한 적이 있어서, 그 뒤에 바꾼 파일은 보내지 못합니다. 그런 파일이 있으면 새 세션을 시작하세요.\n\n") +
            "새 세션 시작: 저장된 파일만 가지고 시작합니다. 저장하지 않은 작업은 이 PC의 지난 세션에 남고, 모두 새 초대가 필요합니다." +
            OmittedText(review) + LfsUnverifiedText(review) + LfsMissingText(review) + (review.requiresCompactGuest ? "\n\n" + CompactGuestNotice : string.Empty);

        private static string OmittedText(Review review) => review.omitted <= 0 ? string.Empty
            : T($"\n\nNot sent, because of their names ({review.omitted}). Private keys, access codes and build output are left out this way. " +
                "If your Scenes or scripts need one of these, cancel and rename it, or it does not compile or shows as missing for Guests:\n  ",
                $"\n\n이름 때문에 보내지 않는 파일이 {review.omitted}개 있습니다. 개인 키, 액세스 코드, 빌드 결과를 이렇게 걸러 냅니다. " +
                "Scene이나 스크립트에 필요한 파일이면 취소하고 이름을 바꾸세요. 그러지 않으면 팀원 쪽에서 컴파일이 안 되거나 빠진 것으로 보입니다.\n  ") +
              string.Join("\n  ", review.omittedPreview ?? Array.Empty<string>());

        private static string LfsMissingText(Review review) => review.lfsMissing <= 0 ? string.Empty
            : T($"\n\nGit LFS: actual content is missing for {review.lfsMissing} file(s). Download these with your existing Git LFS client before sharing a new Baseline.\n  ",
                $"\n\nGit LFS: 실제 파일이 없는 항목이 {review.lfsMissing}개입니다. 새 버전을 공유하기 전에 사용 중인 Git LFS에서 받으세요.\n  ") +
              LfsPreviewList(review.lfsMissing, review.lfsMissingPreview);

        private static string LfsUnverifiedText(Review review) => review.lfsUnverified <= 0 ? string.Empty
            : T($"\n\nGit LFS: {review.lfsUnverified} file(s) contain only pointer text. TeamForge could not check their Git attributes. " +
                "If these should be actual assets, cancel, download them in your Git LFS client, and review again. If the pointer text is intentional, you can continue.\n  ",
                $"\n\nGit LFS: 포인터 내용만 있는 파일이 {review.lfsUnverified}개 있고 Git 속성을 확인하지 못했습니다. " +
                "실제 에셋이어야 한다면 취소하고 Git LFS로 파일을 받아 다시 확인하세요. 의도적으로 포인터 문서를 넣었다면 계속할 수 있습니다.\n  ") +
              LfsPreviewList(review.lfsUnverified, review.lfsUnverifiedPreview);

        private static string LfsPreviewList(int count, string[] preview)
        {
            var paths = preview ?? Array.Empty<string>();
            return string.Join("\n  ", paths) + (paths.Length < count
                ? T($"\n  Showing {paths.Length} of {count} files.", $"\n  {count}개 중 {paths.Length}개를 표시합니다.") : string.Empty);
        }

        // TeamForge does not run in Safe Mode, which is what Unity offers whoever opens such a Project
        // for the first time, so a Guest would wait there without a word of ours.
        private static bool ConfirmsCompileErrors() => TeamForgeEditorLanguage.UseKorean()
            ? EditorUtility.DisplayDialog("스크립트에 컴파일 오류가 있습니다",
                "이대로 공유하면 팀원의 Unity가 Project를 처음 열 때 Safe Mode로 들어가고, 거기서는 TeamForge가 실행되지 않아 참가할 수 없습니다. " +
                "Console의 오류를 먼저 고치는 것이 좋습니다.", "그래도 시작", "취소")
            : EditorUtility.DisplayDialog("Your scripts have compile errors",
                "A teammate's Unity offers Safe Mode when it opens such a Project for the first time. TeamForge does not run there, so they cannot join. " +
                "Fix the errors in the Console first.", "Start Anyway", "Cancel");

        // Guests could not get these files, and the Project would not be shared because of them.
        private static bool FixesFileNamesInteractive(out string error)
        {
            error = string.Empty;
            var names = TeamForgeFileNames.Find();
            if (names.Count == 0) return true;
            var some = string.Join("\n", names.GetRange(0, Math.Min(5, names.Count)));
            if (!EditorUtility.DisplayDialog(T("File names made on a Mac", "Mac에서 만든 파일 이름이 있습니다"),
                T($"{names.Count} file(s) or folder(s) have names that are written another way on a Mac, and could not be shared:\n\n{some}\n\n" +
                    "TeamForge can write them the usual way. They look the same afterwards, and nothing that uses them is lost.",
                    $"파일이나 폴더 {names.Count}개의 이름이 Mac 방식으로 저장되어 있어서 이대로는 공유할 수 없습니다.\n\n{some}\n\n" +
                    "TeamForge가 보통 방식으로 고칠 수 있습니다. 보이는 이름은 그대로이고, 이 파일을 쓰는 곳도 끊어지지 않습니다."),
                T("Fix Names", "이름 고치기"), T("Cancel", "취소")))
            {
                error = T("Fix the file names made on a Mac, then start again.", "Mac에서 만든 파일 이름을 고친 뒤 다시 시작하세요.");
                return false;
            }
            var (_, failed) = TeamForgeFileNames.Fix();
            foreach (var pair in failed)
            {
                error = T($"'{pair.Key}' could not get another name: {pair.Value} Rename it in the Project window, then start again.",
                    $"'{pair.Key}'의 이름을 고치지 못했습니다. Project 창에서 이름을 바꾸고 다시 시작하세요. ({pair.Value})");
                return false;
            }
            return true;
        }

        internal static string PublishReviewText(Review review)
        {
            if (TeamForgeEditorLanguage.UseKorean()) return KoreanPublishReviewText(review);
            var guestNotice = review.requiresCompactGuest ? "\n\n" + CompactGuestNotice : string.Empty;
            if (review.reuseExistingBaseline)
            {
                return "Existing Approved Baseline\n\nNo saved source content changes were detected. " +
                       "TeamForge will verify the local approved metadata, start its existing Seed through the " +
                       "owned lifecycle manager, and rebuild an empty Coordinator registry only through the " +
                       "signed Project Peer announcement path. No new revision will be published." + guestNotice + LfsUnverifiedText(review) + LfsMissingText(review);
            }
            var mode = review.firstPublish ? "First Baseline" : "Next Baseline";
            var text = mode;
            if (!review.firstPublish)
                text += "\n\nThe new Session starts from saved Host files. Confirmed collaboration edits that " +
                        "were not saved in their Scenes will not appear in the new Session. TeamForge archives " +
                        "any previous Session kept by this Host, but does not restore its edits into the new Session. " +
                        "If any of those edits are unsaved, cancel and save the affected Scenes before continuing. " +
                        "If this Unity was closed without saving them, a teammate who still has the Project open has them: they can save their Scenes and send you those files first.";
            text += $"\n\nAdded: {review.added}\nChanged: {review.changed}\nDeleted: {review.deleted}" +
                    $"\nUnchanged: {review.unchanged}\nFiles: {review.totalFiles}\nSize: {FormatBytes(review.totalBytes)}";
            text += guestNotice;
            text += OmittedText(review) + LfsUnverifiedText(review) + LfsMissingText(review);
            var preview = Preview("Added", review.addedPreview) + Preview("Changed", review.changedPreview) +
                          Preview("Deleted", review.deletedPreview);
            if (!string.IsNullOrEmpty(preview)) text += "\n\nAdvanced preview:" + preview;
            if (review.previewTruncated) text += "\n…preview truncated; the confirmation remains bound to the full review.";
            return text + "\n\nPublish & Start is an explicit approval of this exact saved-source fingerprint.";
        }

        internal static string KoreanPublishReviewText(Review review)
        {
            var guestNotice = review.requiresCompactGuest ? "\n\n" + CompactGuestNotice : string.Empty;
            if (review.reuseExistingBaseline)
                return "저장된 파일이 지난번에 보낸 것과 같습니다. 새로 보내는 파일 없이 그대로 시작합니다." + guestNotice + LfsUnverifiedText(review) + LfsMissingText(review);
            var text = review.firstPublish ? "이 Project를 처음으로 공유합니다."
                : "저장된 파일로 새 세션을 시작합니다. 지난 세션에서 공유했지만 Scene에 저장하지 않은 작업은 새 세션에 나오지 않습니다. " +
                  "지난 세션은 지우지 않고 따로 보관합니다. 저장하지 않은 작업이 있으면 취소하고 그 Scene부터 저장하세요. " +
                  "저장하지 못한 채 Unity가 꺼졌다면, 아직 Project를 열어 둔 팀원에게 그 작업이 있습니다. 팀원이 Scene을 저장해서 파일을 먼저 보내 줄 수 있습니다.";
            text += $"\n\n추가: {review.added}\n변경: {review.changed}\n삭제: {review.deleted}" +
                    $"\n그대로: {review.unchanged}\n파일: {review.totalFiles}\n크기: {FormatBytes(review.totalBytes)}" + guestNotice + OmittedText(review) + LfsUnverifiedText(review) + LfsMissingText(review);
            var preview = Preview("추가", review.addedPreview) + Preview("변경", review.changedPreview) + Preview("삭제", review.deletedPreview);
            if (!string.IsNullOrEmpty(preview)) text += "\n\n파일 목록:" + preview;
            if (review.previewTruncated) text += "\n…목록은 일부만 보이고, 실제로는 전부 보냅니다.";
            return text + "\n\n'공유하고 시작'을 누르면 지금 저장된 이 파일들을 보냅니다.";
        }

        internal const string CompactGuestNotice = "Older Guests may report that this revision’s file list is too large. Use a Guest version that supports compact file lists; no project files need to be removed.";

        private static string Preview(string label, string[] values)
        {
            if (values == null || values.Length == 0) return string.Empty;
            return "\n" + label + ":\n  " + string.Join("\n  ", values);
        }

        private static string FormatBytes(long value)
        {
            if (value < 1024) return value + " B";
            if (value < 1024 * 1024) return (value / 1024d).ToString("0.0") + " KiB";
            return (value / (1024d * 1024d)).ToString("0.0") + " MiB";
        }
    }
}
