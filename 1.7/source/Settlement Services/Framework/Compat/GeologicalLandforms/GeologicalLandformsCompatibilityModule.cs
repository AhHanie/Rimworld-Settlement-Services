using Settlement_Services.Framework.Compatibility;

namespace Settlement_Services.Framework.Compat.GeologicalLandforms
{
    internal sealed class GeologicalLandformsCompatibilityModule : ISettlementServicesCompatibilityModule
    {
        public string ModuleId => "geologicalLandforms";
        public ICompatibilityAvailabilityRule AvailabilityRule => null;
        public ICompatibilityQuoteModifier QuoteModifier => null;
        public ICompatibilityCompletionObserver CompletionObserver => null;
        public ICompatibilitySettingsSection SettingsSection => null;
        public ICompatibilityCustodyLifecycle CustodyLifecycle => null;

        public bool TryInitialize() => GeologicalLandformsAdapter.Initialize();
    }
}
