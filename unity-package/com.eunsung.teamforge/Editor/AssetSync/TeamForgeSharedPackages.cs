using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace EunSung.TeamForge
{
    // The Unity packages that a teammate installed, changed or removed during
    // this Session (#1143). Without them, what they make with one has missing
    // scripts here. A package runs code, so nothing is installed before the user
    // says so, and then by Unity, from the registries of this Project: only a
    // name and a version come from a teammate.
    // TeamForgeNewAssets and TeamForgeAssetEditService call this.
    internal static class TeamForgeSharedPackages
    {
        internal sealed class Offer
        {
            internal string Name;
            // Empty when it was removed.
            internal string Version;
            // The version here, or null.
            internal string Here;
            internal bool HereIsIndirect;
            internal string By;
        }

        internal struct Installed
        {
            internal string Version;
            // In the manifest itself, and not only because another package needs it.
            internal bool IsDirect;
            // From a registry or Unity itself, so that a name and a version are enough to get it.
            internal bool IsShareable;
            internal bool IsBuiltIn;
        }

        private const string ThisPackage = "com.eunsung.teamforge";
        // Parts of Unity itself, which have no versions to choose from.
        private const string ModulePrefix = "com.unity.modules.";
        private const int MaximumInMessage = 50;
        private const double CheckSeconds = 1.0;

        // By name, as the Session has it.
        private static readonly Dictionary<string, TeamForgeAssetPackageDto> Packages = new Dictionary<string, TeamForgeAssetPackageDto>(StringComparer.Ordinal);
        // The manifest of this Project when it was last looked at, by name. No version for what teammates cannot get this way.
        private static Dictionary<string, string> _known;
        private static readonly HashSet<string> ToSend = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> InFlight = new List<string>();
        private static string _requestId;
        // By name and version. The user wants to go on with their own.
        private static readonly HashSet<string> KeptHere = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Told = new HashSet<string>(StringComparer.Ordinal);
        private static Dictionary<string, Installed> _installed = new Dictionary<string, Installed>(StringComparer.Ordinal);
        private static bool _hasChanged = true;
        private static AddAndRemoveRequest _installing;
        private static double _nextCheck;

        internal static IReadOnlyList<Offer> Offers { get; private set; } = Array.Empty<Offer>();
        internal static event Action Changed;

        // Tests have no registry.
        internal static Func<Dictionary<string, Installed>> Read = ReadInstalled;
        internal static Action<string[], string[]> Apply = ApplyWithUnity;

        [InitializeOnLoadMethod]
        private static void Watch() => Events.registeredPackages += _ => NoteChanged();

        internal static void NoteChanged() => _hasChanged = true;

        private static Dictionary<string, Installed> ReadInstalled()
        {
            var installed = new Dictionary<string, Installed>(StringComparer.Ordinal);
            foreach (var package in PackageInfo.GetAllRegisteredPackages())
                if (package.name != ThisPackage)
                    installed[package.name] = new Installed { Version = package.version, IsDirect = package.isDirectDependency, IsBuiltIn = package.source == PackageSource.BuiltIn,
                        IsShareable = package.source == PackageSource.BuiltIn || package.source == PackageSource.Registry };
            return installed;
        }

        internal static void Clear()
        {
            Lost();
            _known = null;
            ToSend.Clear();
            KeptHere.Clear();
            Told.Clear();
        }

        // What teammates installed comes again with the next snapshot, and mine is sent again.
        internal static void Lost()
        {
            Queue();
            Packages.Clear();
        }

        private static void Queue()
        {
            ToSend.UnionWith(InFlight);
            InFlight.Clear();
            _requestId = null;
        }

        [Serializable]
        internal sealed class Kept
        {
            public bool isKnown;
            public List<string> known = new List<string>();
            public List<string> versions = new List<string>();
            public List<string> toSend = new List<string>();
            public List<string> keptHere = new List<string>();
            public List<string> told = new List<string>();
        }

        // Installing one reloads the scripts, so what was there before has to stay known.
        internal static Kept Keep()
        {
            Queue();
            var kept = new Kept { isKnown = _known != null };
            if (_known != null)
            {
                kept.known.AddRange(_known.Keys);
                kept.versions.AddRange(_known.Values);
            }
            kept.toSend.AddRange(ToSend);
            kept.keptHere.AddRange(KeptHere);
            kept.told.AddRange(Told);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            _hasChanged = true;
            if (kept == null || !kept.isKnown) return;
            _known = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 0; index < kept.known.Count; index++) _known[kept.known[index]] = kept.versions[index];
            ToSend.UnionWith(kept.toSend);
            KeptHere.UnionWith(kept.keptHere);
            Told.UnionWith(kept.told);
        }

        // The name of the package that is in the Project itself, when someone wrote this file of it since. It was
        // published with the Project, and nothing of it is sent after that.
        internal static string PackageOf(string path, DateTime since) =>
            path.StartsWith("Packages/", StringComparison.Ordinal) && PackageInfo.FindForAssetPath(path) is { source: PackageSource.Embedded } package &&
            package.name != ThisPackage && File.GetLastWriteTimeUtc(package.resolvedPath + path.Substring(package.assetPath.Length)) > since ? package.name : null;

        // What this Project has when the Session starts is not news.
        internal static void Start()
        {
            if (_known != null) return;
            _installed = Read();
            _known = ManifestOf(_installed);
            _hasChanged = false;
        }

        private static Dictionary<string, string> ManifestOf(Dictionary<string, Installed> installed)
        {
            var manifest = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in installed) if (pair.Value.IsDirect) manifest[pair.Key] = pair.Value.IsShareable ? pair.Value.Version : string.Empty;
            return manifest;
        }

        private static void Look()
        {
            _hasChanged = false;
            _installed = Read();
            var now = ManifestOf(_installed);
            var before = _known;
            _known = now;
            if (before == null) return;
            foreach (var pair in now)
            {
                if (pair.Value.Length == 0)
                {
                    // An empty manifest entry means a direct dependency from
                    // a local source, not removal. Cancel pending announcements
                    // of the earlier registry version, including lost receipts.
                    ToSend.Remove(pair.Key);
                    InFlight.Remove(pair.Key);
                }
                if (before.TryGetValue(pair.Key, out var version) && version == pair.Value) continue;
                if (pair.Value.Length != 0) ToSend.Add(pair.Key);
                else TeamForgeAssetEditService.Notice("package " + pair.Key, $"Teammates are not told of the package '{pair.Key}', because it comes from a folder, a file or an address. " +
                    "They install it themselves, or get it with the next Project Baseline.",
                    $"패키지 '{pair.Key}'은(는) 팀원에게 알리지 않습니다. 폴더, 파일이나 주소에서 온 것입니다. 팀원이 직접 설치하거나 Host가 Project를 다시 올리면 전달됩니다.");
            }
            foreach (var pair in before) if (pair.Value.Length != 0 && !now.ContainsKey(pair.Key)) ToSend.Add(pair.Key);
            // What the user took from a teammate.
            ToSend.RemoveWhere(name => Packages.TryGetValue(name, out var shared) && shared.version == VersionToSend(name));
        }

        // Empty when it is not in the manifest any more.
        private static string VersionToSend(string name) => _known.TryGetValue(name, out var version) ? version : string.Empty;

        // Outside Play Mode, once this Session's assets are known.
        internal static void Update()
        {
            if (_known == null) return;
            if (_hasChanged) Look();
            if (!TeamForgeConnectionService.AssetPackagesAvailable) ToSend.Clear();
            if (_requestId != null || ToSend.Count == 0) return;
            var packages = new List<TeamForgeAssetPackageDto>();
            foreach (var name in ToSend)
            {
                if (packages.Count == MaximumInMessage) break;
                packages.Add(new TeamForgeAssetPackageDto { name = name, version = VersionToSend(name) });
            }
            var message = new AssetPackagesMessage
            {
                type = "asset_packages",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(),
                packages = packages.ToArray(),
            };
            if (!TeamForgeConnectionService.SendAssetPackages(message)) return;
            _requestId = message.requestId;
            foreach (var package in packages)
            {
                InFlight.Add(package.name);
                ToSend.Remove(package.name);
            }
        }

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_packages_snapshot")
            {
                foreach (var package in TeamForgeProtocol.Deserialize<AssetPackagesSnapshotMessage>(json)?.packages ?? Array.Empty<TeamForgeAssetPackageDto>()) Receive(package);
                return;
            }
            var applied = TeamForgeProtocol.Deserialize<AssetPackagesAppliedMessage>(json);
            foreach (var package in applied?.packages ?? Array.Empty<TeamForgeAssetPackageDto>()) Receive(package);
            if (applied == null || applied.connectionId != connection || applied.requestId != _requestId) return;
            InFlight.Clear();
            _requestId = null;
        }

        internal static void OnRefused(ProtocolErrorMessage error)
        {
            if (error?.requestId == null || error.requestId != _requestId) return;
            var name = InFlight.Count == 0 ? null : InFlight[0];
            InFlight.Clear();
            _requestId = null;
            if (name == null) return;
            TeamForgeAssetEditService.Notice("packages refused", $"Teammates are not told of the package '{name}': " +
                (error.code == "asset_packages_limit" ? "this Session cannot hold more packages." : "the Coordinator did not take it."),
                $"패키지 '{name}'은(는) 팀원에게 알리지 못했습니다. " + (error.code == "asset_packages_limit" ? "이 Session에서 알릴 수 있는 수를 넘었습니다." : "Session이 받지 않았습니다."));
        }

        // Checked again although the Coordinator did: Unity gets it as a request to install something.
        internal static bool IsValid(TeamForgeAssetPackageDto package) => package?.name != null && package.version != null && package.name != ThisPackage &&
            package.name.Length <= 214 && Patterns.Name.IsMatch(package.name) && (package.version.Length == 0 || Patterns.Version.IsMatch(package.version));

        private static class Patterns
        {
            internal static readonly Regex Name = new Regex(@"\A[a-z0-9][a-z0-9_-]*(?:\.[a-z0-9_-]+)+\z",
                RegexOptions.CultureInvariant);
            internal static readonly Regex Version = new Regex(
                @"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}(?:[-+][0-9A-Za-z.+-]{1,64})?\z", RegexOptions.CultureInvariant);
        }

        private static void Receive(TeamForgeAssetPackageDto package)
        {
            if (IsValid(package)) Packages[package.name] = package;
            else TeamForgeDiagnostics.Warning("Rejected an invalid package of a teammate.");
        }

        internal static void Refresh()
        {
            if (_installing != null && _installing.IsCompleted) FinishInstalling();
            if (EditorApplication.timeSinceStartup < _nextCheck) return;
            _nextCheck = EditorApplication.timeSinceStartup + CheckSeconds;
            var offers = new List<Offer>();
            // After a script reload it is not known at first what is here.
            if (_installing == null && _known != null && !_hasChanged)
                foreach (var package in Packages.Values)
                    if (OfferOf(package) is { } offer) offers.Add(offer);
            offers.Sort((one, other) => string.CompareOrdinal(one.Name, other.Name));
            if (IsSame(offers)) return;
            Offers = offers;
            Changed?.Invoke();
            var isAnyNew = false;
            foreach (var offer in offers) isAnyNew |= Told.Add(KeyOf(offer));
            if (isAnyNew) TeamForgeTeammateNews.Tell(Summary(offers, TeamForgeEditorLanguage.UseKorean()));
        }

        // Nothing when this Project has it already, or has one of its own that no registry has.
        private static Offer OfferOf(TeamForgeAssetPackageDto package)
        {
            if (ToSend.Contains(package.name) || InFlight.Contains(package.name)) return null;
            var isHere = _installed.TryGetValue(package.name, out var here);
            if (isHere && !here.IsShareable) return null;
            // A dependency of another package can disappear when that package is removed.
            // Match the teammate's explicit manifest dependency, not only the resolved package.
            if (package.version.Length == 0 ? !isHere || !here.IsDirect : isHere && here.IsDirect && (here.IsBuiltIn || here.Version == package.version)) return null;
            var offer = new Offer { Name = package.name, Version = package.version, Here = isHere ? here.Version : null,
                HereIsIndirect = isHere && !here.IsDirect, By = package.by ?? string.Empty };
            return KeptHere.Contains(KeyOf(offer)) ? null : offer;
        }

        private static string KeyOf(Offer offer) => offer.Name + "@" + offer.Version;

        internal static string Summary(IReadOnlyList<Offer> offers, bool isKorean)
        {
            var who = TeamForgeTeammateNews.Who(offers.Select(offer => offer.By), isKorean);
            var count = offers.Count;
            return isKorean ? $"{who}: Unity 패키지 {count}개를 바꿨어요. Window > TeamForge > Collaboration에서 똑같이 맞출 수 있어요."
                : $"{who} changed {count} Unity package{(count == 1 ? string.Empty : "s")}. Do the same here in Window > TeamForge > Collaboration.";
        }

        internal static string Describe(Offer offer, bool isKorean)
        {
            var what = offer.Version.Length == 0 ? (isKorean ? "제거함" : "removed")
                : offer.Here == null ? offer.Version : isKorean ? $"{offer.Version}, 지금은 {offer.Here}" : $"{offer.Version}, now {offer.Here}";
            if (offer.HereIsIndirect) what += isKorean ? " (다른 패키지의 의존성으로 설치됨)" : " (installed as another package's dependency)";
            return offer.By.Length == 0 ? $"{offer.Name} · {what}" : $"{offer.Name} · {what} · {offer.By}";
        }

        internal static void KeepHere(IEnumerable<Offer> offers)
        {
            foreach (var offer in offers) KeptHere.Add(KeyOf(offer));
            _nextCheck = 0;
            Refresh();
        }

        // Exactly what was shown to the user, all together, so that Unity compiles once.
        internal static void Take(IEnumerable<Offer> offers)
        {
            var isKorean = TeamForgeEditorLanguage.UseKorean();
            if (_installing != null) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                TeamForgeTeammateNews.Tell(isKorean ? "Play Mode를 끝낸 뒤 다시 눌러 주세요." : "Press it again after Play Mode.");
                return;
            }
            var shown = offers.ToArray();
            if (shown.Length == 0) return;
            // A Package Manager change or a newer teammate message can arrive
            // before the next UI refresh. Consent only covers the actual offer shown.
            if (_known != null) Look();
            if (_known == null || shown.Any(offer => !Packages.TryGetValue(offer.Name, out var package) ||
                !SameChoice(offer, OfferOf(package))))
            {
                _nextCheck = 0;
                Refresh();
                TeamForgeTeammateNews.Tell(isKorean ? "패키지 변경 내용이 달라졌어요. 목록을 다시 확인해 주세요."
                    : "Package information changed. Review the updated list before applying.");
                return;
            }
            var (added, removed) = (new List<string>(), new List<string>());
            foreach (var offer in shown)
                if (offer.Version.Length == 0) removed.Add(offer.Name);
                else added.Add(offer.Name.StartsWith(ModulePrefix, StringComparison.Ordinal) ? offer.Name : KeyOf(offer));
            if (added.Count + removed.Count == 0) return;
            TeamForgeTeammateNews.Tell(isKorean ? "Unity가 패키지를 맞추는 중이에요. 끝나면 스크립트를 한 번 컴파일해요." : "Unity is changing the packages. It compiles once after that.");
            Apply(added.ToArray(), removed.ToArray());
            _nextCheck = 0;
            Refresh();
        }

        private static void ApplyWithUnity(string[] added, string[] removed) => _installing = Client.AddAndRemove(added, removed);

        private static void FinishInstalling()
        {
            var request = _installing;
            _installing = null;
            _nextCheck = 0;
            NoteChanged();
            if (request.Status != StatusCode.Failure) return;
            var reason = request.Error?.message ?? string.Empty;
            TeamForgeTeammateNews.Tell(TeamForgeEditorLanguage.UseKorean() ? $"Unity가 패키지를 바꾸지 못했어요: {reason} Package Manager에서 직접 설치하거나 Host에게 Project를 다시 올려 달라고 해 주세요."
                : $"Unity could not change the packages: {reason} Install them in the Package Manager, or ask the Host to upload the Project again.", true);
        }

        private static bool SameChoice(Offer shown, Offer current) => current != null &&
            shown.Name == current.Name && shown.Version == current.Version && shown.Here == current.Here &&
            shown.HereIsIndirect == current.HereIsIndirect && shown.By == current.By;

        private static bool IsSame(List<Offer> offers)
        {
            if (offers.Count != Offers.Count) return false;
            for (var index = 0; index < offers.Count; index++) if (!SameChoice(Offers[index], offers[index])) return false;
            return true;
        }
    }
}
