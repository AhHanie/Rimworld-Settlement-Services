using Settlement_Services.Framework.Compatibility;
using Settlement_Services.Services.Land;

namespace Settlement_Services.Framework.Compat.VehicleFramework
{
    internal sealed class VehicleFrameworkCompatibilityModule : ISettlementServicesCompatibilityModule, ILandPlotTransportProvider
    {
        internal const string Id = "vehicleframework";

        public string ModuleId => Id;

        public ICompatibilityAvailabilityRule AvailabilityRule => null;
        public ICompatibilityQuoteModifier QuoteModifier => null;
        public ICompatibilityCompletionObserver CompletionObserver => null;
        public ICompatibilitySettingsSection SettingsSection => null;
        public ICompatibilityCustodyLifecycle CustodyLifecycle { get; private set; }
        public ILandPlotTransport LandPlotTransport { get; private set; }

        public bool TryInitialize()
        {
            var land = new VehicleLandTransport();
            if (land.Available)
            {
                LandPlotTransport = land;
                land.Initialize();
            }
            if (VehicleFrameworkAdapter.VehiclePawnType == null) return LandPlotTransport != null;

            CustodyLifecycle = new VehicleFrameworkCustodyLifecycle();
            return true;
        }
    }
}
