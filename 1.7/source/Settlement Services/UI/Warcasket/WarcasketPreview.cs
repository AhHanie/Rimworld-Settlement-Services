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
    internal sealed class WarcasketPreview : IDisposable
    {
        private Pawn source;
        private Pawn mannequin;
        private WarcasketPart[] wornParts = Array.Empty<WarcasketPart>();
        private readonly List<Apparel> pieces = new List<Apparel>();
        private WarcasketColors? appliedColors;
        private RenderTexture texture;
        private Rot4 renderedFacing = Rot4.Invalid;
        private int renderedSize;
        private bool failed;

        internal RenderTexture Render(Pawn pawn, WarcasketPart[] parts, WarcasketColors colors, Rot4 facing, int size)
        {
            if (source != pawn) Reset(pawn);
            bool partsChanged = !wornParts.SequenceEqual(parts);
            if (!partsChanged && appliedColors == colors && renderedFacing == facing && renderedSize == size
                && (failed || texture?.IsCreated() == true))
                return failed ? null : texture;

            try
            {
                mannequin ??= CreateMannequin(pawn);
                if (partsChanged || failed) WearParts(parts, colors);
                else if (appliedColors != colors)
                    for (int i = 0; i < parts.Length; i++) pieces[i].SetColor(colors.ForRole(parts[i].Role));

                if (partsChanged || failed || appliedColors != colors) mannequin.Drawer.renderer.SetAllGraphicsDirty();
                RenderTexture target = GetTexture(size);
                Find.PawnCacheRenderer.RenderPawn(mannequin, target, Vector3.zero, 1.04f, 0f, facing);
                failed = false;
            }
            catch (Exception ex)
            {
                failed = true;
                SupportLog.Warning($"Could not render the warcasket preview: {ex}");
            }
            wornParts = parts;
            appliedColors = colors;
            renderedFacing = facing;
            renderedSize = size;
            return failed ? null : texture;
        }

        private static Pawn CreateMannequin(Pawn pawn)
        {
            // The render pawn stays outside the map, caravan and WorldPawns.
            var model = (Pawn)ThingMaker.MakeThing(pawn.def);
            model.kindDef = pawn.kindDef;
            model.gender = pawn.gender;
            model.Name = pawn.Name;
            PawnComponentsUtility.CreateInitialComponents(model);
            model.ageTracker.AgeBiologicalTicks = pawn.ageTracker.AgeBiologicalTicks;
            model.story.bodyType = pawn.story.bodyType;
            model.story.headType = pawn.story.headType;
            model.story.hairDef = pawn.story.hairDef;
            model.story.HairColor = pawn.story.HairColor;
            model.story.furDef = pawn.story.furDef;
            model.story.SkinColorBase = pawn.story.SkinColor;
            model.story.skinColorOverride = model.story.SkinColorBase;
            model.style.beardDef = pawn.style.beardDef;
            model.style.FaceTattoo = pawn.style.FaceTattoo;
            model.style.BodyTattoo = pawn.style.BodyTattoo;
            return model;
        }

        private void WearParts(WarcasketPart[] parts, WarcasketColors colors)
        {
            PiratesWarcasketAdapter.Current.WithoutApparelTraits(() =>
            {
                ClearPieces();
                foreach (WarcasketPart part in parts)
                {
                    var piece = (Apparel)ThingMaker.MakeThing(part.Def);
                    pieces.Add(piece);
                    piece.SetColor(colors.ForRole(part.Role));
                    mannequin.apparel.Wear(piece, dropReplacedApparel: false);
                }
            });

            if (mannequin.apparel.WornApparelCount != parts.Length)
                throw new InvalidOperationException("The preview pawn could not wear all selected pieces.");
        }

        private RenderTexture GetTexture(int size)
        {
            if (texture != null && texture.width == size) return texture;
            ReleaseTexture();
            texture = new RenderTexture(size, size, 24)
            {
                name = "Warcasket preview",
                useMipMap = false,
                filterMode = FilterMode.Bilinear,
            };
            return texture;
        }

        private void ReleaseTexture()
        {
            if (texture == null) return;
            texture.Release();
            UnityEngine.Object.Destroy(texture);
            texture = null;
        }

        private void ClearPieces()
        {
            foreach (Apparel piece in pieces)
                if (!piece.Destroyed) piece.Destroy();
            pieces.Clear();
        }

        internal void Reset(Pawn pawn)
        {
            if (pieces.Count > 0) PiratesWarcasketAdapter.Current.WithoutApparelTraits(ClearPieces);
            mannequin = null;
            source = pawn;
            wornParts = Array.Empty<WarcasketPart>();
            appliedColors = null;
            renderedFacing = Rot4.Invalid;
            failed = false;
        }

        public void Dispose()
        {
            try { Reset(null); }
            finally { ReleaseTexture(); }
        }
    }
}
