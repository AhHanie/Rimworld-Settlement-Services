using System;
using Verse;

namespace Settlement_Services.Framework.Compat.GeologicalLandforms
{
    internal static class GeologicalLandformsAdapter
    {
        internal const string PackageId = "m00nl1ght.GeologicalLandforms";

        internal static bool Initialize()
        {
            if (!ModsConfig.IsActive(PackageId)) return false;

            try
            {
                GeologicalLandformsPlantGrowthPatch.Install();
                SupportLog.Info("Enabled Geological Landforms compatibility for settlement land plant growth.");
                return true;
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Geological Landforms compatibility could not be enabled: {ex}");
                return false;
            }
        }
    }
}
