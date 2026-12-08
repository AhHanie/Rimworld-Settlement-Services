using System;
using System.Linq;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Board;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Registry;
using Settlement_Services.Framework.Specialty;
using Settlement_Services.UI.JobBoard;
using Settlement_Services.Services.Stashing;
using Settlement_Services.Services.Land;
using Settlement_Services.Services.Royalty;
using Settlement_Services.Services.Transport;

namespace Settlement_Services.UI
{
    public class Dialog_SettlementServices : Window
    {
        private const float HeaderHeight = 42f;
        private const float HeaderGutter = 10f;
        private const float BadgeSize = 30f;
        private const float BadgeSpacing = 6f;
        private const float CategoryColumnWidth = 220f;
        private const float ServiceColumnX = CategoryColumnWidth + HeaderGutter;

        private enum Tab
        {
            Services,
            JobBoard
        }

        private readonly ServiceRequestSession contextTemplate;
        private readonly JobBoardTabPresenter boardPresenter;
        private readonly List<TabRecord> tabs = new List<TabRecord>();
        private Tab currentTab = Tab.Services;
        private ServiceCategoryDef selectedCategory;
        private Vector2 categoryScroll, serviceScroll;

        public override Vector2 InitialSize => ServiceWindowSizing.Main;
        public Settlement Settlement => contextTemplate.settlement;

        public Dialog_SettlementServices(ServiceRequestSession session)
        {
            contextTemplate = session;
            forcePause = true;
            absorbInputAroundWindow = true;
            doCloseX = true;
            selectedCategory = DefDatabase<ServiceCategoryDef>.AllDefsListForReading
                .Where(CategoryHasCandidates)
                .OrderBy(c => c.order)
                .FirstOrDefault();
            ServiceDiscoveryRecorder.RecordCandidates(session.settlement, session.channel);

            if (session.channel == RequestChannel.InPerson && session.caravan != null)
            {
                BoardOfferScheduler.EnsureInitialized(session.settlement);
                boardPresenter = new JobBoardTabPresenter(session, () => Close());
                tabs.Add(new TabRecord("SettlementServices.JobBoard.Tab.Services".Translate(), () => currentTab = Tab.Services, () => currentTab == Tab.Services));
                tabs.Add(new TabRecord("SettlementServices.JobBoard.Tab.JobBoard".Translate(), () => currentTab = Tab.JobBoard, () => currentTab == Tab.JobBoard));
            }
        }

        public override void DoWindowContents(Rect inRect)
        {
            DrawHeader(new Rect(0f, 0f, inRect.width, HeaderHeight));

            bool showCapacity = CaravanCapacityPreview.CanShowFor(contextTemplate);
            float capacityStripHeight = showCapacity ? CaravanCapacityDisplay.CompactHeight + HeaderGutter : 0f;
            float availableHeight = inRect.height - capacityStripHeight;

            float bodyTop = HeaderHeight + HeaderGutter;
            int feedDebt = SettlementServicesWorldComponent.Current.StableDebtFor(contextTemplate.settlement.ID);
            if (feedDebt > 0)
            {
                Rect debtRect = new Rect(0f, bodyTop, inRect.width, Text.LineHeight + 8f);
                Widgets.Label(new Rect(debtRect.x, debtRect.y, debtRect.width - 156f, debtRect.height),
                    "SettlementServices.Stabling.Debt".Translate(contextTemplate.settlement.LabelCap, feedDebt));
                if (contextTemplate.caravan != null && Widgets.ButtonText(new Rect(debtRect.xMax - 150f, debtRect.y, 150f, debtRect.height),
                    "SettlementServices.Stabling.PayDebt".Translate()))
                    SettlementServicesWorldComponent.Current.PayStableDebt(contextTemplate.settlement, contextTemplate.caravan);
                bodyTop = debtRect.yMax + HeaderGutter;
            }
            if (boardPresenter == null)
            {
                DrawServicesBody(new Rect(0f, bodyTop, inRect.width, availableHeight - bodyTop));
            }
            else
            {
                Rect frame = new Rect(0f, bodyTop + TabDrawer.TabHeight, inRect.width, availableHeight - bodyTop - TabDrawer.TabHeight);
                Widgets.DrawMenuSection(frame);
                TabDrawer.DrawTabs(frame, tabs);

                Rect content = frame.ContractedBy(8f);
                if (currentTab == Tab.JobBoard) boardPresenter.Draw(content);
                else DrawServicesBody(content);
            }

            if (showCapacity)
            {
                Rect stripRect = new Rect(0f, inRect.height - CaravanCapacityDisplay.CompactHeight, inRect.width, CaravanCapacityDisplay.CompactHeight);
                CaravanCapacityDisplay.Draw(stripRect, CaravanCapacityPreview.ForCurrent(contextTemplate));
            }
        }

