using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Compat.Pirates;
using Settlement_Services.Framework.Workers;

namespace Settlement_Services.Services.Warcasket
{
    internal static class WarcasketFitting
    {
        internal static bool TryCommit(ServiceJobContext ctx, Pawn pawn, WarcasketPart[] parts, IReadOnlyList<ReservationRecord> reservations)
        {
            PiratesWarcasketAdapter adapter = PiratesWarcasketAdapter.Current;
            var original = pawn.apparel.WornApparel.Select(apparel => (
                Apparel: apparel,
                Locked: pawn.apparel.IsLocked(apparel),
                Forced: pawn.outfits?.forcedHandler?.IsForced(apparel) == true)).ToList();
            List<Trait> originalTraits = pawn.story.traits.allTraits.ToList();
            var staged = new List<Apparel>();
            try
            {
                foreach (WarcasketPart part in parts)
                {
                    var piece = (Apparel)ThingMaker.MakeThing(part.Def);
                    staged.Add(piece);
                    if (!piece.PawnCanWear(pawn)) return false;
                    piece.SetColor(ctx.Job.warcasket.Colors.ForRole(part.Role));
                }

                foreach (var entry in original)
                    if (!ctx.Domain.TryBankHeldItemAsJobResult(ctx.Job.jobId, entry.Apparel)) return false;

                // Match the foundry's shell, helmet, and shoulder equip order.
                foreach (Apparel piece in staged)
                {
                    pawn.apparel.Wear(piece, dropReplacedApparel: false, locked: true);
                    if (!IsWornAndLocked(pawn, piece)) return false;
                }

                if (!staged.All(piece => IsWornAndLocked(pawn, piece)) || !adapter.ShellEffectsApplied(pawn, parts[0].Def))
                    return false;
                if (!ctx.Domain.TryConsumeReservedStockBatch(ctx.Job.jobId, reservations)) return false;

                ctx.Job.warcasket.committed = true;
                return true;
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Job {ctx.Job.jobId}: warcasket fitting failed for {pawn}: {ex}");
                return false;
            }
            finally
            {
                if (!ctx.Job.warcasket.committed)
                {
                    Recover(ctx, () => adapter.WithoutApparelTraits(() =>
                    {
                        foreach (Apparel piece in staged)
                        {
                            Recover(ctx, () =>
                            {
                                if (pawn.apparel.WornApparel.Contains(piece)) pawn.apparel.Remove(piece);
                            });
                            Recover(ctx, () => { if (!piece.Destroyed) piece.Destroy(); });
                        }
                        foreach (var entry in original)
                            Recover(ctx, () => RestoreApparel(ctx, pawn, entry.Apparel, entry.Locked, entry.Forced));
                    }));
                    RestoreTraits(ctx, pawn.story.traits, originalTraits);
                }
            }
        }

        private static bool IsWornAndLocked(Pawn pawn, Apparel piece) =>
            !piece.Destroyed && pawn.apparel.WornApparel.Contains(piece) && pawn.apparel.IsLocked(piece);

        private static void RestoreApparel(ServiceJobContext ctx, Pawn pawn, Apparel apparel, bool locked, bool forced)
        {
            if (apparel.Destroyed) return;
            try
            {
                if (!pawn.apparel.WornApparel.Contains(apparel) && pawn.apparel.CanWearWithoutDroppingAnything(apparel.def))
                {
                    if (ctx.Domain.IsInItemCustody(apparel)) ctx.Domain.TryUnbankJobResult(ctx.Job.jobId, apparel);
                    if (apparel.holdingOwner == null) pawn.apparel.Wear(apparel, dropReplacedApparel: false, locked: locked);
                }
            }
            finally
            {
                if (pawn.apparel.WornApparel.Contains(apparel))
                {
                    if (locked) pawn.apparel.Lock(apparel);
                    else pawn.apparel.Unlock(apparel);
                    pawn.outfits?.forcedHandler?.SetForced(apparel, forced);
                }
                else if (!apparel.Destroyed && apparel.holdingOwner == null && !ctx.Domain.TryAddJobResult(ctx.Job.jobId, apparel))
                    SupportLog.Error($"Job {ctx.Job.jobId}: could not preserve {apparel} after warcasket rollback.");
            }
        }

        private static void RestoreTraits(ServiceJobContext ctx, TraitSet traits, List<Trait> original)
        {
            foreach (Trait added in traits.allTraits.Where(trait => trait.sourceGene == null && !original.Contains(trait)).ToList())
                Recover(ctx, () => traits.RemoveTrait(added, unsuppressConflicts: true));
            foreach (Trait removed in original.Where(trait => trait.sourceGene == null && !traits.allTraits.Contains(trait)))
                Recover(ctx, () => traits.GainTrait(removed, suppressConflicts: true));
            Recover(ctx, traits.RecalculateSuppression);
        }

        private static void Recover(ServiceJobContext ctx, Action action)
        {
            try { action(); }
            catch (Exception ex) { SupportLog.Error($"Job {ctx.Job.jobId}: error while rolling back warcasket fitting: {ex}"); }
        }
    }
}
