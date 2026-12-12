using UnityEngine;

namespace CWF;

// ReSharper disable once InconsistentNaming
internal static class UIKit {
    internal static StyleScope Style(GameFont font = GameFont.Small, Color? color = null,
        TextAnchor anchor = TextAnchor.UpperLeft) => new(font, color ?? Color.white, anchor);

    internal readonly ref struct StyleScope {
        private readonly GameFont _previousFont;
        private readonly Color _previousColor;
        private readonly TextAnchor _previousAnchor;

        internal StyleScope(GameFont font, Color color, TextAnchor anchor) {
            _previousFont = Text.Font;
            _previousColor = GUI.color;
            _previousAnchor = Text.Anchor;

            Text.Font = font;
            GUI.color = color;
            Text.Anchor = anchor;
        }

        internal void Dispose() {
            Text.Font = _previousFont;
            GUI.color = _previousColor;
            Text.Anchor = _previousAnchor;
        }
    }
}