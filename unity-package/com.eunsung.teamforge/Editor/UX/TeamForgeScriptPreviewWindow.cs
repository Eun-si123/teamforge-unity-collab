using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge
{
    // What a teammate's script says, before the user takes it (#1143).
    internal sealed class TeamForgeScriptPreviewWindow : EditorWindow
    {
        private TeamForgeSharedScripts.Offer _offer;
        private Label _status;
        private Button _next;
        private ListView _list;
        private List<(char Mark, int Number, string Text)> _lines = new List<(char, int, string)>();
        // The user has a version of it already.
        private bool _isChange;
        // The line that the button went to last.
        private int _shown = -1;
        private double _askedAt;

        internal static void Open(TeamForgeSharedScripts.Offer offer)
        {
            var window = GetWindow<TeamForgeScriptPreviewWindow>(true);
            window.minSize = new Vector2(480, 320);
            window.Show(offer);
        }

        // Which script it was is not kept over a compile.
        private void OnEnable() => EditorApplication.update += Refresh;

        private void OnDisable() => EditorApplication.update -= Refresh;

        private void CreateGUI()
        {
            _status = new Label { enableRichText = false, style = { whiteSpace = WhiteSpace.Normal, marginLeft = 6, marginRight = 6, marginTop = 6, marginBottom = 6 } };
            _list = new ListView
            {
                // Long lines go on below, so that nothing hides at the far right.
                virtualizationMethod = CollectionVirtualizationMethod.DynamicHeight, selectionType = SelectionType.None,
                makeItem = () => new Label { enableRichText = false, style = { whiteSpace = WhiteSpace.Normal, marginLeft = 6, marginRight = 6 } },
                bindItem = (element, index) => ((Label)element).text = TextOf(index),
            };
            _list.style.flexGrow = 1;
            _next = new Button(ShowNextChange) { style = { alignSelf = Align.FlexStart, marginLeft = 6, marginBottom = 6 } };
            rootVisualElement.Add(_status);
            rootVisualElement.Add(_next);
            rootVisualElement.Add(_list);
            ShowLines();
        }

        private void Show(TeamForgeSharedScripts.Offer offer)
        {
            _offer = offer;
            _askedAt = EditorApplication.timeSinceStartup;
            _lines = new List<(char, int, string)>();
            _isChange = false;
            _shown = -1;
            titleContent = new GUIContent(Path.GetFileName(offer.Path));
            TeamForgeMediaAssets.Look(offer.Version);
            ShowLines();
        }

        private void Refresh()
        {
            if (_offer == null || _lines.Count != 0) return;
            var bytes = TeamForgeMediaAssets.Seen(_offer.Version);
            if (bytes == null)
            {
                // Asked again after a reconnect.
                TeamForgeMediaAssets.Look(_offer.Version);
                if (EditorApplication.timeSinceStartup < _askedAt + 1.0) return;
                _askedAt = EditorApplication.timeSinceStartup;
                ShowLines();
                return;
            }
            var here = AssetDatabase.GUIDToAssetPath(_offer.Asset);
            List<string> own = null;
            try { if (File.Exists(here)) own = TeamForgeSharedScripts.LinesOf(File.ReadAllBytes(here)); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
            _isChange = own != null;
            _lines = TeamForgeSharedScripts.ChangesOf(own, TeamForgeSharedScripts.LinesOf(bytes));
            ShowLines();
        }

        // From the last one it goes on at the top.
        private void ShowNextChange()
        {
            for (var step = 1; step <= _lines.Count; step++)
            {
                var index = (_shown + step) % _lines.Count;
                if (_lines[index].Mark == ' ' || (index > 0 && _lines[index - 1].Mark != ' ')) continue;
                _shown = index;
                _list.ScrollToItem(index);
                return;
            }
        }

        private bool IsOffered()
        {
            foreach (var offer in TeamForgeSharedScripts.Offers) if (offer.Version == _offer.Version) return true;
            return false;
        }

        private string TextOf(int index)
        {
            var (mark, number, text) = _lines[index];
            return $"{mark} {(number == 0 ? string.Empty : number.ToString())}  {text}";
        }

        private void ShowLines()
        {
            if (_status == null) return;
            var isKorean = TeamForgeEditorLanguage.UseKorean();
            string text;
            if (_offer == null) text = isKorean ? "TeamForge 창의 목록에서 스크립트를 다시 골라 주세요." : "Choose a script from the list in the TeamForge window again.";
            else if (_lines.Count == 0 && !IsOffered()) text = isKorean ? "이 스크립트는 이제 목록에 없어요. 이미 받았거나 새 버전이 왔어요." : "This script is not in the list any more. You have it, or a newer one came.";
            else if (_lines.Count == 0) text = isKorean ? "불러오는 중..." : "Loading...";
            else
            {
                text = TeamForgeSharedScripts.Describe(_offer, isKorean) + "\n" + (isKorean ? "아직 프로젝트에 추가되지 않았어요." : "It is not in your Project.");
                if (_isChange) text += isKorean ? " 지금 내 파일과 비교해 +는 새로 생기는 줄, -는 없어지는 줄이에요." : " Next to your file, a + marks lines that are new and a - lines that go.";
                if (_isChange && _offer.IsChangedHere) text += isKorean ? " 내가 고친 줄도 -로 보이지만 그냥 없어지지는 않아요." : " Lines that you changed have a - too, but are not simply lost.";
            }
            _status.text = text;
            _next.text = isKorean ? "다음 바뀐 곳" : "Next change";
            _next.style.display = _isChange && _lines.Count != 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _list.itemsSource = _lines;
            _list.Rebuild();
        }
    }
}
