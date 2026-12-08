using System.Collections.Generic;
using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Domain.Records
{
    internal sealed class StableBookingRecord : IExposable, ISuspendableThingHolder
    {
        // A service can open one booking. Its monotonically assigned job ID also identifies the booking.
        internal int JobId;
        internal int ProviderId;
        internal PlanetTile Tile = PlanetTile.Invalid;
        internal string ProviderLabel;
        internal int SourceId = -1;
        internal int ReturnId = -1;
        internal int StartTick = -1;
        internal int AccountedTick = -1;
        internal int QuotedTicks;
        internal int Prepayment;
        internal double IssuedValue;
        internal int Debt;
        internal bool Shortage;
        internal bool ShortageReported;
        internal bool ReadyForPickup;
        internal bool Recovering;
        internal bool Settled;
        internal List<int> Roster = new List<int>();
        internal List<StableFeedRecord> Feed = new List<StableFeedRecord>();
        internal ThingOwner<Pawn> Animals;

        public StableBookingRecord() => Animals = new ThingOwner<Pawn>(this);
        public bool IsContentsSuspended => true;
        public IThingHolder ParentHolder => SettlementServicesWorldComponent.Current;
        public ThingOwner GetDirectlyHeldThings() => Animals;
        public void GetChildHolders(List<IThingHolder> children) => ThingOwnerUtility.AppendThingHoldersFromThings(children, Animals);

        internal int Balance => StableFeedValue - Prepayment;
        private int StableFeedValue => Framework.Stabling.StableFeedAllocator.Silver(IssuedValue);

        public void ExposeData()
        {
            Scribe_Values.Look(ref JobId, "jobId");
            Scribe_Values.Look(ref ProviderId, "providerId");
            Scribe_Values.Look(ref Tile, "tile", PlanetTile.Invalid);
            Scribe_Values.Look(ref ProviderLabel, "providerLabel");
            Scribe_Values.Look(ref SourceId, "sourceId", -1);
            Scribe_Values.Look(ref ReturnId, "returnId", -1);
            Scribe_Values.Look(ref StartTick, "startTick", -1);
            Scribe_Values.Look(ref AccountedTick, "accountedTick", -1);
            Scribe_Values.Look(ref QuotedTicks, "quotedTicks");
            Scribe_Values.Look(ref Prepayment, "prepayment");
            Scribe_Values.Look(ref IssuedValue, "issuedValue");
            Scribe_Values.Look(ref Debt, "debt");
            Scribe_Values.Look(ref Shortage, "shortage");
            Scribe_Values.Look(ref ShortageReported, "shortageReported");
            Scribe_Values.Look(ref ReadyForPickup, "readyForPickup");
            Scribe_Values.Look(ref Recovering, "recovering");
            Scribe_Values.Look(ref Settled, "settled");
            Scribe_Collections.Look(ref Roster, "roster", LookMode.Value);
            Scribe_Collections.Look(ref Feed, "feed", LookMode.Deep);
            Scribe_Deep.Look(ref Animals, "animals", this);
            if (Scribe.mode != LoadSaveMode.PostLoadInit) return;
            Animals ??= new ThingOwner<Pawn>(this);
            Roster ??= new List<int>();
            Feed ??= new List<StableFeedRecord>();
            Feed.RemoveAll(feed => feed == null || feed.DefName.NullOrEmpty());
        }
    }

    internal sealed class StableFeedRecord : IExposable
    {
        internal string DefName;
        internal int Reserved;
        internal double UnitPrice;
        internal double Portions;

        public void ExposeData()
        {
            Scribe_Values.Look(ref DefName, "defName");
            Scribe_Values.Look(ref Reserved, "reserved");
            Scribe_Values.Look(ref UnitPrice, "unitPrice");
            Scribe_Values.Look(ref Portions, "portions");
        }
    }
}
