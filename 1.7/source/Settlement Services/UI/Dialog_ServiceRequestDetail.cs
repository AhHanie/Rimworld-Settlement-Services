using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.Sound;
using Settlement_Services.Domain;
using Settlement_Services.Framework;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Delivery;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Validation;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Services.Construction;
using Settlement_Services.Services.Crafting;
using Settlement_Services.Services.Genetics;
using Settlement_Services.Services.Market;
using Settlement_Services.Services.Warcasket;
using Settlement_Services.UI.Warcasket;

namespace Settlement_Services.UI
{
    public class Dialog_ServiceRequestDetail : Window
    {
        private readonly ServiceRequestSession session;
        private readonly List<CraftingCommissionRecipe> craftingEligibleRecipes;
        private readonly List<ThingDef> buildingEligibleBuildings;
        private readonly bool isLocalMarket;
        private readonly LocalMarketServiceWorker marketWorker;
        private readonly WarcasketCustomizationPanel warcasketPanel;
        private Vector2 scrollPosition;
        private float scrollHeight;
        private string quantityBuffer;
        private string crafterCountBuffer;
        private readonly Dictionary<string, string> materialInputBuffers = new Dictionary<string, string>();

        private List<ServiceDisplayOption> sharedDisplayOptions;

        private const int MaxDisplayedCrafterWorkloads = 6;
        private const float CapacityStripGap = 4f;
        private const float WarcasketFooterHeight = 24f;

        private static readonly Vector2 DefaultSize = new Vector2(700f, 620f);

        public override Vector2 InitialSize => craftingEligibleRecipes != null || warcasketPanel != null
            ? ServiceWindowSizing.MainClampedToScreen
            : DefaultSize;

        public Dialog_ServiceRequestDetail(ServiceRequestSession session)
        {
            this.session = session;
            forcePause = true;
            absorbInputAroundWindow = true;
            doCloseX = true;

            if (session.def.Worker is CraftingCommissionServiceWorker)
                craftingEligibleRecipes = CraftingCommissionCatalog.EligibleRecipes(session.settlement).ToList();

            if (session.def.Worker is BuildingCommissionServiceWorker)
                buildingEligibleBuildings = BuildingCommissionCatalog.EligibleBuildings(session.settlement).ToList();

            if (session.def.Worker is WarcasketEntombmentServiceWorker)
                warcasketPanel = new WarcasketCustomizationPanel();

            marketWorker = session.def.Worker as LocalMarketServiceWorker;
            isLocalMarket = marketWorker != null;

            if (session.def.requireExplicitPriorityTier && session.selectedTierKey == null)
                session.selectedTierKey = session.def.priorityTiers.Find(t => t.isDefaultTier)?.key;
        }

        public override void PostClose()
        {
            warcasketPanel?.Dispose();
            base.PostClose();
        }

        public override void DoWindowContents(Rect inRect)
        {
            bool isCrafting = craftingEligibleRecipes != null;
            bool isConstruction = buildingEligibleBuildings != null;
            var warcasket = session.def.Worker as WarcasketEntombmentServiceWorker;
            List<StockInputRow> stockRows = isCrafting || warcasket != null ? new List<StockInputRow>() : ServiceStockInputPicker.BuildRows(session);

            sharedDisplayOptions = null;
            bool showCapacity = CaravanCapacityPreview.CanShowFor(session);
            float capacityStripHeight = showCapacity ? CaravanCapacityDisplay.Height + CapacityStripGap : 0f;

            float footerHeight = 45f + (warcasket == null ? 0f : WarcasketFooterHeight);
            Rect bodyRect = new Rect(inRect.x, inRect.y, inRect.width, inRect.height - footerHeight - capacityStripHeight);
            Rect viewRect = new Rect(0f, 0f, bodyRect.width - 16f, Mathf.Max(bodyRect.height, scrollHeight));
            Widgets.BeginScrollView(bodyRect, ref scrollPosition, viewRect);

            Rect contentRect = viewRect;
            contentRect.height = 99999f;
            var listing = new Listing_Standard();
            listing.maxOneColumn = true;
            listing.Begin(contentRect);

            if (isCrafting || warcasket != null) Text.Font = GameFont.Medium;
            listing.Label(session.def.LabelCap);
            Text.Font = GameFont.Small;
            listing.Label(session.def.description);
            listing.GapLine();

            if (session.def.targetRule != ServiceTargetRule.None && session.caravan != null) DrawTargetSection(listing);
            if (session.def.EffectiveBatchMode == ServiceBatchMode.Quantity) DrawQuantitySection(listing);
            if (isCrafting) DrawCraftingCommissionSection(listing);
            if (isConstruction) DrawConstructionCommissionSection(listing);
            if (isLocalMarket) DrawLocalMarketSection(listing);

            CraftingMaterialPreview craftingMaterialPreview = isCrafting && session.caravan != null
                ? CraftingMaterialPreviewBuilder.Build(session)
                : null;

            if (isCrafting) DrawCraftingProductionPlanSection(listing);
            if (isCrafting) DrawCraftingMaterialsSection(listing, craftingMaterialPreview);
            if (isConstruction) DrawConstructionPlanSection(listing);
            if (stockRows.Count > 0) DrawStockInputSection(listing, stockRows);
            if (!session.def.priorityTiers.NullOrEmpty()) DrawTierSection(listing);
            if (isCrafting) DrawCraftingCrafterSection(listing);
            if (warcasket == null) DrawOptionsSection(listing);
            if (warcasket != null)
            {
                warcasketPanel.Draw(listing, session, warcasket);
                stockRows = ServiceStockInputPicker.BuildRows(session);
                ServiceStockInputPicker.ApplyTo(session, stockRows, clearStale: true);
                if (stockRows.Count > 0) DrawStockInputSection(listing, stockRows, allowDirectEntry: true);
                foreach (string line in warcasket.MaterialSummary(session.BuildRequest())) listing.Label(line);
            }
            DrawWorkerSummarySection(listing);
            StableBookingUi.DrawSelection(listing, session);
            ServicePodDeliveryUi.Draw(listing, session, isCrafting || isConstruction, this);

            listing.GapLine();
            SettlementServiceQuote quote = SettlementServiceOrchestrator.RequestQuote(session.BuildRequest(), session.def);
            DrawQuote(listing, quote);
            ServicePodDeliveryUi.DrawStats(listing, session, quote);

            scrollHeight = listing.CurHeight;
            listing.End();
            Widgets.EndScrollView();

            if (showCapacity)
            {
                Rect stripRect = new Rect(inRect.x, bodyRect.yMax + CapacityStripGap, inRect.width, CaravanCapacityDisplay.Height);
                CaravanCapacityDisplay.Draw(stripRect, CaravanCapacityPreview.ForPurchase(session, quote, sharedDisplayOptions));
            }

            DrawBottomButtons(inRect, quote);
        }

