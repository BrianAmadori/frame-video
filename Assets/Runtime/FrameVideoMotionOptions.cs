namespace Brian.FrameVideo
{
    /// <summary>The longest motion a motion bake looks for between two stored frames.</summary>
    public enum FrameVideoMotionSearchRange
    {
        /// <summary>Up to 16 pixels each way. Enough for most smoke, liquid and filmed motion.</summary>
        Pixels16 = 16,

        /// <summary>Up to 32 pixels each way, for fast motion. The search takes about 2 to 4 times longer.</summary>
        Pixels32 = 32,
    }

    /// <summary>The size of the blocks a motion field stores one vector for.</summary>
    public enum FrameVideoMotionBlockSize
    {
        /// <summary>8x8 pixel blocks, which follow motion closely.</summary>
        Pixels8 = 8,

        /// <summary>16x16 pixel blocks: a field a quarter the size, which follows motion less closely.</summary>
        Pixels16 = 16,
    }
}
