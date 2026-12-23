using UnityEngine;
using UnityEngine.UI;

namespace GlobalFront.Client.UI
{
    /// <summary>
    /// Review follow-up 3B-2 P5: 44×36 menu buttons must genuinely display
    /// long catalog names plus their price. UGUI's best-fit does not reliably
    /// shrink single over-wide words at this size, so entry labels are fitted
    /// once per refresh by measuring the generated glyph bounds at decreasing
    /// font sizes. Page switches only toggle prebuilt labels and stay GC-free.
    /// </summary>
    internal static class HudButtonLabelFit
    {
        public const int MinFontSize = 4;

        public static void Apply(Text label, string text, int maxFontSize)
        {
            if (label == null)
            {
                return;
            }

            label.alignment = TextAnchor.MiddleCenter;
            label.horizontalOverflow = HorizontalWrapMode.Wrap;
            label.verticalOverflow = VerticalWrapMode.Truncate;
            label.resizeTextForBestFit = false;

            var rect = label.rectTransform.rect;
            var settings = label.GetGenerationSettings(rect.size);
            settings.resizeTextForBestFit = false;
            settings.horizontalOverflow = HorizontalWrapMode.Wrap;
            settings.verticalOverflow = VerticalWrapMode.Truncate;
            var generator = label.cachedTextGeneratorForLayout;

            // UGUI TextGenerator emits vertex coordinates scaled by the
            // canvas pixelsPerUnit (settings.scaleFactor); Text.OnPopulateMesh
            // divides them back into RectTransform local units. Compare in
            // local units so fitting is identical at canvas scaleFactor
            // 0.75 / 1 / 1.5 / 2.
            var pixelsPerUnit = label.pixelsPerUnit;
            if (pixelsPerUnit <= 0f)
            {
                pixelsPerUnit = 1f;
            }

            var chosen = MinFontSize;
            for (var size = maxFontSize; size >= MinFontSize; size--)
            {
                settings.fontSize = size;
                settings.resizeTextMinSize = size;
                settings.resizeTextMaxSize = size;
                generator.Populate(text, settings);
                if (!Fits(generator, text.Length, rect, pixelsPerUnit))
                {
                    continue;
                }

                chosen = size;
                break;
            }

            label.fontSize = chosen;
        }

        private static bool Fits(
            TextGenerator generator, int textLength, Rect rect, float pixelsPerUnit)
        {
            if (generator.characterCountVisible < textLength)
            {
                return false;
            }

            var verts = generator.verts;
            if (verts.Count <= 0)
            {
                return false;
            }

            const float tolerance = 0.25f;
            var unitsPerPixel = 1f / pixelsPerUnit;
            for (var index = 0; index < verts.Count; index++)
            {
                var position = verts[index].position * unitsPerPixel;
                if (position.x < -tolerance || position.x > rect.width + tolerance ||
                    position.y < -tolerance || position.y > rect.height + tolerance)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