        private void DrawTargetSection(Listing_Standard listing)
        {
            List<Thing> snapshot = session.targets.ToList();
            for (int i = 0; i < snapshot.Count; i++)
            {
                Thing member = snapshot[i];
                Rect row = listing.GetRect(24f);
                if (member is Pawn selectedPawn)
                {
                    Rect infoRect = new Rect(row.xMax - 24f - 4f - 24f, row.y, 24f, 24f);
                    Rect nameRect = new Rect(row.x, row.y, infoRect.x - row.x - 4f, row.height);
                    string pawnText = session.def.Worker is GrowthVatChildServiceWorker ? GrowthVatPawnText.SelectedTargetText(selectedPawn) : selectedPawn.LabelCap;
                    Widgets.LabelEllipses(nameRect, pawnText);
                    TooltipHandler.TipRegion(nameRect, pawnText);
                    Widgets.InfoCardButton(infoRect.x, infoRect.y, selectedPawn);
                }
                else if ((session.def.Worker is SurrogacyServiceWorker || session.def.Worker is GrowthVatEmbryoServiceWorker) && member is HumanEmbryo selectedEmbryo)
                {
                    Rect infoRect = new Rect(row.xMax - 24f - 4f - 24f, row.y, 24f, 24f);
                    Rect nameRect = new Rect(row.x, row.y, infoRect.x - row.x - 4f, row.height);
                    Widgets.LabelEllipses(nameRect, member.LabelCap);
                    TooltipHandler.TipRegion(nameRect, member.LabelCap);
                    TooltipHandler.TipRegion(infoRect, "SettlementServices.Button.InspectEmbryoGenesDesc".Translate());
                    if (Widgets.ButtonImage(infoRect, TexButton.Info))
                        Find.WindowStack.Add(new Dialog_EmbryoGenes(selectedEmbryo));
                }
                else
                {
                    Widgets.Label(new Rect(row.x, row.y, row.width - 24f, row.height), member.LabelCap);
                }
                if (Widgets.ButtonText(new Rect(row.xMax - 24f, row.y, 24f, 24f), "-"))
                {
                    session.RemoveTargetAt(i);
                    session.selectedOptionKeys.Clear();
                }
            }

            if (session.targets.Count == 0)
            {
                Widgets.Label(listing.GetRect(24f), "SettlementServices.Label.NoTargetSelected".Translate());
            }

            bool batchTargets = session.def.EffectiveBatchMode == ServiceBatchMode.Targets;
            bool underMax = session.def.maxBatchCount <= 0 || session.targets.Count < session.def.maxBatchCount;
            bool canAddMore = (batchTargets || session.targets.Count == 0) && underMax;
            if (warcasketPanel != null && !canAddMore) return;

            Color prevColor = GUI.color;
            if (!canAddMore) GUI.color = Color.gray;
            string addLabel = session.targets.Count == 0 ? "SettlementServices.Label.Target".Translate() : "SettlementServices.Button.AddGroupMember".Translate();
            if (listing.ButtonText(addLabel) && canAddMore)
            {
                ServiceCaravanTargetSelector.OpenTargetPicker(session, thing =>
                {
                    session.AddTarget(thing);
                    session.selectedOptionKeys.Clear();
                });
            }
            GUI.color = prevColor;

            if (session.def.defName == LodgingServiceDefName && session.caravan != null)
                DrawAddAllEligibleGuestsButton(listing);
        }

        private const string LodgingServiceDefName = "SettlementService_Lodging";

        private void DrawAddAllEligibleGuestsButton(Listing_Standard listing)
        {
            var excluded = new HashSet<Thing>(session.targets);
            IEnumerable<Thing> eligible = ServiceCaravanTargetSelector.EligibleTargets(session.caravan, session.def.targetRule)
                .Where(t => !excluded.Contains(t));

            List<Thing> additional = session.def.maxBatchCount > 0
                ? eligible.Take(Mathf.Max(0, session.def.maxBatchCount - session.targets.Count)).ToList()
                : eligible.ToList();

            Color prevColor = GUI.color;
            bool canAdd = additional.Count > 0;
            if (!canAdd) GUI.color = Color.gray;
            if (listing.ButtonText("SettlementServices.Button.AddAllEligibleGuests".Translate()) && canAdd)
            {
                foreach (Thing thing in additional) session.AddTarget(thing);
                session.selectedOptionKeys.Clear();
            }
            GUI.color = prevColor;
        }

        private void DrawQuantitySection(Listing_Standard listing)
        {
            int max = session.def.maxBatchCount > 0 ? session.def.maxBatchCount : int.MaxValue;

            Rect row = listing.GetRect(28f);
            Rect labelRect = new Rect(row.x, row.y, row.width - 116f, row.height);
            Rect minusRect = new Rect(row.xMax - 108f, row.y, 28f, 28f);
            Rect amountRect = new Rect(row.xMax - 72f, row.y, 44f, 28f);
            Rect plusRect = new Rect(row.xMax - 28f, row.y, 28f, 28f);

            Widgets.Label(labelRect, "SettlementServices.Label.Quantity".Translate());
            if (Widgets.ButtonText(minusRect, "-") && session.quantity > 1) session.quantity--;

            if (quantityBuffer == null || !int.TryParse(quantityBuffer, out int bufferedValue) || bufferedValue != session.quantity)
                quantityBuffer = session.quantity.ToString();
            Widgets.TextFieldNumeric(amountRect, ref session.quantity, ref quantityBuffer, 1, max);

            if (Widgets.ButtonText(plusRect, "+") && session.quantity < max) session.quantity++;

            listing.Gap(4f);
        }

        private void DrawCraftingCommissionSection(Listing_Standard listing)
        {
            listing.Label("SettlementServices.Label.CommissionedItems".Translate());

            List<CraftingCommissionLine> lines = session.craftingCommissionLines;
            if (lines.Count == 0)
            {
                listing.Label("SettlementServices.Label.NoCommissionItemsYet".Translate());
            }
            else
            {
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    CraftingCommissionLine line = lines[i];
                    RecipeNode node = CraftingRecipeDependencyIndex.NodeFor(line.Identity);
                    if (node == null) { lines.RemoveAt(i); continue; }
                    CraftingCommissionRecipe recipe = node.recipe;

                    ThingDef stuff = recipe.Kind == CraftingRecipeKind.Vanilla
                        ? (line.stuffDefName != null ? DefDatabase<ThingDef>.GetNamedSilentFail(line.stuffDefName) : null)
                        : recipe.FixedOutputStuff;

                    Rect row = listing.GetRect(28f);
                    if ((lines.Count - 1 - i) % 2 == 0) Widgets.DrawAltRect(row);
                    Widgets.DrawHighlightIfMouseover(row);
                    Rect iconRect = new Rect(row.x, row.y, 28f, 28f);
                    Def iconDef = recipe.Kind == CraftingRecipeKind.Vanilla ? (Def)recipe.VanillaRecipeDef : recipe.primaryOutput;
                    Widgets.DefIcon(iconRect, iconDef, stuff, drawPlaceholder: true);

                    int displayCount = recipe.Kind == CraftingRecipeKind.Vanilla
                        ? line.count
                        : recipe.ProductCountPerExecution(recipe.primaryOutput) * line.count;
                    string materialSuffix = stuff != null ? $" ({stuff.LabelCap})" : string.Empty;
                    string label = $"{recipe.label}{materialSuffix} x{displayCount}";
                    Rect labelRect = new Rect(iconRect.xMax + 6f, row.y, row.width - 28f - 6f - 28f, row.height);
                    TextAnchor prevAnchor = Text.Anchor;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Widgets.LabelEllipses(labelRect, label);
                    Text.Anchor = prevAnchor;
                    TooltipHandler.TipRegion(labelRect, label);

                    Rect removeRect = new Rect(row.xMax - 24f, row.y, 24f, 24f);
                    if (Widgets.ButtonText(removeRect, "-")) lines.RemoveAt(i);
                    TooltipHandler.TipRegion(removeRect, "SettlementServices.Button.RemoveCommissionItem".Translate());

                    listing.Gap(4f);
                }
            }