        private void DrawServicesBody(Rect bodyRect)
        {
            if (selectedCategory == null || !CategoryHasCandidates(selectedCategory))
            {
                selectedCategory = DefDatabase<ServiceCategoryDef>.AllDefsListForReading
                    .Where(CategoryHasCandidates).OrderBy(c => c.order).FirstOrDefault();
                serviceScroll = Vector2.zero;
            }
            Rect categoryRect = new Rect(bodyRect.x, bodyRect.y, CategoryColumnWidth, bodyRect.height);
            Rect serviceRect = new Rect(ServiceColumnX, bodyRect.y, bodyRect.width - ServiceColumnX, bodyRect.height);
            DrawCategoryList(categoryRect);
            DrawServiceList(serviceRect);
        }

        private void DrawHeader(Rect rect)
        {
            Faction faction = Settlement?.Faction;
            DrawFactionBlock(new Rect(rect.x, rect.y, CategoryColumnWidth, rect.height), faction);
            DrawSpecialtyBlock(rect, faction);
        }

        private static void DrawFactionBlock(Rect rect, Faction faction)
        {
            if (faction == null)
            {
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(rect, "SettlementServices.Header.NoFaction".Translate());
                Text.Anchor = TextAnchor.UpperLeft;
                return;
            }

            Rect iconRect = new Rect(rect.x, rect.y + (rect.height - BadgeSize) / 2f, BadgeSize, BadgeSize);
            GUI.color = faction.Color;
            GUI.DrawTexture(iconRect, faction.def.FactionIcon);
            GUI.color = Color.white;

            Rect nameRect = new Rect(iconRect.xMax + 6f, rect.y, rect.xMax - iconRect.xMax - 6f, rect.height);
            Text.Anchor = TextAnchor.MiddleLeft;
            string factionName = faction.Name.CapitalizeFirst();
            string label = DebugSettings.godMode
                ? "SettlementServices.Header.FactionNameWithTechLevel".Translate(factionName, faction.def.techLevel.ToStringHuman()).Resolve()
                : factionName;
            Widgets.Label(nameRect, label.Truncate(nameRect.width));
            Text.Anchor = TextAnchor.UpperLeft;
        }

        private void DrawSpecialtyBlock(Rect rect, Faction faction)
        {
            string label = "SettlementServices.Header.SpecialtiesLabel".Translate();
            Rect labelRect = new Rect(ServiceColumnX, rect.y, Text.CalcSize(label).x, rect.height);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(labelRect, label);
            Text.Anchor = TextAnchor.UpperLeft;

            IReadOnlyList<SettlementSpecialtyDef> specialties = faction == null
                ? (IReadOnlyList<SettlementSpecialtyDef>)Array.Empty<SettlementSpecialtyDef>()
                : SettlementSpecialtyService.GetSpecialties(Settlement);
            DrawSpecialtyBadges(rect, labelRect.xMax + BadgeSpacing, specialties);
        }

