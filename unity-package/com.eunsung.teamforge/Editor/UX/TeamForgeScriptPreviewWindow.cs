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
        private ListView _list;
        private List<string> _lines = new List<string>();
        // Of the user's own version, when there is one.
        private HashSet<string> _own;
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
            rootVisualElement.Add(_status);
            rootVisualElement.Add(_list);
            ShowLines();
        }

        private void Show(TeamForgeSharedScripts.Offer offer)
        {
            _offer = offer;
            _askedAt = EditorApplication.timeSinceStartup;
            _lines = new List<string>();
            _own = null;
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
            _lines = TeamForgeSharedScripts.LinesOf(bytes);
            var here = AssetDatabase.GUIDToAssetPath(_offer.Asset);
            try { if (File.Exists(here)) _own = new HashSet<string>(TeamForgeSharedScripts.LinesOf(File.ReadAllBytes(here)), StringComparer.Ordinal); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
            ShowLines();
        }

        private bool IsOffered()
        {
            foreach (var offer in TeamForgeSharedScripts.Offers) if (offer.Version == _offer.Version) return true;
            return false;
        }

        private string TextOf(int index) => (_own != null && !_own.Contains(_lines[index]) ? "+ " : "  ") + (index + 1) + "  " + _lines[index];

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
                if (_own != null) text += isKorean ? " +는 지금 내 파일에 없는 줄이에요." : " A + marks lines that your file does not have.";
            }
            _status.text = text;
            _list.itemsSource = _lines;
            _list.Rebuild();
        }
    }
}