            if (listing.ButtonText("SettlementServices.Button.AddCommissionItem".Translate()))
                Find.WindowStack.Add(new Dialog_CraftingCommissionItemPicker(session, CraftingCommissionCatalog.EligibleRecipes(session.settlement).ToList(), AddOrMergeCommissionLine));

            listing.Gap();
        }

        private void AddOrMergeCommissionLine(CraftingCommissionLine line)
        {
            CraftingCommissionLine existing = session.craftingCommissionLines
                .Find(l => l.recipeKind == line.recipeKind && l.recipeDefName == line.recipeDefName && l.stuffDefName == line.stuffDefName);
            if (existing != null) existing.count += line.count;
            else session.craftingCommissionLines.Add(line);
        }

        private void DrawConstructionCommissionSection(Listing_Standard listing)
        {
            listing.Label("SettlementServices.Label.CommissionedBuildings".Translate());

            List<BuildingCommissionLine> lines = session.buildingCommissionLines;
            if (lines.Count == 0)
            {
                listing.Label("SettlementServices.Label.NoConstructionItemsYet".Translate());
            }
            else
            {
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    BuildingCommissionLine line = lines[i];
                    ThingDef building = DefDatabase<ThingDef>.GetNamedSilentFail(line.buildingDefName);
                    if (building == null) { lines.RemoveAt(i); continue; }
                    ThingDef stuff = line.stuffDefName != null ? DefDatabase<ThingDef>.GetNamedSilentFail(line.stuffDefName) : null;

                    Rect row = listing.GetRect(28f);
                    Rect iconRect = new Rect(row.x, row.y, 28f, 28f);
                    Widgets.DefIcon(iconRect, building, stuff, drawPlaceholder: true);

                    string materialSuffix = stuff != null ? $" ({stuff.LabelCap})" : string.Empty;
                    string label = $"{building.LabelCap}{materialSuffix} x{line.count}";
                    Rect labelRect = new Rect(iconRect.xMax + 6f, row.y, row.width - 28f - 6f - 28f, row.height);
                    TextAnchor prevAnchor = Text.Anchor;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Widgets.Label(labelRect, label);
                    Text.Anchor = prevAnchor;

                    Rect removeRect = new Rect(row.xMax - 24f, row.y, 24f, 24f);
                    if (Widgets.ButtonText(removeRect, "-")) lines.RemoveAt(i);
                    TooltipHandler.TipRegion(removeRect, "SettlementServices.Button.RemoveCommissionItem".Translate());

                    listing.Gap(4f);
                }
            }

            if (listing.ButtonText("SettlementServices.Button.AddCommissionItem".Translate()))
                Find.WindowStack.Add(new Dialog_BuildingCommissionItemPicker(session, BuildingCommissionCatalog.EligibleBuildings(session.settlement).ToList(), AddOrMergeBuildingLine));