        private void DrawSpecialtyBadges(Rect rect, float x, IReadOnlyList<SettlementSpecialtyDef> specialties)
        {
            if (specialties.Count == 0)
            {
                Rect statusRect = new Rect(x, rect.y, Mathf.Max(0f, rect.xMax - x), rect.height);
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(statusRect, "SettlementServices.Header.NoSpecialties".Translate());
                Text.Anchor = TextAnchor.UpperLeft;
                return;
            }

            float available = rect.xMax - x;
            int maxSlots = Mathf.Max(0, Mathf.FloorToInt((available + BadgeSpacing) / (BadgeSize + BadgeSpacing)));
            bool overflow = specialties.Count > maxSlots;
            int shown = overflow ? Mathf.Max(0, maxSlots - 1) : specialties.Count;

            for (int i = 0; i < shown; i++)
            {
                Rect badgeRect = new Rect(x, rect.y + (rect.height - BadgeSize) / 2f, BadgeSize, BadgeSize);
                DrawSpecialtyBadge(badgeRect, specialties[i]);
                x += BadgeSize + BadgeSpacing;
            }

            if (overflow)
            {
                Rect countRect = new Rect(x, rect.y + (rect.height - BadgeSize) / 2f, BadgeSize, BadgeSize);
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(countRect, "SettlementServices.Header.HiddenSpecialtyCount".Translate(specialties.Count - shown));
                Text.Anchor = TextAnchor.UpperLeft;
            }
        }

        private void DrawSpecialtyBadge(Rect rect, SettlementSpecialtyDef specialty)
        {
            Widgets.DrawHighlightIfMouseover(rect);

            Texture2D icon = ServiceUITextures.Resolve(specialty.iconTexPath);
            if (icon != null)
            {
                GUI.DrawTexture(rect, icon);
            }
            else
            {
                GUI.BeginGroup(rect);
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(new Rect(0f, 0f, rect.width, rect.height), specialty.LabelCap);
                Text.Anchor = TextAnchor.UpperLeft;
                Text.Font = GameFont.Small;
                GUI.EndGroup();
            }

            Settlement settlement = Settlement;
            TipSignal tip = new TipSignal(() => SettlementSpecialtyTooltip.Build(settlement, specialty), settlement.ID ^ specialty.shortHash);
            TooltipHandler.TipRegion(rect, tip);
        }

        private void DrawCategoryList(Rect rect)
        {
            List<ServiceCategoryDef> categories = DefDatabase<ServiceCategoryDef>.AllDefsListForReading
                .Where(CategoryHasCandidates)
                .OrderBy(c => c.order)
                .ToList();
            float rowHeight = 34f;
            Rect viewRect = new Rect(0f, 0f, rect.width - 16f, categories.Count * rowHeight);
            Widgets.BeginScrollView(rect, ref categoryScroll, viewRect);
            float y = 0f;
            foreach (ServiceCategoryDef category in categories)
            {
                Rect rowRect = new Rect(0f, y, viewRect.width, rowHeight - 2f);
                bool selected = category == selectedCategory;
                if (DrawSelectableRow(rowRect, category.LabelCap, ServiceUITextures.Resolve(category.iconTexPath), selected, false, null))
                    selectedCategory = category;
                y += rowHeight;
            }
            Widgets.EndScrollView();
        }

        private bool CategoryHasCandidates(ServiceCategoryDef category) =>
            SettlementServiceRegistry.ForCategory(category).Any(IsCandidate);

        private bool IsCandidate(SettlementServiceDef def) =>
            ServiceCandidacyService.IsCandidateForChannel(def, contextTemplate.settlement, contextTemplate.channel);

        private void DrawServiceList(Rect rect)
        {
            if (selectedCategory == null)
            {
                Widgets.NoneLabelCenteredVertically(rect, "SettlementServices.Label.NoServicesInCategory".Translate());
                return;
            }
            List<SettlementServiceDef> candidates = SettlementServiceRegistry.ForCategory(selectedCategory)
                .Where(IsCandidate)
                .OrderBy(d => d.label)
                .ToList();

            if (candidates.Count == 0)
            {
                Widgets.NoneLabelCenteredVertically(rect, "SettlementServices.Label.NoServicesInCategory".Translate());
                return;
            }

            float rowHeight = 56f;
            Rect viewRect = new Rect(0f, 0f, rect.width - 16f, candidates.Count * rowHeight);
            Widgets.BeginScrollView(rect, ref serviceScroll, viewRect);
            float y = 0f;
            foreach (SettlementServiceDef def in candidates)
            {
                Rect rowRect = new Rect(0f, y, viewRect.width, rowHeight - 4f);
                if (rowRect.y + rowHeight >= serviceScroll.y && rowRect.y <= serviceScroll.y + rect.height)
                    DrawServiceRow(rowRect, def);
                y += rowHeight;
            }
            Widgets.EndScrollView();
        }

