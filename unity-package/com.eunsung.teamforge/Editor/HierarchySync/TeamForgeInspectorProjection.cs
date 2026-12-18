namespace EunSung.TeamForge
{
    internal static class TeamForgeInspectorProjection
    {
        internal static bool TryProject(
            (string Tag, int Layer, int StaticFlags) before,
            (string Tag, int Layer, int StaticFlags) local,
            (string Tag, int Layer, int StaticFlags) peer,
            out (string Tag, int Layer, int StaticFlags) projected)
        {
            projected = peer;
            var tagChanged = local.Tag != before.Tag;
            var layerChanged = local.Layer != before.Layer;
            var flagsChanged = local.StaticFlags != before.StaticFlags;
            if ((!tagChanged && !layerChanged && !flagsChanged) ||
                (tagChanged && peer.Tag != before.Tag && local.Tag != peer.Tag) ||
                (layerChanged && peer.Layer != before.Layer && local.Layer != peer.Layer) ||
                (flagsChanged && peer.StaticFlags != before.StaticFlags && local.StaticFlags != peer.StaticFlags))
                return false;

            projected = (tagChanged ? local.Tag : peer.Tag,
                layerChanged ? local.Layer : peer.Layer,
                flagsChanged ? local.StaticFlags : peer.StaticFlags);
            return true;
        }
    }
}
