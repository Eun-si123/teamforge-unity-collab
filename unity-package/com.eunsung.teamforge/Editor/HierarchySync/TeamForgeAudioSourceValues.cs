using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // An Audio Source on a shared object, or that it has none (#1143). The
    // Audio Clip and Mixer Group stay Project assets; only the references
    // travel. Mirrors server/src/attached-components.mjs.
    internal sealed class TeamForgeAudioSourceValues : ITeamForgeComponentValues
    {
        internal static readonly TeamForgeAudioSourceValues Absent = new TeamForgeAudioSourceValues(new TeamForgeAudioSourceDto());
        // Unity 6 keeps a clip and a random container in one reference.
        private static readonly string[] AssetProperties = { "m_Resource", "m_audioClip", "OutputAudioMixerGroup" };
        private readonly TeamForgeAudioSourceDto _values;

        private TeamForgeAudioSourceValues(TeamForgeAudioSourceDto values) { _values = values; }

        internal bool Present => _values.present;

        internal TeamForgeAudioSourceDto ToDto() => _values;

        // Null for one this build cannot describe: a custom distance curve, a
        // clip that is no asset or missing here, or several on one object.
        internal static TeamForgeAudioSourceValues Read(GameObject target)
        {
            if (!target.TryGetComponent<AudioSource>(out var source)) return Absent;
            if (target.GetComponents<AudioSource>().Length > 1 ||
                source.rolloffMode == AudioRolloffMode.Custom || HasCurve(source, AudioSourceCurveType.SpatialBlend) ||
                HasCurve(source, AudioSourceCurveType.ReverbZoneMix) || HasCurve(source, AudioSourceCurveType.Spread)) return null;
            var clip = source.resource;
            var output = source.outputAudioMixerGroup;
            if (clip == null || output == null)
                foreach (var property in AssetProperties)
                    if (TeamForgeAssetReference.HasMissing(source, property)) return null;
            var clipReference = clip == null ? string.Empty : TeamForgeAssetReference.Of(clip);
            var outputReference = output == null ? string.Empty : TeamForgeAssetReference.Of(output);
            if (clipReference == null || outputReference == null) return null;
            return TryFromDto(new TeamForgeAudioSourceDto
            {
                present = true, enabled = source.enabled, clip = clipReference, output = outputReference, mute = source.mute,
                bypassEffects = source.bypassEffects, bypassListenerEffects = source.bypassListenerEffects,
                bypassReverbZones = source.bypassReverbZones, playOnAwake = source.playOnAwake, loop = source.loop,
                priority = source.priority, volume = source.volume, pitch = source.pitch, panStereo = source.panStereo,
                spatialBlend = source.spatialBlend, reverbZoneMix = source.reverbZoneMix, dopplerLevel = source.dopplerLevel,
                spread = source.spread, rolloff = source.rolloffMode == AudioRolloffMode.Linear ? "linear" : "logarithmic",
                minDistance = source.minDistance, maxDistance = source.maxDistance,
            }, out var values) ? values : null;
        }

        private static bool HasCurve(AudioSource source, AudioSourceCurveType type)
        {
            var curve = source.GetCustomCurve(type);
            return curve != null && curve.length > 1;
        }

        internal static bool TryFromDto(TeamForgeAudioSourceDto dto, out TeamForgeAudioSourceValues values)
        {
            values = null;
            if (dto == null) return false;
            if (!dto.present) { values = Absent; return true; }
            if (!TeamForgeAssetReference.IsValidOrEmpty(dto.clip) || !TeamForgeAssetReference.IsValidOrEmpty(dto.output) ||
                (dto.rolloff != "logarithmic" && dto.rolloff != "linear") || dto.priority < 0 || dto.priority > 256 ||
                !TeamForgeValueRules.Within(dto.volume, 0f, 1f) || !TeamForgeValueRules.Within(dto.pitch, -3f, 3f) ||
                !TeamForgeValueRules.Within(dto.panStereo, -1f, 1f) || !TeamForgeValueRules.Within(dto.spatialBlend, 0f, 1f) ||
                !TeamForgeValueRules.Within(dto.reverbZoneMix, 0f, 1.1f) || !TeamForgeValueRules.Within(dto.dopplerLevel, 0f, 5f) ||
                !TeamForgeValueRules.Within(dto.spread, 0f, 360f) || !TeamForgeValueRules.Within(dto.minDistance, 0f, 1e9f) ||
                !TeamForgeValueRules.Within(dto.maxDistance, 0f, 1e9f)) return false;
            dto.clip ??= string.Empty;
            dto.output ??= string.Empty;
            values = new TeamForgeAudioSourceValues(dto);
            return true;
        }

        public Component FindOn(GameObject target) => target.TryGetComponent<AudioSource>(out var source) ? source : null;

        public string FirstMissing() => !Present ? null
            : !TeamForgeAssetReference.TryLoad<AudioResource>(_values.clip, out _) ? _values.clip
            : !TeamForgeAssetReference.TryLoad<AudioMixerGroup>(_values.output, out _) ? _values.output : null;

        public bool SameAs(ITeamForgeComponentValues other)
        {
            if (!(other is TeamForgeAudioSourceValues values) || values.Present != Present) return false;
            var theirs = values._values;
            return !Present || (_values.enabled == theirs.enabled && _values.clip == theirs.clip && _values.output == theirs.output &&
                _values.mute == theirs.mute && _values.bypassEffects == theirs.bypassEffects &&
                _values.bypassListenerEffects == theirs.bypassListenerEffects && _values.bypassReverbZones == theirs.bypassReverbZones &&
                _values.playOnAwake == theirs.playOnAwake && _values.loop == theirs.loop && _values.priority == theirs.priority &&
                _values.rolloff == theirs.rolloff && TeamForgeValueRules.Near(_values.volume, theirs.volume) &&
                TeamForgeValueRules.Near(_values.pitch, theirs.pitch) && TeamForgeValueRules.Near(_values.panStereo, theirs.panStereo) &&
                TeamForgeValueRules.Near(_values.spatialBlend, theirs.spatialBlend) &&
                TeamForgeValueRules.Near(_values.reverbZoneMix, theirs.reverbZoneMix) &&
                TeamForgeValueRules.Near(_values.dopplerLevel, theirs.dopplerLevel) &&
                TeamForgeValueRules.Near(_values.spread, theirs.spread) &&
                TeamForgeValueRules.Near(_values.minDistance, theirs.minDistance) &&
                TeamForgeValueRules.Near(_values.maxDistance, theirs.maxDistance));
        }

        public void ApplyTo(GameObject target)
        {
            var exists = target.TryGetComponent<AudioSource>(out var source);
            if (!Present)
            {
                if (exists) Object.DestroyImmediate(source);
                return;
            }
            if (!exists) source = target.AddComponent<AudioSource>();
            TeamForgeAssetReference.TryLoad<AudioResource>(_values.clip, out var clip);
            TeamForgeAssetReference.TryLoad<AudioMixerGroup>(_values.output, out var output);
            source.enabled = _values.enabled;
            source.resource = clip;
            source.outputAudioMixerGroup = output;
            source.mute = _values.mute;
            source.bypassEffects = _values.bypassEffects;
            source.bypassListenerEffects = _values.bypassListenerEffects;
            source.bypassReverbZones = _values.bypassReverbZones;
            source.playOnAwake = _values.playOnAwake;
            source.loop = _values.loop;
            source.priority = _values.priority;
            source.volume = _values.volume;
            source.pitch = _values.pitch;
            source.panStereo = _values.panStereo;
            source.spatialBlend = _values.spatialBlend;
            source.reverbZoneMix = _values.reverbZoneMix;
            source.dopplerLevel = _values.dopplerLevel;
            source.spread = _values.spread;
            source.rolloffMode = _values.rolloff == "linear" ? AudioRolloffMode.Linear : AudioRolloffMode.Logarithmic;
            source.minDistance = _values.minDistance;
            source.maxDistance = _values.maxDistance;
        }

        public void WriteTo(HierarchyOperationMessage message)
        {
            message.hasAudioSource = true;
            message.audioSource = ToDto();
        }
    }
}