        private void DrawServiceRow(Rect rect, SettlementServiceDef def)
        {
            bool unavailable = ServiceCandidacyService.TryGetUnavailableReason(def, contextTemplate.settlement, contextTemplate.caravan, out string reasonKey);
            if (!unavailable && LacksNegotiator && def.Worker is not RoyalTributeServiceWorker)
            {
                unavailable = true;
                reasonKey = NoNegotiatorKey;
            }
            Texture2D icon = ServiceUITextures.Resolve(def.iconTexPath ?? selectedCategory.iconTexPath);
            string tooltip = unavailable ? ServiceErrorFormatting.Format(reasonKey, def, contextTemplate.settlement) : null;
            if (DrawSelectableRow(rect, def.LabelCap, icon, false, unavailable, tooltip))
                OpenDetail(def);
        }

        private static bool DrawSelectableRow(Rect rect, string label, Texture2D icon, bool selected, bool grayedOut, string tooltip)
        {
            if (selected) Widgets.DrawOptionBackground(rect, true);
            else Widgets.DrawHighlightIfMouseover(rect);

            Rect content = rect;
            if (icon != null)
            {
                Rect iconRect = new Rect(content.x + 4f, content.y + (content.height - 24f) / 2f, 24f, 24f);
                Color prevColor = GUI.color;
                if (grayedOut) GUI.color = Color.gray;
                GUI.DrawTexture(iconRect, icon);
                GUI.color = prevColor;
                content.xMin = iconRect.xMax + 6f;
            }

            Color labelPrevColor = GUI.color;
            if (grayedOut) GUI.color = Color.gray;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(content, label);
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = labelPrevColor;

            if (!tooltip.NullOrEmpty()) TooltipHandler.TipRegion(rect, tooltip);

            bool clicked = Widgets.ButtonInvisible(rect);
            if (clicked) SoundDefOf.Click.PlayOneShotOnCamera();
            return clicked;
        }

        private const string NoNegotiatorKey = "SettlementServices.Command.NoNegotiator";

        private bool LacksNegotiator => contextTemplate.channel == RequestChannel.InPerson && contextTemplate.negotiator == null;

        private void OpenDetail(SettlementServiceDef def)
        {
            if (def.Worker is RoyalTributeServiceWorker)
            {
                RoyalTributeAccess.ChooseRecipient(def, contextTemplate);
                return;
            }
            if (def.Worker is LandPlotServiceWorker)
            {
                if (contextTemplate.channel == RequestChannel.InPerson && contextTemplate.caravan != null
                    && !Find.WindowStack.IsOpen<Dialog_SettlementLand>())
                    Find.WindowStack.Add(new Dialog_SettlementLand(contextTemplate.settlement, contextTemplate.caravan, this));
                return;
            }
            if (def.Worker is TransportServiceWorker)
            {
                if (contextTemplate.channel == RequestChannel.InPerson && contextTemplate.caravan != null
                    && !Find.WindowStack.IsOpen<Dialog_SettlementTransport>())
                    Find.WindowStack.Add(new Dialog_SettlementTransport(contextTemplate.settlement, contextTemplate.caravan, this));
                return;
            }
            if (def.Worker is StashServiceWorker)
            {
                if (contextTemplate.channel == RequestChannel.InPerson && contextTemplate.caravan != null
                    && !Find.WindowStack.IsOpen<Dialog_SettlementStash>())
                    Find.WindowStack.Add(new Dialog_SettlementStash(contextTemplate.settlement, contextTemplate.caravan));
                return;
            }
            if (Find.WindowStack.IsOpen<Dialog_ServiceRequestDetail>()) return;
            if (LacksNegotiator)
            {
                Messages.Message(NoNegotiatorKey.Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            var session = contextTemplate.channel == RequestChannel.Remote
                ? ServiceRequestSession.ForRemote(contextTemplate.settlement, contextTemplate.negotiator)
                : ServiceRequestSession.ForInPersonVisit(contextTemplate.settlement, contextTemplate.caravan);
            session.def = def;
            Find.WindowStack.Add(new Dialog_ServiceRequestDetail(session));
        }
    }
}
