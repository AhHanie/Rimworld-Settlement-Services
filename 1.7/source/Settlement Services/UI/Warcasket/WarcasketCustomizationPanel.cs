using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
using Settlement_Services.Framework.Compat.Pirates;
using Settlement_Services.Services.Warcasket;

namespace Settlement_Services.UI.Warcasket
{
    internal sealed class WarcasketCustomizationPanel : IDisposable
    {
        private const float Gap = 12f;
        private const float PreviewHeight = 236f;
        private const int SwatchSize = 23;
        private const int SwatchPadding = 2;
        private static readonly WarcasketRole[] displayOrder = { WarcasketRole.Shell, WarcasketRole.Shoulders, WarcasketRole.Helmet };
        private static readonly Color previewBackground = new Color(0.09f, 0.12f, 0.13f);
        private readonly WarcasketPreview preview = new WarcasketPreview();
        private Pawn target;
        private Rot4 facing = Rot4.South;
        private WarcasketRole editingColor = WarcasketRole.Shell;
        private List<Color> palette;

        internal void Draw(Listing_Standard listing, ServiceRequestSession session, WarcasketEntombmentServiceWorker worker)
        {
            var pawn = session.targets.FirstOrDefault() as Pawn;
            if (pawn != target)
            {
                preview.Reset(pawn);
                target = pawn;
                session.warcasketColors = null;
                editingColor = WarcasketRole.Shell;
                facing = Rot4.South;
                palette = pawn == null ? null : BuildPalette(pawn);
            }
            if (pawn == null) return;

            WarcasketPart[] available = worker.AvailableParts(pawn, session.settlement).ToArray();
            if (!WarcasketCatalog.IsComplete(available))
            {
                listing.Label("SettlementServices.Warcasket.NoCompatibleParts".Translate());
                return;
            }
            SelectDefaults(session.selectedOptionKeys, available);
            WarcasketColors defaults = WarcasketColors.DefaultFor(pawn);
            WarcasketColors colors = session.warcasketColors ?? defaults;

            bool sideBySide = listing.ColumnWidth >= 520f;
            Rect previewRect = listing.GetRect(PreviewHeight + (sideBySide ? 0f : 216f));
            Rect selectors;
            if (sideBySide)
            {
                float previewWidth = Mathf.Min(previewRect.width * 0.42f, 310f);
                selectors = new Rect(previewRect.x + previewWidth + Gap, previewRect.y, previewRect.width - previewWidth - Gap, PreviewHeight);
                previewRect.width = previewWidth;
            }
            else selectors = new Rect(previewRect.x, previewRect.y + PreviewHeight + Gap, previewRect.width, 204f);
            previewRect.height = PreviewHeight;

            const float rowHeight = 53f;
            for (int i = 0; i < displayOrder.Length; i++)
            {
                WarcasketRole role = displayOrder[i];
                var row = new Rect(selectors.x, selectors.y + i * (rowHeight + 4f), selectors.width, rowHeight);
                DrawPartRow(row, role, available.Where(part => part.Role == role).ToArray(), session.selectedOptionKeys, colors.ForRole(role));
            }

            Rect reset = new Rect(selectors.x, selectors.y + 176f, Mathf.Min(190f, selectors.width), 26f);
            if (Widgets.ButtonText(reset, "SettlementServices.Warcasket.ResetColors".Translate())) colors = defaults;

            listing.Gap(6f);
            listing.Label("SettlementServices.Warcasket.ColorForPart".Translate(RoleLabel(editingColor)));
            int columns = Math.Max(1, (int)(listing.ColumnWidth + SwatchPadding) / (SwatchSize + 3 * SwatchPadding));
            int rows = Mathf.CeilToInt(palette.Count / (float)columns);
            Rect swatches = listing.GetRect(rows * (SwatchSize + 3 * SwatchPadding));
            Color selectedColor = colors.ForRole(editingColor);
            if (Widgets.ColorSelector(swatches, ref selectedColor, palette, out _, colorSize: SwatchSize, colorPadding: SwatchPadding))
                colors = colors.WithColor(editingColor, selectedColor);
            session.warcasketColors = colors;

            // Render after applying the controls so changes are picked up on the next repaint.
            WarcasketPart[] selection = available.Where(part => session.selectedOptionKeys.Contains(part.Key)).OrderBy(part => part.Role).ToArray();
            DrawPreview(previewRect, pawn, selection, colors);
            listing.GapLine();
        }

