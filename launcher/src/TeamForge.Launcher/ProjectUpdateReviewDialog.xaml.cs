using System.Windows;
using TeamForge.Launcher.Core;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher;

public partial class ProjectUpdateReviewDialog : Window
{
    public ProjectUpdateReviewDialog(ProjectUpdateReviewPresentation review)
    {
        InitializeComponent();
        LauncherTexts.Apply(this);
        RevisionText.Text = T($"Revision {review.CurrentRevision} → revision {review.ProposedRevision}", $"{review.CurrentRevision}번 버전 → {review.ProposedRevision}번 버전");
        ChangeCountText.Text = T($"{review.AddedCount:N0} added · {review.ModifiedCount:N0} modified · {review.RemovedCount:N0} removed",
            $"추가 {review.AddedCount:N0} · 변경 {review.ModifiedCount:N0} · 삭제 {review.RemovedCount:N0}");
        PreviewCountText.Text = T($"Showing {review.Changes.Count:N0} of {review.TotalChanges:N0} changed paths.",
            $"바뀐 파일 {review.TotalChanges:N0}개 중 {review.Changes.Count:N0}개만 보여 줍니다.");
        PreviewCountText.Visibility = review.TotalChanges > review.Changes.Count ? Visibility.Visible : Visibility.Collapsed;
        if (review.AssetMoves is { } moves)
        {
            AssetMovesText.Visibility = Visibility.Visible;
            AssetMovesText.Text = T($"Showing {moves.Shown} of {moves.Count:N0} possible moves. Each asset and its .meta match the signed files at the new path.",
                $"옮긴 것으로 보이는 파일 {moves.Count:N0}개 중 {moves.Shown}개를 보여 줍니다. 파일과 .meta의 내용이 새 위치의 것과 똑같습니다.");
            if (moves.LocalDifferences > 0)
                AssetMovesText.Text += T($" Local edits affect {moves.LocalDifferences:N0} of {moves.Count:N0} moves. Check both paths before bringing edits over from revision {review.CurrentRevision}.",
                    $" 그중 {moves.LocalDifferences:N0}개는 이 PC에서도 바꿨습니다. {review.CurrentRevision}번 버전에서 바꾼 것을 옮기기 전에 두 위치를 모두 확인하세요.");
        }
        ChangeRows.ItemsSource = review.Changes;
        SavedWorkText.Text = review.SavedWork is { } saved
            ? T($"Saved file comparison: {saved.LocalOnly:N0} changed only on this PC · {saved.SameAsHost:N0} match the new revision · {saved.DifferentOnBoth:N0} changed differently on both. This is a snapshot of included file bytes, not a Unity merge or conflict guarantee.",
                $"이 PC에 저장한 변경: 이 PC에서만 바뀐 파일 {saved.LocalOnly:N0}개 · 새 버전과 같은 파일 {saved.SameAsHost:N0}개 · 양쪽에서 다르게 바뀐 파일 {saved.DifferentOnBoth:N0}개. 지금 파일을 비교한 결과일 뿐이고, 합쳐 주거나 충돌이 없다고 보장하는 것은 아닙니다.")
            : Of("Saved local changes could not be compared. They may still exist in the current folder.");
        ReceiveRevisionButton.Content = T($"Receive revision {review.ProposedRevision}", $"{review.ProposedRevision}번 버전 받기");
    }

    private void KeepCurrent_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ReceiveRevision_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
