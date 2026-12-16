using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Every bake setting of a frame video, in one place: what <see cref="FrameVideo"/> keeps from its importer's settings.
    /// It isn't serialized. The importer's fields and the frame video's fields keep their own names in the .meta file and the asset,
    /// and this carries them from one to the other, so a new setting is one field here, one on each side, and a test that fails until all three agree.
    /// </summary>
    internal struct FrameVideoBakeSettings
    {
        public int maxSize;
        public float frameRate;
        public FrameVideoFormat format;
        public FilterMode filterMode;
        public int blackThreshold;
        public FrameVideoWrap wrap;
        public FrameVideoLosslessPass losslessPass;
        public int compressionStrength;
        public bool interpolateMotion;
        public int motionBias;
        public FrameVideoMotionSearchRange motionSearchRange;
        public FrameVideoMotionBlockSize motionBlockSize;
        public int storedFrameInterval;
        public string encodedFromGuid;
        public int encodeQuality;
        public float encodeFrameRate;
        public float encodeExposure;
    }
}
