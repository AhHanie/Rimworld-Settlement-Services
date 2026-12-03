using Settlement_Services.Framework.Compatibility;

namespace Settlement_Services.Framework.Compat.IsoRimProjectZ
{
    internal sealed class ProjectZCompatibilityModule : ISettlementServicesCompatibilityModule
    {
        public string ModuleId => "isoRimProjectZ";
        public ICompatibilityAvailabilityRule AvailabilityRule => null;
        public ICompatibilityQuoteModifier QuoteModifier => null;
        public ICompatibilityCompletionObserver CompletionObserver => null;
        public ICompatibilitySettingsSection SettingsSection => null;
        public ICompatibilityCustodyLifecycle CustodyLifecycle => null;

        public bool TryInitialize() => ProjectZAdapter.Initialize();
    }
}
