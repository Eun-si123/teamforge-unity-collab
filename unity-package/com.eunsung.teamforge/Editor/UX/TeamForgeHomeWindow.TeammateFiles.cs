using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge
{
    // What teammates did that waits for this user's decision (#1143): packages
    // they installed, scripts they sent and files they deleted. Then what is not
    // the same for them. Each card shows only while it has any.
    public sealed partial class TeamForgeHomeWindow
    {
        private sealed class WaitingCard
        {
            internal readonly VisualElement Root;
            internal readonly Label Title = new Label { style = { whiteSpace = WhiteSpace.Normal, unityFontStyleAndWeight = FontStyle.Bold } };
            internal readonly ScrollView List = new ScrollView(ScrollViewMode.Vertical) { style = { maxHeight = 140, marginTop = 4 } };
            internal readonly VisualElement Buttons = new VisualElement { style = { flexDirection = FlexDirection.Row, marginTop = 4 } };

            internal WaitingCard(VisualElement parent, string note)
            {
                Root = Card(parent);
                Root.Add(Title);
                Root.Add(List);
                Root.Add(new Label(note) { style = { whiteSpace = WhiteSpace.Normal, marginTop = 4 } });
                Root.Add(Buttons);
            }

            // What is in the list, also when it changes at this moment.
            internal void AddButton<T>(string text, string tooltip, Action<IReadOnlyList<T>> action) =>
                LargeFlexButton(Buttons, new Button(() => { if (List.userData is IReadOnlyList<T> shown) action(shown); }) { text = text, tooltip = tooltip });

            internal void Show<T>(IReadOnlyList<T> offers, string title, Func<T, VisualElement> lineOf)
            {
                Root.style.display = offers.Count == 0 ? DisplayStyle.None : DisplayStyle.Flex;
                Title.text = title;
                List.userData = offers;
                List.Clear();
                foreach (var offer in offers) List.Add(lineOf(offer));
            }
        }

        private WaitingCard _packages;
        private WaitingCard _scripts;
        private WaitingCard _deletes;
        private WaitingCard _differences;

        // First, because scripts can need one.
        private void AddSharedPackages(VisualElement parent)
        {
            _packages = new WaitingCard(parent, T(
                "Unity gets them from the registries of your Project, as the Package Manager does. A package runs on this computer, so check the names first.",
                "Package Manager와 똑같이 내 프로젝트의 레지스트리에서 받습니다. 패키지는 이 컴퓨터에서 실행되니 이름을 먼저 확인하세요."));
            _packages.AddButton<TeamForgeSharedPackages.Offer>(T("Do the same here", "나도 맞추기"),
                T("Installs, changes or removes all of them together. Unity then compiles once.", "모두 한꺼번에 설치하거나 바꾸거나 제거합니다. 그 뒤 Unity가 한 번 컴파일합니다."),
                TeamForgeSharedPackages.Take);
            _packages.AddButton<TeamForgeSharedPackages.Offer>(T("Keep mine", "그대로 두기"),
                T("Takes them off this list. Your packages stay.", "이 목록에서만 뺍니다. 내 패키지는 그대로 있습니다."), TeamForgeSharedPackages.KeepHere);
            RefreshSharedPackages();
        }

        private void RefreshSharedPackages()
        {
            var offers = TeamForgeSharedPackages.Offers;
            _packages?.Show(offers, T($"Unity packages that teammates changed ({offers.Count})", $"팀원이 바꾼 Unity 패키지 ({offers.Count}개)"),
                offer => Line(TeamForgeSharedPackages.Describe(offer, UseKorean())));
        }

        private void AddSharedScripts(VisualElement parent)
        {
            _scripts = new WaitingCard(parent, T(
                "Scripts run on this computer. Get them only from someone you trust. Nothing is added to your Project before you do.",
                "스크립트는 이 컴퓨터에서 실행됩니다. 믿는 사람의 것만 받으세요. 받기 전에는 프로젝트에 아무것도 추가되지 않습니다."));
            _scripts.AddButton<TeamForgeSharedScripts.Offer>(T("Get scripts", "스크립트 받기"),
                T("Adds all of them to your Project together. Unity then compiles once.", "모두 한꺼번에 프로젝트에 추가합니다. 그 뒤 Unity가 한 번 컴파일합니다."),
                TeamForgeSharedScripts.Take);
            RefreshSharedScripts();
        }

        private void RefreshSharedScripts()
        {
            var offers = TeamForgeSharedScripts.Offers;
            _scripts?.Show(offers, T($"Scripts from teammates ({offers.Count})", $"팀원이 보낸 스크립트 ({offers.Count}개)"), offer =>
            {
                var line = Line(TeamForgeSharedScripts.Describe(offer, UseKorean()));
                if (offer.MovedFrom != null) return line;
                line.style.flexGrow = 1;
                line.style.flexShrink = 1;
                var look = new Button(() => TeamForgeScriptPreviewWindow.Open(offer))
                {
                    text = T("View code", "코드 보기"),
                    tooltip = offer.CanLook ? T("Shows it without adding it to your Project.", "프로젝트에 추가하지 않고 내용만 보여 줍니다.")
                        : T("It is too large to show here.", "너무 커서 여기서 보여 줄 수 없습니다."),
                };
                look.style.flexShrink = 0;
                look.SetEnabled(offer.CanLook);
                var row = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center } };
                row.Add(line);
                row.Add(look);
                return row;
            });
        }

        private void AddSharedDeletes(VisualElement parent)
        {
            _deletes = new WaitingCard(parent, T(
                "They are still in your Project. Check that you do not use them any more before you delete them.",
                "내 프로젝트에는 그대로 있습니다. 더 쓰지 않는지 확인하고 지우세요."));
            _deletes.AddButton<TeamForgeSharedDeletes.Offer>(T("Delete mine too", "나도 지우기"),
                T("Moves all of them to the trash of this computer.", "모두 이 컴퓨터의 휴지통으로 보냅니다."), offers => TeamForgeSharedDeletes.DeleteHere(offers));
            _deletes.AddButton<TeamForgeSharedDeletes.Offer>(T("Keep mine", "그대로 두기"),
                T("Takes them off this list. Your files stay.", "이 목록에서만 뺍니다. 파일은 그대로 있습니다."), TeamForgeSharedDeletes.KeepHere);
            RefreshSharedDeletes();
        }

        private void RefreshSharedDeletes()
        {
            var offers = TeamForgeSharedDeletes.Offers;
            _deletes?.Show(offers, T($"Files that teammates deleted ({offers.Count})", $"팀원이 지운 파일 ({offers.Count}개)"),
                offer => Line(TeamForgeSharedDeletes.Describe(offer, UseKorean())));
        }

        private void AddDifferences(VisualElement parent)
        {
            _differences = new WaitingCard(parent, T(
                "TeamForge could not share these. Your work is still in your Project. If you are the Host, upload the Project again to give everyone the same files; otherwise ask the Host to add them.",
                "TeamForge가 공유하지 못한 것입니다. 내 작업은 내 프로젝트에 그대로 있습니다. Host라면 Project를 다시 올려서 모두 똑같이 맞추고, 아니라면 Host에게 파일을 전달하세요."));
            _differences.AddButton<TeamForgeDifferences.Item>(T("Clear list", "목록 비우기"),
                T("Takes them off this list only. Nothing in your Project changes.", "이 목록에서만 뺍니다. 프로젝트는 바뀌지 않습니다."), TeamForgeDifferences.Dismiss);
            RefreshDifferences();
        }

        private void RefreshDifferences()
        {
            var items = TeamForgeDifferences.Items;
            var count = items.Count < TeamForgeDifferences.MaximumItems ? items.Count.ToString() : items.Count + "+";
            _differences?.Show(items, T($"Not the same for your teammates ({count})", $"팀원과 다를 수 있는 것 ({count}개)"),
                item =>
                {
                    var line = Line(TeamForgeDifferences.Describe(item, UseKorean()));
                    // Each takes more than one line of text.
                    line.style.marginBottom = 6;
                    return line;
                });
        }

        private static Label Line(string text) => new Label(text) { enableRichText = false, style = { whiteSpace = WhiteSpace.Normal } };
    }
}
