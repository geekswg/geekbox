namespace GeekBox.DesktopLyricsHost
{
    internal sealed class RowRaster
    {
        public byte[] Mask;
        public int Width;
        public int Height;
        public int[] TokenEdges;
        public int TotalWidth;
    }

    internal sealed class LineRaster
    {
        public System.Collections.Generic.List<RowRaster> Rows;
        public int TotalWidth;
        public int MaxRowWidth;
    }
}
