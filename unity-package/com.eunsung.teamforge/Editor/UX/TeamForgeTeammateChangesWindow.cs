using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Change = EunSung.TeamForge.TeamForgeTeammateChanges.Change;
using Result = EunSung.TeamForge.TeamForgeHierarchySyncService.TakeBackResult;

namespace EunSung.TeamForge
{
    // Who changed what in the open Scenes and in shared assets, newest first, each with a button that
    // shows the object and one that takes the change back (#1143, #650).
    internal sealed class TeamForgeTeammateChangesWindow : EditorWindow
    {
        private const double SecondsBetweenLooks = 0.5;
        private const double SecondsBetweenTimes = 30.0;

        private readonly List<List<Change>> _shown = new List<List<Change>>();
        private ListView _list;
        private Label _status;
        private int _version = -1;
        private double _nextLook;
        private double _nextTimes;

        [MenuItem("Window/TeamForge/Teammates' Changes", priority = 101)]
        internal static void Open()
        {
            var window = GetWindow<TeamForgeTeammateChangesWindow>();
            window.minSize = new Vector2(360, 200);
            window.Show();
        }

        private static string T(string english, string korean) => TeamForgeEditorLanguage.T(english, korean);

        private void OnEnable() => EditorApplication.update += Refresh;

        private void OnDisable() => EditorApplication.update -= Refresh;

        private void CreateGUI()
        {
            titleContent = new GUIContent(T("Teammates' Changes", "팀원이 바꾼 것"));
            _status = new Label { enableRichText = false, style = { whiteSpace = WhiteSpace.Normal, marginLeft = 6, marginRight = 6, marginTop = 6, marginBottom = 6 } };
            _list = new ListView
            {
                itemsSource = _shown, selectionType = SelectionType.None, virtualizationMethod = CollectionVirtualizationMethod.DynamicHeight,
                showAlternatingRowBackgrounds = AlternatingRowBackground.ContentOnly, makeItem = () => new Row(this), bindItem = (element, index) => ((Row)element).Show(_shown[index]),
            };
            _list.style.flexGrow = 1;
            rootVisualElement.Add(_status);
            rootVisualElement.Add(_list);
            _version = -1;
            Refresh();
        }

        private void Refresh()
        {
            var now = EditorApplication.timeSinceStartup;
            if (_list == null || (now < _nextLook && _version >= 0)) return;
            _nextLook = now + SecondsBetweenLooks;
            if (_version == TeamForgeTeammateChanges.Version && now < _nextTimes) return;
            _version = TeamForgeTeammateChanges.Version;
            _nextTimes = now + SecondsBetweenTimes;
            _shown.Clear();
            // What was done to several at once is one line, where the last of it is.
            var lines = new Dictionary<int, List<Change>>();
            for (var index = TeamForgeTeammateChanges.Changes.Count - 1; index >= 0; index--)
            {
                var change = TeamForgeTeammateChanges.Changes[index];
                if (!lines.TryGetValue(change.Together, out var line)) _shown.Add(lines[change.Together] = line = new List<Change>());
                line.Add(change);
            }
            foreach (var line in _shown) line.Reverse();
            _status.text = _shown.Count == 0
                ? T("Nothing yet. What teammates change in the Scenes that you have open, in Materials and in settings is listed here.", "아직 없어요. 열어 둔 Scene과 Material, 설정에서 팀원이 바꾼 것이 여기에 나와요.")
                : T("What teammates changed, until you close Unity. Taking one back is an edit of yours, so everyone gets it, and Ctrl+Z undoes it, except for files.",
                    "팀원이 바꾼 것이에요. Unity를 끄면 비워져요. 되돌리면 내가 고친 것처럼 모두에게 가고, 파일이 아니면 Ctrl+Z로 취소할 수 있어요.");
            _list.RefreshItems();
        }

