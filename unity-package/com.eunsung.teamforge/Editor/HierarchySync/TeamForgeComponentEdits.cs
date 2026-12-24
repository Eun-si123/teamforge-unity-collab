using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace EunSung.TeamForge
{
    // The Inspector values of any other Component that changed in this
    // Session, as a Hierarchy row carries them (#1143). Mirrors
    // server/src/component-edits.mjs.
    internal static class TeamForgeComponentEdits
    {
        internal const string OperationKind = "set_component_edits";
        internal const int MaximumComponents = 64;
        internal const int MaximumPathLength = 256;
        internal const int MaximumValueLength = 16384;
        internal const int MaximumRowBytes = 65536;

        internal const string Boolean = "boolean";
        internal const string Integer = "integer";
        internal const string Number = "number";
        internal const string Text = "text";
        internal const string Reference = "reference";
        internal const string Curve = "curve";
        internal const string Gradient = "gradient";

        private static readonly Regex TypeName =
            new Regex(@"\A[^\s,|:][^,|\p{Cc}]{0,383}, [^\s,|][^,|\p{Cc}]{0,126}\z", RegexOptions.CultureInvariant);

        // Checked again although the Coordinator did: these values are written
        // into the user's own Scene.
        internal static bool AreValid(TeamForgeComponentEditDto[] edits)
        {
            if (edits == null || edits.Length == 0 || edits.Length > MaximumComponents) return false;
            var components = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edit in edits)
            {
                if (edit?.type == null || !TypeName.IsMatch(edit.type) || edit.count < 1 || edit.count > MaximumComponents ||
                    edit.index < 0 || edit.index >= edit.count || edit.values == null || edit.values.Length == 0 ||
                    !components.Add(edit.index + "|" + edit.type)) return false;
                var paths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var value in edit.values)
                    if (string.IsNullOrEmpty(value?.path) || value.path.Length > MaximumPathLength || value.value == null ||
                        value.value.Length > MaximumValueLength || !IsKind(value.kind) || !paths.Add(value.path)) return false;
            }
            return true;
        }

        private static bool IsKind(string kind) => kind == Boolean || kind == Integer || kind == Number || kind == Text ||
            kind == Reference || kind == Curve || kind == Gradient;

        internal static string FromBoolean(bool value) => value ? "1" : "0";
        internal static string FromInteger(long value) => value.ToString(CultureInfo.InvariantCulture);
        internal static string FromNumber(float value) => value.ToString("R", CultureInfo.InvariantCulture);
        internal static string FromNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        internal static bool TryNumber(string text, out double value) => double.TryParse(
            text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out value);
    }
}
