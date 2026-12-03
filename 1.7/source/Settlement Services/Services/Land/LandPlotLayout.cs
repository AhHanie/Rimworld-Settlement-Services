using Verse;

namespace Settlement_Services.Services.Land
{
    internal enum LandPlotLayoutVersion
    {
        Rectangle,
        ExitPassage
    }

    internal readonly struct LandPlotLayout(LandPlotLayoutVersion version, int width, int length)
    {
        private const int PassageSize = 3;

        internal bool HasPassage => version == LandPlotLayoutVersion.ExitPassage;
        internal CellRect Purchased => new(0, 0, width, length);
        internal IntVec3 Center => Purchased.CenterCell;
        internal CellRect Band => new(0, length, width, PassageSize);
        internal CellRect Passage => new(Center.x - 1, length, PassageSize, PassageSize);
        internal CellRect Opening => new(Center.x - 1, length - 1, PassageSize, 1);
        internal IntVec3 MapSize => new(width, 1, length + (HasPassage ? PassageSize : 0));
        internal CellRect Ground => new(0, 0, width, MapSize.z);
        internal CellRect Arrival => CellRect.CenteredOn(Center, 1);

        internal bool Reserved(IntVec3 cell) => HasPassage && (Band.Contains(cell) || Opening.Contains(cell));

        internal bool OpeningSupport(IntVec3 cell) => HasPassage && cell.z == Opening.minZ
            && (cell.x == Opening.minX - 1 || cell.x == Opening.maxX + 1);

        internal static bool TryGet(LandPlotLayoutVersion version, IntVec3 size, out LandPlotLayout layout)
        {
            int length = size.z - (version == LandPlotLayoutVersion.ExitPassage ? PassageSize : 0);
            layout = new LandPlotLayout(version, size.x, length);
            return version is LandPlotLayoutVersion.Rectangle or LandPlotLayoutVersion.ExitPassage
                && size == layout.MapSize && LandPlotPolicy.ValidDimensions(size.x, length);
        }
    }
}