        private void TakeBack(List<Change> changes)
        {
            var isKorean = TeamForgeEditorLanguage.UseKorean();
            if (changes.Exists(change => change.Kind == TeamForgeTeammateChanges.Kind.File) &&
                !EditorUtility.DisplayDialog(T("Take back a file", "파일 되돌리기"), TeamForgeTeammateChanges.Describe(changes, isKorean) + "\n\n" +
                    T("The whole file becomes what it was before that, for everyone. Ctrl+Z does not undo this.", "파일 전체가 그 전 내용으로 돌아가고, 모두에게 그렇게 가요. Ctrl+Z로는 취소할 수 없어요."),
                    T("Take back", "되돌리기"), T("Leave it", "그대로 두기"))) return;
            var result = TeamForgeHierarchySyncService.TakeBack(changes, isSure: false);
            if (result == Result.ChangedSince && EditorUtility.DisplayDialog(T("Changed again since", "그 뒤로 또 바뀌었어요"),
                    TeamForgeTeammateChanges.Describe(changes, isKorean) + "\n\n" +
                    T("It is not as your teammate left it any more. Take it back to what it was before that change?", "지금은 팀원이 바꾼 그대로가 아니에요. 그래도 팀원이 바꾸기 전으로 되돌릴까요?"),
                    T("Take back", "되돌리기"), T("Leave it", "그대로 두기")))
                result = TeamForgeHierarchySyncService.TakeBack(changes, isSure: true);
            if (Explain(result) is { } why) ShowNotification(new GUIContent(why));
            _version = -1;
        }

        private static string Explain(Result result)
        {
            switch (result)
            {
                case Result.NoScene: return T("Open the Scene that it was in first.", "그것이 있던 Scene을 먼저 열어 주세요.");
                case Result.NoObject: return T("It is not there any more.", "지금은 없어요.");
                case Result.InUse: return T("A teammate has it selected. Try again when they are done.", "팀원이 지금 고르고 있어요. 끝나면 다시 눌러 주세요.");
                case Result.Unsaved: return T("You have unsaved changes in that file. Save them first.", "그 파일에 저장하지 않은 변경이 있어요. 먼저 저장해 주세요.");
                case Result.NotNow: return T("Leave Play Mode or the animation preview first.", "Play Mode나 애니메이션 미리보기를 먼저 끝내 주세요.");
                case Result.Failed: return T("It could not be taken back here.", "여기서는 되돌릴 수 없어요.");
                default: return null;
            }
        }

        private sealed class Row : VisualElement
        {
            private readonly Label _what = new Label { enableRichText = false, style = { whiteSpace = WhiteSpace.Normal } };
            private readonly Label _who = new Label { enableRichText = false, style = { opacity = 0.7f, fontSize = 11 } };
            private readonly Button _look;
            private readonly Button _back;
            private List<Change> _changes;

            internal Row(TeamForgeTeammateChangesWindow window)
            {
                style.flexDirection = FlexDirection.Row;
                style.alignItems = Align.Center;
                style.paddingLeft = style.paddingRight = 6;
                style.paddingTop = style.paddingBottom = 3;
                var text = new VisualElement { style = { flexGrow = 1, flexShrink = 1 } };
                text.Add(_what);
                text.Add(_who);
                _look = new Button(() => TeamForgeHierarchySyncService.ShowChanged(_changes)) { style = { flexShrink = 0 } };
                _back = new Button(() => window.TakeBack(_changes)) { style = { flexShrink = 0 } };
                Add(text);
                Add(_look);
                Add(_back);
            }

            internal void Show(List<Change> changes)
            {
                _changes = changes;
                var change = changes[changes.Count - 1];
                var isDone = changes.TrueForAll(one => one.IsTakenBack);
                var canTakeBack = changes.Exists(TeamForgeTeammateChanges.CanTakeBack);
                var isKorean = TeamForgeEditorLanguage.UseKorean();
                _what.text = TeamForgeTeammateChanges.Describe(changes, isKorean);
                _who.text = $"{TeamForgeTeammateChanges.Who(change, isKorean)} · {TeamForgeTeammateChanges.Ago(change.At, TeamForgeTeammateChanges.Now, isKorean)}";
                _look.text = isKorean ? "보기" : "Show";
                _look.tooltip = isKorean ? "골라서 보여 줘요." : "Selects it.";
                _look.SetEnabled(TeamForgeHierarchySyncService.IsAnyHere(changes));
                _back.text = isDone ? (isKorean ? "되돌림" : "Taken back") : isKorean ? "되돌리기" : "Take back";
                _back.SetEnabled(canTakeBack);
                // What is made can be deleted as usual.
                _back.style.display = change.Kind == TeamForgeTeammateChanges.Kind.Made || change.Kind == TeamForgeTeammateChanges.Kind.ComponentAdded ? DisplayStyle.None : DisplayStyle.Flex;
                _back.tooltip = isDone || canTakeBack ? string.Empty
                    : isKorean ? "너무 크거나 오래돼서 되돌릴 내용이 남아 있지 않아요." : "It was too large or too long ago, and nothing of it is left to take back.";
            }
        }
    }
}