        private void DrawPartRow(Rect row, WarcasketRole role, WarcasketPart[] choices, List<string> selection, Color color)
        {
            WarcasketPart selected = choices.First(part => selection.Contains(part.Key));
            Widgets.DrawLightHighlight(row);
            Widgets.Label(new Rect(row.x + 8f, row.y + 2f, row.width - 16f, 22f), RoleLabel(role));

            Rect partButton = new Rect(row.x + 8f, row.y + 24f, row.width - 81f, 25f);
            if (Widgets.ButtonText(partButton, selected.Def.LabelCap.ToString().Truncate(partButton.width - 14f)))
            {
                Find.WindowStack.Add(new FloatMenu(choices.Select(part => new FloatMenuOption(part.Def.LabelCap, () =>
                {
                    selection.RemoveAll(key => choices.Any(choice => choice.Key == key));
                    selection.Add(part.Key);
                })).ToList()));
            }
            TooltipHandler.TipRegion(partButton, PiratesWarcasketAdapter.Current.PartDescription(selected.Def));
            Widgets.InfoCardButton(row.xMax - 66f, row.y + 24f, selected.Def);

            Rect swatch = new Rect(row.xMax - 34f, row.y + 24f, 26f, 25f);
            Widgets.DrawBoxSolid(swatch, color);
            if (editingColor == role) Widgets.DrawBox(swatch, 2);
            Widgets.DrawHighlightIfMouseover(swatch);
            TooltipHandler.TipRegion(swatch, "SettlementServices.Warcasket.ColorForPart".Translate(RoleLabel(role)));
            if (Widgets.ButtonInvisible(swatch)) editingColor = role;
        }

        private void DrawPreview(Rect area, Pawn pawn, WarcasketPart[] parts, WarcasketColors colors)
        {
            const float buttonHeight = 27f;
            float buttonWidth = (area.width - 8f) / 3f;
            DrawFacing(new Rect(area.x, area.yMax - buttonHeight, buttonWidth, buttonHeight), Rot4.South, "SettlementServices.Warcasket.View.Front");
            DrawFacing(new Rect(area.x + buttonWidth + 4f, area.yMax - buttonHeight, buttonWidth, buttonHeight), Rot4.East, "SettlementServices.Warcasket.View.Side");
            DrawFacing(new Rect(area.xMax - buttonWidth, area.yMax - buttonHeight, buttonWidth, buttonHeight), Rot4.North, "SettlementServices.Warcasket.View.Back");

            area.height -= buttonHeight + 5f;
            Widgets.DrawBoxSolid(area, previewBackground);
            if (Event.current.type != EventType.Repaint) return;

            float size = Mathf.Min(area.width, area.height);
            Rect portrait = new Rect(area.center.x - size * 0.5f, area.center.y - size * 0.5f, size, size);
            bool fits = WarcasketCatalog.Fits(pawn, parts);
            RenderTexture texture = fits ? preview.Render(pawn, parts, colors, facing, Mathf.CeilToInt(size * Prefs.UIScale * 1.25f)) : null;
            if (texture != null) GUI.DrawTexture(portrait, texture, ScaleMode.ScaleToFit);
            else
            {
                TextAnchor anchor = Text.Anchor;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(area.ContractedBy(8f), (fits ? "SettlementServices.Warcasket.PreviewUnavailable" : "SettlementServices.Warcasket.InvalidFit").Translate());
                Text.Anchor = anchor;
            }
        }

        private void DrawFacing(Rect rect, Rot4 direction, string labelKey)
        {
            if (Widgets.ButtonText(rect, labelKey.Translate())) facing = direction;
            if (facing == direction) Widgets.DrawBox(rect, 1);
        }

        private static void SelectDefaults(List<string> selection, WarcasketPart[] available)
        {
            selection.RemoveAll(key => !available.Any(part => part.Key == key));
            foreach (WarcasketRole role in displayOrder)
            {
                if (available.Any(part => part.Role == role && selection.Contains(part.Key))) continue;
                WarcasketPart first = available.Where(part => part.Role == role)
                    .OrderByDescending(part => part.Def.defName.EndsWith("_Warcasket", StringComparison.Ordinal)).ThenBy(part => part.Tech)
                    .ThenBy(part => part.Def.costList.Sum(item => item.count * item.thingDef.BaseMarketValue)).First();
                selection.Add(first.Key);
            }
        }

        private static List<Color> BuildPalette(Pawn pawn) => new[] { WarcasketColors.DefaultFor(pawn).Shell, Color.white }
            .Concat(PiratesWarcasketAdapter.Current?.Palette ?? Array.Empty<Color>()).Distinct().ToList();

        private static TaggedString RoleLabel(WarcasketRole role) => ("SettlementServices.Warcasket.Group." + role).Translate();

        public void Dispose() => preview.Dispose();
    }
}