            listing.Gap();
        }

        private void AddOrMergeBuildingLine(BuildingCommissionLine line)
        {
            BuildingCommissionLine existing = session.buildingCommissionLines
                .Find(l => l.buildingDefName == line.buildingDefName && l.stuffDefName == line.stuffDefName);
            if (existing != null) existing.count += line.count;
            else session.buildingCommissionLines.Add(line);
        }

        private void DrawConstructionPlanSection(Listing_Standard listing)
        {
            if (session.buildingCommissionLines.Count == 0) return;
            if (!BuildingCommissionPlanner.TryPlan(session.settlement, session.buildingCommissionLines, out BuildingCommissionPlan plan, out _)) return;

            listing.Label("SettlementServices.Label.ConstructionBill".Translate());
            listing.Label("SettlementServices.Label.ConstructionBillExplanation".Translate());
            foreach (CraftingMaterialRequirement raw in plan.rawMaterials)
            {
                ThingDef thingDef = DefDatabase<ThingDef>.GetNamedSilentFail(raw.thingDefName);
                string label = thingDef != null ? thingDef.LabelCap.ToString() : raw.thingDefName;
                listing.Label("SettlementServices.Label.RawMaterialLine".Translate(label, raw.amount));
            }
            listing.Label("SettlementServices.Label.ConstructionWorkload".Translate(plan.workTicks.ToStringTicksToPeriod()));

            listing.Gap();
        }

        private void DrawLocalMarketSection(Listing_Standard listing)
        {
            listing.Label(marketWorker.GoodsHeadingKey.Translate());

            List<MarketCatalogRow> rows = marketWorker.GetSortedRows(session.settlement);
            if (rows.Count == 0)
            {
                listing.Label(marketWorker.NoGoodsLabelKey.Translate());
                listing.Gap();
                return;
            }

            int? lastGroup = null;
            foreach (MarketCatalogRow row in rows)
            {
                if (lastGroup != row.groupOrder)
                {
                    if (lastGroup != null) listing.Gap(4f);
                    listing.Label(row.groupLabelKey.Translate());
                    lastGroup = row.groupOrder;
                }
                DrawLocalMarketRow(listing, row);
            }

            listing.Gap(4f);
            DrawLocalMarketCartSummary(listing);
            listing.Gap();
        }

        private void DrawLocalMarketRow(Listing_Standard listing, MarketCatalogRow row)
        {
            int current = session.marketCartLines.Find(l => l.thingDefName == row.thingDef.defName)?.count ?? 0;
            int max = row.availableStock;

            Rect rowRect = listing.GetRect(28f);
            Rect iconRect = new Rect(rowRect.x, rowRect.y, 28f, 28f);
            Widgets.DefIcon(iconRect, row.thingDef, drawPlaceholder: true);

            Rect minusRect = new Rect(rowRect.xMax - 90f, rowRect.y, 24f, 24f);
            Rect amountRect = new Rect(rowRect.xMax - 60f, rowRect.y, 36f, 24f);
            Rect plusRect = new Rect(rowRect.xMax - 24f, rowRect.y, 24f, 24f);

            Rect labelRect = new Rect(iconRect.xMax + 6f, rowRect.y, minusRect.x - iconRect.xMax - 12f, rowRect.height);

            TextAnchor prevAnchor = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(labelRect, "SettlementServices.Label.MarketRowLabel".Translate(row.thingDef.LabelCap, row.availableStock, row.unitPrice));
            Text.Anchor = prevAnchor;

            string defName = row.thingDef.defName;
            int step = Event.current.control ? 100 : Event.current.shift ? 10 : 1;
            string adjustTip = "SettlementServices.Button.MarketAdjustTip".Translate();

            TooltipHandler.TipRegion(minusRect, adjustTip);
            TooltipHandler.TipRegion(plusRect, adjustTip);

            if (Widgets.ButtonText(minusRect, "-") && current > 0) SetMarketCartCount(defName, Math.Max(0, current - step));

            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(amountRect, current.ToString());
            Text.Anchor = prevAnchor;

            if (Widgets.ButtonText(plusRect, "+") && current < max) SetMarketCartCount(defName, current + Math.Min(step, max - current));

            listing.Gap(4f);
        }

        private void SetMarketCartCount(string thingDefName, int count)
        {
            MarketCartLine existing = session.marketCartLines.Find(l => l.thingDefName == thingDefName);
            if (count <= 0)
            {
                if (existing != null) session.marketCartLines.Remove(existing);
                return;
            }

            if (existing != null) existing.count = count;
            else session.marketCartLines.Add(new MarketCartLine(thingDefName, count));
        }

        private void DrawLocalMarketCartSummary(Listing_Standard listing)
        {
            if (session.marketCartLines.Count == 0)
            {
                listing.Label("SettlementServices.Label.MarketCartEmpty".Translate());
                return;
            }

            listing.Label("SettlementServices.Label.MarketCart".Translate());
            foreach (MarketCartLine line in session.marketCartLines)
            {
                ThingDef thingDef = DefDatabase<ThingDef>.GetNamedSilentFail(line.thingDefName);
                string label = thingDef != null ? thingDef.LabelCap.ToString() : line.thingDefName;
                listing.Label("SettlementServices.Label.MarketCartLine".Translate(label, line.count));
            }
        }

        private void DrawCraftingProductionPlanSection(Listing_Standard listing)
        {
            if (session.craftingCommissionLines.Count == 0) return;
            if (!CraftingProductionPlanner.TryPlan(session.settlement, session.craftingCommissionLines, session.playerSuppliedInputs, session.craftingCrafterCount, out CraftingProductionPlan plan, out _)) return;

            List<CraftingProductionOperation> intermediateOperations = plan.operations.Where(o => !o.producesFinalResult).ToList();
            if (intermediateOperations.Count == 0 && plan.rawMaterials.Count == 0) return;

            listing.Label("SettlementServices.Label.ProductionPlan".Translate());

            var operationCells = new List<ServiceLineGridCell>();
            foreach (CraftingProductionOperation op in intermediateOperations)
            {
                RecipeNode node = CraftingRecipeDependencyIndex.NodeFor(op.Identity);
                ThingDef output = node?.recipe?.primaryOutput;
                string label = output != null ? output.LabelCap.ToString() : op.recipeDefName;
                operationCells.Add(new ServiceLineGridCell("SettlementServices.Label.IntermediateOperation".Translate(label, op.executions), output));
            }
            ServiceLineGrid.Draw(listing, operationCells, 260f, 3, 26f);

            if (plan.rawMaterials.Count > 0)
            {
                listing.Label("SettlementServices.Label.RawMaterials".Translate());
                var rawCells = new List<ServiceLineGridCell>();
                foreach (CraftingMaterialRequirement raw in plan.rawMaterials)
                {
                    ThingDef thingDef = DefDatabase<ThingDef>.GetNamedSilentFail(raw.thingDefName);
                    string label = thingDef != null ? thingDef.LabelCap.ToString() : raw.thingDefName;
                    rawCells.Add(new ServiceLineGridCell("SettlementServices.Label.RawMaterialLine".Translate(label, raw.amount), thingDef));
                }
                ServiceLineGrid.Draw(listing, rawCells, 200f, 3, 26f);
            }

            listing.Gap();
        }

        private void DrawCraftingMaterialsSection(Listing_Standard listing, CraftingMaterialPreview preview)
        {
            if (preview == null || preview.rows.Count == 0) return;

            listing.Label("SettlementServices.Label.CraftingMaterialsFromCaravan".Translate());
            listing.Label("SettlementServices.Label.CraftingMaterialsFromCaravanExplanation".Translate());
            if (!preview.planValid) listing.Label("SettlementServices.Label.CraftingMaterialsPlanBlocked".Translate());

            foreach (CraftingMaterialPreviewRow row in preview.rows) DrawCraftingMaterialRow(listing, row);

            listing.Gap();
        }

        private void DrawCraftingMaterialRow(Listing_Standard listing, CraftingMaterialPreviewRow row)
        {
            int max = Mathf.Min(row.required, row.carried);
            Rect rowRect = listing.GetRect(28f);

            Rect iconRect = new Rect(rowRect.x, rowRect.y, 28f, 28f);
            Widgets.DefIcon(iconRect, row.thingDef, drawPlaceholder: true);

            float labelWidth = Mathf.Max(130f, rowRect.width * 0.26f);
            float infoWidth = Mathf.Max(150f, rowRect.width * 0.24f);
            Rect labelRect = new Rect(iconRect.xMax + 6f, rowRect.y, labelWidth, rowRect.height);
            Rect infoRect = new Rect(labelRect.xMax + 6f, rowRect.y, infoWidth, rowRect.height);
            Rect minusRect = new Rect(infoRect.xMax + 6f, rowRect.y, 24f, 24f);
            Rect amountRect = new Rect(minusRect.xMax + 2f, rowRect.y, 36f, 24f);
            Rect plusRect = new Rect(amountRect.xMax + 2f, rowRect.y, 24f, 24f);
            Rect settlementRect = new Rect(plusRect.xMax + 6f, rowRect.y, rowRect.xMax - plusRect.xMax - 6f, rowRect.height);

            TextAnchor prevAnchor = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleLeft;
            bool prevWordWrap = Text.WordWrap;
            Text.WordWrap = false;
            Widgets.LabelEllipses(labelRect, row.thingDef.LabelCap);
            Widgets.LabelEllipses(infoRect, "SettlementServices.Label.CraftingMaterialRequiredCarried".Translate(row.required, row.carried));
            Text.WordWrap = prevWordWrap;
            TooltipHandler.TipRegion(labelRect, row.thingDef.LabelCap);
            Widgets.Label(settlementRect, row.blocking
                ? "SettlementServices.Label.CraftingMaterialAdditionalNeeded".Translate()
                : "SettlementServices.Label.CraftingMaterialSettlementSupplies".Translate(row.settlementSupplied));
            Text.Anchor = prevAnchor;

            if (Widgets.ButtonText(minusRect, "-") && row.playerSupplied > 0)
                CraftingMaterialPreviewBuilder.SetPlayerSupplied(session, row.thingDef, row.playerSupplied - 1);

            string bufferKey = row.thingDef.defName;
            materialInputBuffers.TryGetValue(bufferKey, out string buffer);
            if (buffer == null || !int.TryParse(buffer, out int bufferedValue) || bufferedValue != row.playerSupplied)
                buffer = row.playerSupplied.ToString();
            int fieldValue = row.playerSupplied;
            Widgets.TextFieldNumeric(amountRect, ref fieldValue, ref buffer, 0, max);
            materialInputBuffers[bufferKey] = buffer;
            if (fieldValue != row.playerSupplied)
                CraftingMaterialPreviewBuilder.SetPlayerSupplied(session, row.thingDef, fieldValue);

            if (Widgets.ButtonText(plusRect, "+") && row.playerSupplied < max)
                CraftingMaterialPreviewBuilder.SetPlayerSupplied(session, row.thingDef, row.playerSupplied + 1);

            listing.Gap(4f);
        }

        private void DrawStockInputSection(Listing_Standard listing, List<StockInputRow> stockRows, bool allowDirectEntry = false)
        {
            listing.Label("SettlementServices.Label.SuppliedInputs".Translate());
            bool changed = false;
            foreach (StockInputRow row in stockRows)
            {
                int max = Math.Min(row.availableInCaravan, row.requirement.amount);
                Rect rowRect = listing.GetRect(24f);
                Rect labelRect = new Rect(rowRect.x, rowRect.y, rowRect.width - 96f, rowRect.height);
                Rect minusRect = new Rect(rowRect.xMax - 90f, rowRect.y, 24f, 24f);
                Rect amountRect = new Rect(rowRect.xMax - 60f, rowRect.y, 36f, 24f);
                Rect plusRect = new Rect(rowRect.xMax - 24f, rowRect.y, 24f, 24f);

                Widgets.Label(labelRect, $"{row.thingDef.LabelCap} (0-{max})");
                if (Widgets.ButtonText(minusRect, "-") && row.suppliedAmount > 0) { row.suppliedAmount--; changed = true; }
                if (allowDirectEntry)
                {
                    string key = row.thingDef.defName;
                    materialInputBuffers.TryGetValue(key, out string buffer);
                    if (buffer == null || !int.TryParse(buffer, out int bufferedValue) || bufferedValue != row.suppliedAmount)
                        buffer = row.suppliedAmount.ToString();
                    int previous = row.suppliedAmount;
                    Widgets.TextFieldNumeric(amountRect, ref row.suppliedAmount, ref buffer, 0, max);
                    materialInputBuffers[key] = buffer;
                    changed |= row.suppliedAmount != previous;
                }
                else
                {
                    TextAnchor prevAnchor = Text.Anchor;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    Widgets.Label(amountRect, row.suppliedAmount.ToString());
                    Text.Anchor = prevAnchor;
                }
                if (Widgets.ButtonText(plusRect, "+") && row.suppliedAmount < max) { row.suppliedAmount++; changed = true; }

                listing.Gap(4f);
            }
            if (changed) ServiceStockInputPicker.ApplyTo(session, stockRows);
        }

        private void DrawTierSection(Listing_Standard listing)
        {
            listing.Label((session.def.priorityTierHeaderKey ?? "SettlementServices.Label.PriorityTier").Translate());
            if (!session.def.requireExplicitPriorityTier
                && listing.RadioButton("SettlementServices.Label.BaselineTier".Translate(), session.selectedTierKey == null))
                SetSelectedTier(null);
            foreach (ServicePriorityTierDef tier in session.def.priorityTiers)
            {
                bool goodwillMet = tier.minimumGoodwill == int.MinValue
                    || (session.settlement?.Faction?.PlayerGoodwill ?? 0) >= tier.minimumGoodwill;
                if (listing.RadioButton(tier.label, session.selectedTierKey == tier.key, 0f, null, null, !goodwillMet) && goodwillMet)
                    SetSelectedTier(tier.key);
                if (!goodwillMet)
                    listing.SubLabel("SettlementServices.Label.PriorityTierMinimumGoodwill".Translate(tier.minimumGoodwill), 1f);
            }
        }

        private void SetSelectedTier(string tierKey)
        {
            if (session.selectedTierKey == tierKey) return;
            session.selectedTierKey = tierKey;
            PruneStaleOptionSelections();
        }

        private void PruneStaleOptionSelections()
        {
            if (session.def.Worker.UsesPerTargetOptionSelections)
            {
                for (int i = 0; i < session.targets.Count; i++)
                    PruneOptionSelections(session.targets[i], session.OptionsForTarget(i));
            }
            else
            {
                PruneOptionSelections(session.targets.FirstOrDefault(), session.selectedOptionKeys);
            }
        }

        private const int MaxOptionPruningIterations = 4;

        private void PruneOptionSelections(Thing target, List<string> selectedKeys)
        {
            for (int iteration = 0; iteration < MaxOptionPruningIterations && selectedKeys.Count > 0; iteration++)
            {
                var ctx = new SettlementServiceContext(SettlementServicesWorldComponent.Current, session.settlement, null, target, session.caravan, selectedKeys, session.selectedTierKey);
                var validKeys = new HashSet<string>(session.def.Worker.GetDisplayOptions(ctx).Select(o => o.key));
                int before = selectedKeys.Count;
                selectedKeys.RemoveAll(k => !validKeys.Contains(k));
                if (selectedKeys.Count == before) break;
            }
        }

        private void DrawCraftingCrafterSection(Listing_Standard listing)
        {
            if (session.craftingCommissionLines.Count == 0) return;
            if (!CraftingProductionPlanner.TryPlan(session.settlement, session.craftingCommissionLines, session.playerSuppliedInputs, 1, out CraftingProductionPlan referencePlan, out _)) return;

            int maxCrafters = Mathf.Max(1, referencePlan.operations.Sum(o => o.executions));
            session.craftingCrafterCount = Mathf.Clamp(session.craftingCrafterCount, 1, maxCrafters);

            Rect row = listing.GetRect(28f);
            Rect labelRect = new Rect(row.x, row.y, row.width - 116f, row.height);
            Rect minusRect = new Rect(row.xMax - 108f, row.y, 28f, 28f);
            Rect amountRect = new Rect(row.xMax - 72f, row.y, 44f, 28f);
            Rect plusRect = new Rect(row.xMax - 28f, row.y, 28f, 28f);

            Widgets.Label(labelRect, "SettlementServices.Label.CrafterCount".Translate());
            if (Widgets.ButtonText(minusRect, "-") && session.craftingCrafterCount > 1) session.craftingCrafterCount--;

            if (crafterCountBuffer == null || !int.TryParse(crafterCountBuffer, out int bufferedValue) || bufferedValue != session.craftingCrafterCount)
                crafterCountBuffer = session.craftingCrafterCount.ToString();
            Widgets.TextFieldNumeric(amountRect, ref session.craftingCrafterCount, ref crafterCountBuffer, 1, maxCrafters);

            if (Widgets.ButtonText(plusRect, "+") && session.craftingCrafterCount < maxCrafters) session.craftingCrafterCount++;

            listing.Gap(4f);

            if (!CraftingProductionPlanner.TryPlan(session.settlement, session.craftingCommissionLines, session.playerSuppliedInputs, session.craftingCrafterCount, out CraftingProductionPlan staffedPlan, out _)) return;

            int highestAssignedWorkTicks = staffedPlan.assignedCrafterWorkTicks.Count > 0 ? staffedPlan.assignedCrafterWorkTicks.Max() : 0;

            ServiceLineGrid.Draw(listing, new List<ServiceLineGridCell>
            {
                new ServiceLineGridCell("SettlementServices.Label.CraftingAssignedCrafters".Translate(staffedPlan.crafterCount)),
                new ServiceLineGridCell("SettlementServices.Label.CraftingLongestWorkload".Translate(highestAssignedWorkTicks.ToStringTicksToPeriod())),
                new ServiceLineGridCell("SettlementServices.Label.CraftingBilledCrafterDays".Translate(staffedPlan.billedCrafterDays))
            }, 250f, 3, Text.LineHeight + 2f);

            if (staffedPlan.crafterCount > 1 && staffedPlan.crafterCount <= MaxDisplayedCrafterWorkloads)
            {
                var workloadCells = new List<ServiceLineGridCell>();
                for (int i = 0; i < staffedPlan.assignedCrafterWorkTicks.Count; i++)
                    workloadCells.Add(new ServiceLineGridCell("SettlementServices.Label.CrafterWorkloadLine".Translate(i + 1, staffedPlan.assignedCrafterWorkTicks[i].ToStringTicksToPeriod())));
                ServiceLineGrid.Draw(listing, workloadCells, 220f, 3, Text.LineHeight + 2f);
            }

            listing.Gap();
        }

        private void DrawOptionsSection(Listing_Standard listing)
        {
            if (session.def.Worker.UsesPerTargetOptionSelections) DrawPerTargetOptionsSection(listing);
            else DrawSharedOptionsSection(listing);
        }

        private void DrawSharedOptionsSection(Listing_Standard listing)
        {
            Thing primaryTarget = session.targets.FirstOrDefault();
            var ctx = new SettlementServiceContext(SettlementServicesWorldComponent.Current, session.settlement, null, primaryTarget, session.caravan, session.selectedOptionKeys, session.selectedTierKey);
            List<ServiceDisplayOption> options = session.def.Worker.GetDisplayOptions(ctx).ToList();
            sharedDisplayOptions = options;
            DrawOptionsForList(listing, options, session.selectedOptionKeys);
        }

        private void DrawPerTargetOptionsSection(Listing_Standard listing)
        {
            if (session.targets.Count == 0)
            {
                listing.Label("SettlementServices.Label.NoTargetsForPerTargetOptions".Translate());
                return;
            }

            bool firstTarget = true;
            for (int i = 0; i < session.targets.Count; i++)
            {
                Thing target = session.targets[i];
                List<string> optionKeys = session.OptionsForTarget(i);
                var ctx = new SettlementServiceContext(SettlementServicesWorldComponent.Current, session.settlement, null, target, session.caravan, optionKeys, session.selectedTierKey);
                List<ServiceDisplayOption> options = session.def.Worker.GetDisplayOptions(ctx).ToList();
                if (options.Count == 0) continue;

                if (!firstTarget) listing.GapLine();
                firstTarget = false;

                DrawPerTargetOptionsHeading(listing, target, i);
                DrawOptionsForList(listing, options, optionKeys);
            }
        }

        private void DrawPerTargetOptionsHeading(Listing_Standard listing, Thing target, int index)
        {
            bool showApply = session.targets.Count >= 2;
            Rect row = listing.GetRect(24f);

            Rect labelRect = showApply ? new Rect(row.x, row.y, row.width - 190f, row.height) : row;
            DrawTargetHeadingLabel(labelRect, "SettlementServices.Label.PerTargetOptionsHeading".Translate(target.LabelCap), target);

            if (!showApply) return;

            Rect buttonRect = new Rect(row.xMax - 184f, row.y, 184f, row.height);
            if (Widgets.ButtonText(buttonRect, "SettlementServices.Button.ApplyOptionsToAllGuests".Translate()))
                ApplyGuestOptionsToAllOtherTargets(index);
        }

        private static void DrawTargetHeadingLabel(Rect rect, string text, Thing target)
        {
            TextAnchor prevAnchor = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleLeft;
            if (target is Pawn pawn)
            {
                float textWidth = Mathf.Min(Text.CalcSize(text).x, Mathf.Max(0f, rect.width - 28f));
                Rect textRect = new Rect(rect.x, rect.y, textWidth, rect.height);
                Widgets.LabelEllipses(textRect, text);
                TooltipHandler.TipRegion(textRect, text);
                Widgets.InfoCardButton(textRect.xMax + 4f, rect.y + (rect.height - 24f) / 2f, pawn);
            }
            else
            {
                Widgets.Label(rect, text);
            }
            Text.Anchor = prevAnchor;
        }

        private void ApplyGuestOptionsToAllOtherTargets(int sourceIndex)
        {
            List<string> sourceKeys = new List<string>(session.OptionsForTarget(sourceIndex));
            bool anySkipped = false;

            for (int i = 0; i < session.targets.Count; i++)
            {
                if (i == sourceIndex) continue;

                List<string> destKeys = session.OptionsForTarget(i);
                destKeys.Clear();
                destKeys.AddRange(sourceKeys);

                int before = destKeys.Count;
                PruneOptionSelections(session.targets[i], destKeys);
                if (destKeys.Count < before) anySkipped = true;
            }

            if (anySkipped)
                Messages.Message("SettlementServices.Message.GuestOptionsSkippedForSomeGuests".Translate(), MessageTypeDefOf.CautionInput, historical: false);
        }

        private void DrawOptionsForList(Listing_Standard listing, List<ServiceDisplayOption> options, List<string> selectedKeys)
        {
            if (options.Count == 0) return;

            bool firstGroup = true;
            foreach (IGrouping<string, ServiceDisplayOption> group in options.GroupBy(o => o.groupKey))
            {
                if (!firstGroup) listing.GapLine();
                firstGroup = false;

                if (group.Key == null)
                {
                    foreach (ServiceDisplayOption option in group)
                    {
                        bool selected = selectedKeys.Contains(option.key);
                        bool newSelected = selected;
                        listing.CheckboxLabeled(option.label, ref newSelected, option.description);
                        if (newSelected && !selected) selectedKeys.Add(option.key);
                        else if (!newSelected && selected) selectedKeys.Remove(option.key);
                    }
                    continue;
                }

                listing.Label(group.Key.Translate());
                List<ServiceDisplayOption> groupOptions = group.ToList();
                if (groupOptions[0].pawnPreview != null)
                {
                    foreach (ServiceDisplayOption option in groupOptions)
                        DrawPawnCandidateRow(listing, option, selectedKeys, groupOptions[0].allowMultipleSelectionInGroup ? null : groupOptions);
                    continue;
                }

                if (groupOptions[0].allowMultipleSelectionInGroup)
                {
                    DrawCheckboxColumn(listing, groupOptions, selectedKeys);
                    continue;
                }

                int columnCount = Mathf.Max(1, groupOptions[0].groupColumnCount);
                if (columnCount == 1) DrawRadioColumn(listing, groupOptions, selectedKeys);
                else DrawRadioGrid(listing, groupOptions, columnCount, selectedKeys);
            }
        }

        private const float CandidatePortraitSize = 56f;
        private const float CandidateRowHeight = 64f;
        private static readonly Vector2 CandidatePortraitVector = new Vector2(CandidatePortraitSize, CandidatePortraitSize);

        private static void DrawPawnCandidateRow(Listing_Standard listing, ServiceDisplayOption option, List<string> selectedKeys, List<ServiceDisplayOption> singleChoiceGroup)
        {
            Pawn pawn = option.pawnPreview;
            Rect rowRect = listing.GetRect(CandidateRowHeight);
            bool selected = selectedKeys.Contains(option.key);

            Widgets.DrawOptionBackground(rowRect, selected);

            Rect portraitRect = new Rect(rowRect.x + 4f, rowRect.y + (rowRect.height - CandidatePortraitSize) / 2f, CandidatePortraitSize, CandidatePortraitSize);
            GUI.DrawTexture(portraitRect, PortraitsCache.Get(pawn, CandidatePortraitVector, Rot4.South));

            Rect infoButtonRect = new Rect(rowRect.xMax - 28f, rowRect.y + (rowRect.height - 24f) / 2f, 24f, 24f);
            Widgets.InfoCardButton(infoButtonRect.x, infoButtonRect.y, pawn);

            Rect textRect = new Rect(portraitRect.xMax + 8f, rowRect.y, infoButtonRect.x - portraitRect.xMax - 12f, rowRect.height);
            TextAnchor prevAnchor = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(textRect.TopHalf(), pawn.LabelShortCap);
            Widgets.Label(textRect.BottomHalf(), option.description);
            Text.Anchor = prevAnchor;

            if (!option.description.NullOrEmpty()) TooltipHandler.TipRegion(rowRect, option.description);

            Rect clickRect = new Rect(rowRect.x, rowRect.y, infoButtonRect.x - rowRect.x, rowRect.height);
            if (Widgets.ButtonInvisible(clickRect))
            {
                if (singleChoiceGroup != null)
                {
                    if (selected) return;
                    foreach (ServiceDisplayOption other in singleChoiceGroup) selectedKeys.Remove(other.key);
                    selectedKeys.Add(option.key);
                }
                else if (selected) selectedKeys.Remove(option.key);
                else selectedKeys.Add(option.key);
                SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            }
        }

        private void DrawCheckboxColumn(Listing_Standard listing, List<ServiceDisplayOption> group, List<string> selectedKeys)
        {
            foreach (ServiceDisplayOption option in group)
            {
                bool selected = selectedKeys.Contains(option.key);
                bool newSelected = selected;
                listing.CheckboxLabeled(option.label, ref newSelected, option.description);
                if (newSelected && !selected)
                {
                    if (!option.conflictingOptionKeys.NullOrEmpty())
                        selectedKeys.RemoveAll(k => option.conflictingOptionKeys.Contains(k));
                    selectedKeys.Add(option.key);
                }
                else if (!newSelected && selected)
                {
                    selectedKeys.Remove(option.key);
                }
            }
        }

        private void DrawRadioColumn(Listing_Standard listing, List<ServiceDisplayOption> group, List<string> selectedKeys)
        {
            foreach (ServiceDisplayOption option in group)
            {
                bool selected = selectedKeys.Contains(option.key);
                Rect rowRect = listing.GetRect(Text.LineHeight);
                bool clicked = DrawRadioOption(rowRect, option, selected);
                listing.Gap(listing.verticalSpacing);
                if (clicked && !selected) SelectOnly(group, option, selectedKeys);
            }
        }

        private void DrawRadioGrid(Listing_Standard listing, List<ServiceDisplayOption> group, int columnCount, List<string> selectedKeys)
        {
            int rowCount = Mathf.CeilToInt(group.Count / (float)columnCount);
            float rowHeight = Text.LineHeight + listing.verticalSpacing;
            Rect grid = listing.GetRect(rowCount * rowHeight);
            float columnWidth = (grid.width - Listing.ColumnSpacing * (columnCount - 1)) / columnCount;

            for (int i = 0; i < group.Count; i++)
            {
                int column = i / rowCount;
                int row = i % rowCount;
                Rect cellRect = new Rect(grid.x + column * (columnWidth + Listing.ColumnSpacing), grid.y + row * rowHeight, columnWidth, Text.LineHeight);

                ServiceDisplayOption option = group[i];
                bool selected = selectedKeys.Contains(option.key);
                if (DrawRadioOption(cellRect, option, selected) && !selected) SelectOnly(group, option, selectedKeys);
            }
        }

        private void SelectOnly(List<ServiceDisplayOption> group, ServiceDisplayOption option, List<string> selectedKeys)
        {
            foreach (ServiceDisplayOption other in group) selectedKeys.Remove(other.key);
            selectedKeys.Add(option.key);
        }

        private void DrawWorkerSummarySection(Listing_Standard listing)
        {
            List<Thing> targets = session.targets;
            bool showPerTargetHeader = targets.Count > 1;
            bool perTargetOptions = session.def.Worker.UsesPerTargetOptionSelections;
            bool any = false;

            for (int i = 0; i < targets.Count; i++)
            {
                Thing target = targets[i];
                List<string> optionKeys = perTargetOptions ? session.OptionsForTarget(i) : session.selectedOptionKeys;
                var ctx = new SettlementServiceContext(SettlementServicesWorldComponent.Current, session.settlement, null, target, session.caravan, optionKeys, session.selectedTierKey);
                List<string> lines = session.def.Worker.GetDisplaySummaryLines(ctx).ToList();
                if (lines.Count == 0) continue;

                listing.Gap();
                any = true;
                if (showPerTargetHeader)
                {
                    if (target is Pawn) DrawTargetHeadingLabel(listing.GetRect(24f), target.LabelCap, target);
                    else listing.Label(target.LabelCap);
                }
                foreach (string line in lines) listing.Label(line);
            }

            if (!any && targets.Count == 0)
            {
                var ctx = new SettlementServiceContext(SettlementServicesWorldComponent.Current, session.settlement, null, null, session.caravan, session.selectedOptionKeys, session.selectedTierKey);
                List<string> lines = session.def.Worker.GetDisplaySummaryLines(ctx).ToList();
                if (lines.Count > 0)
                {
                    listing.Gap();
                    foreach (string line in lines) listing.Label(line);
                }
            }
        }

        private const float OptionIconSize = 24f;
        private const float OptionIconGap = 4f;

        private static bool DrawRadioOption(Rect rowRect, ServiceDisplayOption option, bool selected)
        {
            Texture2D icon = ServiceUITextures.Resolve(option.iconTexPath);
            return icon == null ? Widgets.RadioButtonLabeled(rowRect, option.label, selected) : IconRadioButton(rowRect, option.label, icon, option.iconColor, selected);
        }

        private static bool IconRadioButton(Rect rowRect, string label, Texture2D icon, Color? iconColor, bool active)
        {
            Rect iconRect = new Rect(rowRect.x, rowRect.y + (rowRect.height - OptionIconSize) / 2f, OptionIconSize, OptionIconSize);
            Rect labelRect = new Rect(rowRect.x + OptionIconSize + OptionIconGap, rowRect.y, rowRect.width - OptionIconSize - OptionIconGap, rowRect.height);

            Color previousColor = GUI.color;
            if (iconColor.HasValue) GUI.color = iconColor.Value;
            Widgets.DrawTextureFitted(iconRect, icon, 1f);
            GUI.color = previousColor;

            bool clickedLabel = Widgets.RadioButtonLabeled(labelRect, label, active);
            bool clickedIcon = Widgets.ButtonInvisible(iconRect) && !clickedLabel;
            if (clickedIcon && !active) SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            return clickedLabel || clickedIcon;
        }

        private void DrawQuote(Listing_Standard listing, SettlementServiceQuote quote)
        {
            if (!quote.IsValid)
            {
                Color prevColor = GUI.color;
                GUI.color = ColorLibrary.RedReadable;
                foreach (string errorKey in quote.validationErrors) listing.Label(ServiceErrorFormatting.Format(errorKey, session.def, session.settlement));
                if (quote.Stabling?.Uncovered.Length > 0)
                    listing.Label("SettlementServices.Stabling.UncoveredAnimals".Translate(StableBookingUi.Names(quote.Stabling.Uncovered)));
                GUI.color = prevColor;
                return;
            }

            bool isBatchedFuelTopUp = quote.unitCount > 1 && session.def.defName == "SettlementService_VehicleFuelTopUp";
            foreach (ServiceLineItem lineItem in quote.lineItems)
            {
                if (isBatchedFuelTopUp && lineItem.labelKey == "SettlementServices.LineItem.VehicleFuelTopUp")
                    listing.Label("SettlementServices.Label.VehicleFuelBatchSurcharge".Translate(lineItem.amount));
                else
                    listing.Label($"{lineItem.DisplayLabel}: {lineItem.amount}");
            }

            if (quote.Warcasket != null)
                listing.Label("SettlementServices.Warcasket.LaborSubtotal".Translate(quote.BaseCost - quote.Warcasket.materialCost));

            if (quote.unitCount > 1)
            {
                bool perUnitCostsDiffer = quote.perUnitQuotes.Count > 1
                    && quote.perUnitQuotes.Select(u => u.totalCost).Distinct().Count() > 1;
                if (perUnitCostsDiffer)
                {
                    foreach (ServiceUnitQuote unitQuote in quote.perUnitQuotes)
                    {
                        string label = unitQuote.targetLabel ?? (unitQuote.unitIndex + 1).ToString();
                        listing.Label("SettlementServices.Label.PerTargetPrice".Translate(label, unitQuote.totalCost));
                    }
                }
                else
                {
                    listing.Label("SettlementServices.Label.UnitPrice".Translate(quote.unitCount, quote.unitPrice));
                }
            }

            if (quote.Stabling != null) listing.Label(StableBookingUi.QuoteDetails(quote));
            if (quote.Warcasket == null)
            {
                listing.Label("SettlementServices.Label.TotalCost".Translate(quote.totalCost));
                if (!isLocalMarket && !session.def.hideExpectedDuration) listing.Label(ExpectedDurationLabel(quote));
            }
        }

        private TaggedString ExpectedDurationLabel(SettlementServiceQuote quote) =>
            (session.def.durationLabelKey ?? "SettlementServices.Label.ExpectedDuration").Translate(quote.expectedDurationTicks.ToStringTicksToPeriod());

        private void DrawBottomButtons(Rect inRect, SettlementServiceQuote quote)
        {
            const float gap = 10f;
            const float minWidth = 120f;
            const float padding = 24f;

            string[] labels =
            {
                "CancelButton".Translate(),
                "SettlementServices.Button.PayInSilver".Translate(),
                "SettlementServices.Button.Barter".Translate(),
            };

            float[] widths = labels.Select(l => Mathf.Max(minWidth, Text.CalcSize(l).x + padding)).ToArray();
            float totalWidth = widths.Sum() + gap * (widths.Length - 1);
            if (totalWidth > inRect.width)
            {
                float scale = (inRect.width - gap * (widths.Length - 1)) / widths.Sum();
                for (int i = 0; i < widths.Length; i++) widths[i] *= scale;
                totalWidth = inRect.width;
            }

            float x = inRect.xMax - totalWidth;
            float y = inRect.yMax - 35f;
            Rect cancelRect = new Rect(x, y, widths[0], 35f);
            Rect silverRect = new Rect(cancelRect.xMax + gap, y, widths[1], 35f);
            Rect barterRect = new Rect(silverRect.xMax + gap, y, widths[2], 35f);

            if (quote.IsValid && quote.Warcasket != null)
            {
                float summaryY = y - WarcasketFooterHeight;
                float columnWidth = (inRect.width - gap) * 0.5f;
                Widgets.LabelEllipses(new Rect(inRect.x, summaryY, columnWidth, WarcasketFooterHeight),
                    "SettlementServices.Label.TotalCost".Translate(quote.totalCost));
                if (!session.def.hideExpectedDuration)
                    Widgets.LabelEllipses(new Rect(inRect.x + columnWidth + gap, summaryY, columnWidth, WarcasketFooterHeight), ExpectedDurationLabel(quote));
            }

            if (Widgets.ButtonText(cancelRect, labels[0])) Close();

            bool targetOk = session.def.targetRule == ServiceTargetRule.None || session.targets.Count > 0;
            bool prevEnabled = GUI.enabled;
            GUI.enabled = quote.IsValid && targetOk && RequiredOptionsSatisfied();
            if (Widgets.ButtonText(silverRect, labels[1])) ServiceConfirmationFlow.TryConfirm(session, quote, this);
            bool podBlocksBarter = session.podDelivery.enabled;
            GUI.enabled = GUI.enabled && !podBlocksBarter;
            if (Widgets.ButtonText(barterRect, labels[2])) OpenBarter();
            if (podBlocksBarter) TooltipHandler.TipRegion(barterRect, ServicePodDeliveryPlanner.RequiresSilverKey.Translate());
            GUI.enabled = prevEnabled;
        }

        private void OpenBarter()
        {
            bool IsRequestReady() => (session.def.targetRule == ServiceTargetRule.None || session.targets.Count > 0) && RequiredOptionsSatisfied();
            Find.WindowStack.Add(new Dialog_ServiceBarter(session, this, IsRequestReady, sharedDisplayOptions));
        }

        private bool RequiredOptionsSatisfied()
        {
            if (session.def.Worker is WarcasketEntombmentServiceWorker warcasket)
                return warcasket.OptionsReady(session.BuildRequest());

            if (session.def.Worker.UsesPerTargetOptionSelections)
            {
                return session.targets.Count > 0
                    && Enumerable.Range(0, session.targets.Count).All(i => TargetOptionsSatisfied(session.targets[i], session.OptionsForTarget(i)));
            }

            Thing primaryTarget = session.targets.FirstOrDefault();
            return TargetOptionsSatisfied(primaryTarget, session.selectedOptionKeys);
        }

        private bool TargetOptionsSatisfied(Thing target, List<string> optionKeys)
        {
            var ctx = new SettlementServiceContext(SettlementServicesWorldComponent.Current, session.settlement, null, target, session.caravan, optionKeys, session.selectedTierKey);
            List<ServiceDisplayOption> options = session.def.Worker.GetDisplayOptions(ctx).ToList();
            List<ServiceDisplayOption> requiredOptions = options.Where(o => !o.isOptional).ToList();
            if (requiredOptions.Count == 0) return true;

            bool anySelected = requiredOptions.Any(o => optionKeys.Contains(o.key));
            bool groupsSatisfied = requiredOptions.Where(o => o.groupKey != null).GroupBy(o => o.groupKey)
                .All(g => g.Any(o => optionKeys.Contains(o.key)));
            return anySelected && groupsSatisfied;
        }
    }
}
