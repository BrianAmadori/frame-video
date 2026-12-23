using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public unsafe class FrameVideoMotionTests
    {
        const int Bc1TextureFormat = 10;

        /// <summary>Returns an opaque red image, where <paramref name="red"/>(x, y) gives each pixel's value.</summary>
        static byte[] Image(int width, int height, Func<int, int, int> red)
        {
            byte[] pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    pixels[i] = (byte)red(x, y);
                    pixels[i + 3] = 255;
                }
            }

            return pixels;
        }

        /// <summary>Returns an opaque image with seeded noise in every color channel.</summary>
        static byte[] Noise(int width, int height, int seed)
        {
            Random random = new Random(seed);
            byte[] pixels = new byte[width * height * 4];
            random.NextBytes(pixels);
            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }

            return pixels;
        }

        /// <summary>Returns <paramref name="source"/> moved by (dx, dy), with its edges repeated.</summary>
        static byte[] Moved(byte[] source, int width, int height, int dx, int dy)
        {
            byte[] moved = new byte[source.Length];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int sx = Math.Min(Math.Max(x - dx, 0), width - 1);
                    int sy = Math.Min(Math.Max(y - dy, 0), height - 1);
                    Buffer.BlockCopy(source, (sy * width + sx) * 4, moved, (y * width + x) * 4, 4);
                }
            }

            return moved;
        }

        static int Sad(byte[] a, byte[] b, int width, int height, int x0, int y0, int size, int vx, int vy)
        {
            fixed (byte* pa = a, pb = b)
            {
                return FrameVideoMotion.Sad(pa, pb, width, height, x0, y0, size, vx, vy);
            }
        }

        [Test]
        public void Sad_WholePixelVector_MatchesTheMovedRamp()
        {
            // B is A moved right by 2, so its red is 4(x - 2).
            byte[] a = Image(32, 8, (x, y) => 4 * x);
            byte[] b = Image(32, 8, (x, y) => 4 * Math.Max(x - 2, 0));

            // v = (2, 0): A at x - 1 and B at x + 1 are both 4x - 4.
            Assert.AreEqual(0, Sad(a, b, 32, 8, 8, 0, 8, 2, 0));

            // v = (0, 0): 4x against 4x - 8, so 8 x 64.
            Assert.AreEqual(512, Sad(a, b, 32, 8, 8, 0, 8, 0, 0));
        }

        [Test]
        public void Sad_HalfPixelVector_AveragesNeighbors()
        {
            // At x - 0.5, (4x - 4 + 4x + 1) >> 1 = 4x - 2.
            byte[] a = Image(32, 8, (x, y) => 4 * x);
            // At x + 0.5, (4x - 8 + 4x - 4 + 1) >> 1 = 4x - 6.
            byte[] b = Image(32, 8, (x, y) => 4 * Math.Max(x - 2, 0));

            // v = (1, 0): 4 per pixel over 64 pixels.
            Assert.AreEqual(256, Sad(a, b, 32, 8, 8, 0, 8, 1, 0));
        }

        static void SearchAll(byte[] a, byte[] b, int width, int height, int blockSize, int searchRange, sbyte[] vectorsX, sbyte[] vectorsY)
        {
            int padding = FrameVideoMotion.FullPadding(blockSize, searchRange);
            int quarterPadding = FrameVideoMotion.QuarterPadding(blockSize, searchRange);
            int paddedWidth = width + 2 * padding, quarterWidth = width / 4, paddedQuarterWidth = quarterWidth + 2 * quarterPadding;
            byte[] paddedA = Padded(a, width, height, padding), paddedB = Padded(b, width, height, padding);
            byte[] paddedQuarterA = Padded(Quarter(a, width, height), quarterWidth, height / 4, quarterPadding);
            byte[] paddedQuarterB = Padded(Quarter(b, width, height), quarterWidth, height / 4, quarterPadding);
            int gridHeight = FrameVideoMotion.GridSize(height, blockSize);

            fixed (byte* pa = paddedA, pb = paddedB, pqa = paddedQuarterA, pqb = paddedQuarterB)
            fixed (sbyte* px = vectorsX, py = vectorsY)
            {
                byte* originA = pa + (padding * paddedWidth + padding) * 4, originB = pb + (padding * paddedWidth + padding) * 4;
                byte* quarterA = pqa + (quarterPadding * paddedQuarterWidth + quarterPadding) * 4, quarterB = pqb + (quarterPadding * paddedQuarterWidth + quarterPadding) * 4;
                for (int row = 0; row < gridHeight; row++)
                {
                    FrameVideoMotion.SearchRow(originA, originB, quarterA, quarterB, width, height, blockSize, searchRange, row, px, py);
                }
            }
        }

        static byte[] Quarter(byte[] plane, int width, int height)
        {
            byte[] quarter = new byte[plane.Length / 16];
            fixed (byte* pp = plane, pq = quarter)
            {
                FrameVideoMotion.QuarterPlane(pp, width, height, pq);
            }

            return quarter;
        }

        static byte[] Padded(byte[] plane, int width, int height, int padding)
        {
            byte[] padded = new byte[(width + 2 * padding) * (height + 2 * padding) * 4];
            fixed (byte* pp = plane, pd = padded)
            {
                FrameVideoMotion.PadPlane(pp, width, height, padding, pd);
            }

            return padded;
        }

        [Test]
        public void PaddedSad_EqualsTheClampedSadUpToTheEdges()
        {
            // Every vector of search range 16, on three blocks of the last row.
            byte[] a = Noise(32, 24, 17), b = Noise(32, 24, 19);
            const int padding = 16;
            byte[] paddedA = Padded(a, 32, 24, padding), paddedB = Padded(b, 32, 24, padding);
            int stride = (32 + 2 * padding) * 4;

            fixed (byte* pa = a, pb = b, ppa = paddedA, ppb = paddedB)
            {
                byte* originA = ppa + padding * stride + padding * 4, originB = ppb + padding * stride + padding * 4;
                foreach (int x0 in new[] { 0, 16, 24 })
                {
                    for (int vy = -16; vy <= 16; vy++)
                    {
                        for (int vx = -16; vx <= 16; vx++)
                        {
                            int clamped = FrameVideoMotion.Sad(pa, pb, 32, 24, x0, 16, 8, vx, vy);
                            Assert.AreEqual(clamped, FrameVideoMotion.PaddedSad(originA, originB, stride, x0, 16, 8, vx, vy), $"block {x0}, vector {vx}, {vy}");
                        }
                    }
                }
            }
        }

        [Test]
        public void SearchRow_RecoversAKnownMove()
        {
            byte[] a = Noise(64, 64, 7);
            byte[] b = Moved(a, 64, 64, 6, 4);
            sbyte[] vectorsX = new sbyte[64], vectorsY = new sbyte[64];

            SearchAll(a, b, 64, 64, 8, 16, vectorsX, vectorsY);

            // Away from the edges, the true vector has a SAD of 0, so it wins.
            for (int row = 1; row < 7; row++)
            {
                for (int column = 1; column < 7; column++)
                {
                    Assert.AreEqual(6, vectorsX[row * 8 + column], $"x of block {column}, {row}");
                    Assert.AreEqual(4, vectorsY[row * 8 + column], $"y of block {column}, {row}");
                }
            }
        }

        [Test]
        public void SearchRow_FlatFrames_PickTheZeroVector()
        {
            byte[] flat = Image(32, 32, (x, y) => 90);
            sbyte[] vectorsX = new sbyte[16], vectorsY = new sbyte[16];
            for (int i = 0; i < 16; i++)
            {
                vectorsX[i] = 99;
                vectorsY[i] = 99;
            }

            SearchAll(flat, flat, 32, 32, 8, 16, vectorsX, vectorsY);

            // Every SAD is 0, so the length cost picks (0, 0).
            CollectionAssert.AreEqual(new sbyte[16], vectorsX);
            CollectionAssert.AreEqual(new sbyte[16], vectorsY);
        }

        static void Median(sbyte[] rawX, sbyte[] rawY, int gridWidth, int gridHeight, sbyte[] vectorsX, sbyte[] vectorsY)
        {
            fixed (sbyte* prx = rawX, pry = rawY, pvx = vectorsX, pvy = vectorsY)
            {
                FrameVideoMotion.Median(prx, pry, gridWidth, gridHeight, pvx, pvy);
            }
        }

        [Test]
        public void Median_DropsALoneOutlier()
        {
            sbyte[] rawX = new sbyte[9], rawY = new sbyte[9];
            rawX[4] = 16;
            rawY[4] = 16;
            sbyte[] vectorsX = new sbyte[9], vectorsY = new sbyte[9];

            Median(rawX, rawY, 3, 3, vectorsX, vectorsY);

            Assert.AreEqual(0, vectorsX[4]);
            Assert.AreEqual(0, vectorsY[4]);
        }

        [Test]
        public void Median_TakesTheMiddleValue()
        {
            sbyte[] rawX = { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
            sbyte[] rawY = new sbyte[9];
            sbyte[] vectorsX = new sbyte[9], vectorsY = new sbyte[9];

            Median(rawX, rawY, 3, 3, vectorsX, vectorsY);

            Assert.AreEqual(5, vectorsX[4]);
            // The corner has only 1, 2, 4 and 5, and takes the upper middle one.
            Assert.AreEqual(4, vectorsX[0]);
        }

        [TestCase(100, 200, 0, true)]   // 100 <= 200
        [TestCase(100, 200, 60, false)] // 100 > 200 x 0.4 = 80
        [TestCase(250, 200, -50, true)] // 250 <= 200 x 1.5 = 300
        [TestCase(201, 200, 0, false)]
        public void KeepsMotion_ComparesAgainstTheBiasedCrossfade(long motionError, long crossfadeError, int bias, bool keeps)
        {
            Assert.AreEqual(keeps, FrameVideoMotion.KeepsMotion(motionError, crossfadeError, bias));
        }

        [Test]
        public void PackField_WritesPlanesThenBits()
        {
            sbyte[] vectorsX = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
            sbyte[] vectorsY = { -1, -2, -3, -4, -5, -6, -7, -8, -9, -10 };
            byte[] warps = { 1, 0, 1, 1, 0, 0, 0, 0, 1, 0 };
            byte[] field = new byte[FrameVideoMotion.FieldSize(10)];

            fixed (sbyte* px = vectorsX, py = vectorsY)
            fixed (byte* pw = warps, pf = field)
            {
                FrameVideoMotion.PackField(px, py, pw, 10, pf);
            }

            // 10 + 10 + 2 bytes: x, y and the bits.
            Assert.AreEqual(22, field.Length);
            Assert.AreEqual(9, field[9]);
            Assert.AreEqual(unchecked((byte)-1), field[10]);
            // Bits 0, 2 and 3 are 0000 1101, and bit 8 is in the next byte.
            Assert.AreEqual(0x0D, field[20]);
            Assert.AreEqual(0x01, field[21]);

            sbyte[] backX = new sbyte[10], backY = new sbyte[10];
            byte[] backWarps = new byte[10];
            fixed (byte* pf = field, pw = backWarps)
            fixed (sbyte* px = backX, py = backY)
            {
                FrameVideoMotion.UnpackField(pf, 10, px, py, pw);
            }

            CollectionAssert.AreEqual(vectorsX, backX);
            CollectionAssert.AreEqual(vectorsY, backY);
            CollectionAssert.AreEqual(warps, backWarps);
        }

        static byte[] Rebuild(byte[] a, byte[] b, int width, int height, sbyte[] vectorsX, sbyte[] vectorsY, byte[] warps, int blockSize, int tNumerator, int tDenominator)
        {
            byte[] output = new byte[a.Length];
            fixed (byte* pa = a, pb = b, pw = warps, po = output)
            fixed (sbyte* px = vectorsX, py = vectorsY)
            {
                FrameVideoMotion.Rebuild(pa, pb, width, height, px, py, pw, blockSize, tNumerator, tDenominator, 0, height, po);
            }

            return output;
        }

        [Test]
        public void Rebuild_WithoutWarp_IsACrossfade()
        {
            byte[] a = Image(16, 8, (x, y) => 100);
            byte[] b = Image(16, 8, (x, y) => 200);
            sbyte[] vectors = { 5, -7 };

            byte[] output = Rebuild(a, b, 16, 8, vectors, vectors, new byte[2], 8, 1, 4);

            // 100 + (200 - 100) x 0.25 = 125, whatever the vectors.
            Assert.AreEqual(125, output[0]);
            Assert.AreEqual(125, output[(8 * 16 - 1) * 4]);
        }

        [Test]
        public void Rebuild_FullWarp_GivesTheTrueMiddleFrame()
        {
            // B is A moved right by 4, so the middle frame is A moved by 2.
            byte[] a = Image(32, 8, (x, y) => 4 * x);
            byte[] b = Image(32, 8, (x, y) => 4 * Math.Max(x - 4, 0));
            sbyte[] vectorsX = { 4, 4, 4, 4 }, vectorsY = new sbyte[4];
            byte[] warps = { 1, 1, 1, 1 };

            byte[] output = Rebuild(a, b, 32, 8, vectorsX, vectorsY, warps, 8, 1, 2);

            // A at x - 2 and B at x + 2 are both 4x - 8.
            for (int x = 2; x < 30; x++)
            {
                Assert.AreEqual(4 * x - 8, output[(3 * 32 + x) * 4], $"pixel {x}");
            }
        }

        [Test]
        public void Rebuild_SamplesTheVectorsBilinearlyBetweenBlockCenters()
        {
            // Pixel 11 is at 11.5 / 8 - 0.5 = 0.9375 blocks, so it moves 8 x 0.9375 = 7.5.
            byte[] a = Image(16, 8, (x, y) => 4 * x);
            // B is black, so the blend halves A, rounding up.
            byte[] b = Image(16, 8, (x, y) => 0);
            sbyte[] vectorsX = { 0, 8 }, vectorsY = new sbyte[2];
            byte[] warps = { 1, 1 };

            byte[] output = Rebuild(a, b, 16, 8, vectorsX, vectorsY, warps, 8, 1, 2);

            // A at 11.5 - 7.5 / 2 = 7.75 is 28 x 0.75 + 32 x 0.25 = 29.
            Assert.AreEqual(15, output[11 * 4]);
            // Pixel 3 is before the first block's center, so it doesn't move, and A is 12.
            Assert.AreEqual(6, output[3 * 4]);
        }

        static FrameVideoMotionSettings Settings(int bias = 0)
        {
            return new FrameVideoMotionSettings { interval = 2, blockSize = 8, searchRange = 16, biasPercent = bias };
        }

        [Test]
        public void Build_KeepsTheMoveWhereItRebuildsTheRealMiddleFrame()
        {
            byte[] a = Noise(64, 64, 11);
            byte[] middle = Moved(a, 64, 64, 3, 2);
            byte[] b = Moved(a, 64, 64, 6, 4);

            FrameVideoMotionResult result = FrameVideoMotionField.Build(a, b, new[] { middle }, 64, 64, false, Settings());

            Assert.AreEqual(64, result.blockCount);
            Assert.Greater(result.warpedBlocks, 32, "Most blocks keep the move.");

            byte[] field = Unpacked(result.stored, 64);
            sbyte[] vectorsX = new sbyte[64], vectorsY = new sbyte[64];
            byte[] warps = new byte[64];
            fixed (byte* pf = field, pw = warps)
            fixed (sbyte* px = vectorsX, py = vectorsY)
            {
                FrameVideoMotion.UnpackField(pf, 64, px, py, pw);
            }

            for (int row = 2; row < 6; row++)
            {
                for (int column = 2; column < 6; column++)
                {
                    int block = row * 8 + column;
                    Assert.AreEqual(6, vectorsX[block]);
                    Assert.AreEqual(4, vectorsY[block]);
                    Assert.AreEqual(1, warps[block], $"block {column}, {row} keeps its motion");
                }
            }
        }

        [Test]
        public void Build_IdenticalFramesOrNoFrameBetween_GiveAnEmptyField()
        {
            byte[] a = Noise(32, 32, 3);

            Assert.AreEqual(0, FrameVideoMotionField.Build(a, a, new[] { a }, 32, 32, false, Settings()).stored.Length);
            Assert.AreEqual(0, FrameVideoMotionField.Build(a, Moved(a, 32, 32, 2, 0), new byte[0][], 32, 32, false, Settings()).stored.Length);
        }

        [Test]
        public void Build_GivesTheSameBytesOnAnyThreadCount()
        {
            byte[] a = Noise(96, 64, 5);
            byte[] b = Moved(a, 96, 64, -5, 3);
            byte[] middle = Moved(a, 96, 64, -2, 1);

            byte[] one = FrameVideoMotionField.Build(a, b, new[] { middle }, 96, 64, false, Settings(), 1).stored;
            byte[] four = FrameVideoMotionField.Build(a, b, new[] { middle }, 96, 64, false, Settings(), 4).stored;

            CollectionAssert.AreEqual(one, four);
        }

        [Test]
        public void Build_PositiveBias_DropsMotionThatOnlyJustWins()
        {
            byte[] a = Noise(64, 64, 13);
            byte[] b = Moved(a, 64, 64, 4, 0);

            // 4/9 of the way from the true move to a crossfade.
            byte[] moved = Moved(a, 64, 64, 2, 0);
            byte[] crossfade = new byte[a.Length];
            for (int i = 0; i < a.Length; i++)
            {
                crossfade[i] = (byte)((a[i] + b[i] + 1) / 2);
            }

            byte[] middle = new byte[a.Length];
            for (int i = 0; i < a.Length; i++)
            {
                middle[i] = (byte)((moved[i] * 5 + crossfade[i] * 4 + 4) / 9);
            }

            // Motion errs (4/9)^2 = 0.198, and a crossfade (5/9)^2 = 0.309.
            int kept = FrameVideoMotionField.Build(a, b, new[] { middle }, 64, 64, false, Settings(0)).warpedBlocks;
            // Bias 50 halves the crossfade's error to 0.154, so motion loses.
            int keptWithBias = FrameVideoMotionField.Build(a, b, new[] { middle }, 64, 64, false, Settings(50)).warpedBlocks;

            Assert.Greater(kept, keptWithBias);
        }

        static byte[] Unpacked(byte[] stored, int blockCount)
        {
            int fieldSize = FrameVideoMotion.FieldSize(blockCount);
            if (stored.Length == fieldSize)
                return stored;

            byte[] field = new byte[fieldSize + FrameVideoLz4Decoder.Slack];
            int written = FrameVideoLz4Decoder.Decode(stored, stored.Length, field, fieldSize, field.Length);
            Assert.AreEqual(fieldSize, written);
            return field;
        }

        /// <summary>
        /// Returns a header with motion at interval 2: <paramref name="frameCount"/> stored frames for 2 x frameCount - 1 decoded ones.
        /// </summary>
        internal static FrameVideoStreamHeader MotionHeader(int frameCount)
        {
            return new FrameVideoStreamHeader
            {
                width = 8,
                height = 8,
                contentWidth = 8,
                contentHeight = 8,
                frameCount = frameCount,
                framesPerSecond = 15,
                textureFormat = Bc1TextureFormat,
                blockSize = 8,
                emptyBlock = new byte[8],
                motionFlags = FrameVideoStreamFormat.MotionFlagHasMotion,
                motionInterval = 2,
                motionSourceFrameCount = 2 * frameCount - 1,
                motionBlockSize = 8,
                motionSearchRange = 16,
            };
        }

        internal static void WriteEmptyFrames(FrameVideoStreamWriter writer, int count)
        {
            for (int i = 0; i < count; i++)
            {
                writer.WriteFrame(new[] { i == 1, false, false, false }, new byte[8] { 1, 2, 3, 4, 5, 6, 7, (byte)i }, 0);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MotionStream_WriteThenRead_GivesBackEveryField(bool isFrameCountKnown)
        {
            // One motion block, so a field is 3 bytes: x, y and the bits.
            byte[] fieldZero = { 5, 0xFE, 1 };
            byte[][] fields = { fieldZero, new byte[0] };

            using (MemoryStream stream = new MemoryStream())
            using (MemoryStream frameData = new MemoryStream())
            {
                FrameVideoStreamHeader written = MotionHeader(3);
                FrameVideoStreamWriter writer = isFrameCountKnown ? new FrameVideoStreamWriter(stream, written) : new FrameVideoStreamWriter(stream, frameData, written);
                WriteEmptyFrames(writer, 3);
                writer.SetMotionFields(fields);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(5, read.version);
                Assert.IsTrue(read.hasMotion);
                Assert.AreEqual(2, read.motionPairCount);
                Assert.AreEqual(5, read.motionSourceFrameCount);
                Assert.AreEqual(2, read.motionInterval);
                Assert.AreEqual(8, read.motionBlockSize);
                Assert.AreEqual(16, read.motionSearchRange);
                Assert.AreEqual(3, read.motionFieldSize);
                // The empty field takes 0 bytes.
                CollectionAssert.AreEqual(new[] { 3, 0 }, read.motionPackedSizes);

                byte[] packed = new byte[read.motionFieldSize];
                byte[] field = new byte[read.motionFieldSize + FrameVideoLz4Decoder.Slack];
                Assert.IsTrue(FrameVideoStreamFormat.ReadMotionField(stream, read, 0, packed, field));
                CollectionAssert.AreEqual(fieldZero, new ArraySegment<byte>(field, 0, 3));
                Assert.IsFalse(FrameVideoStreamFormat.ReadMotionField(stream, read, 1, packed, field));
                CollectionAssert.AreEqual(new byte[3], new ArraySegment<byte>(field, 0, 3));

                // Frame 1 still reads at its stored size.
                byte[] frame = new byte[read.packedBufferSize];
                int size = FrameVideoStreamFormat.ReadFrame(stream, read, 1, frame);
                Assert.AreEqual(read.packedFrameSizes[1], size);
            }
        }

        [Test]
        public void MotionStream_DecodedFramesThatDontMatchTheStoredOnes_Throw()
        {
            // 3 stored frames at interval 2 stand for 4 or 5 decoded ones.
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamHeader header = MotionHeader(3);
                header.motionSourceFrameCount = 8;
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, header);
                WriteEmptyFrames(writer, 3);
                writer.SetMotionFields(new[] { new byte[0], new byte[0] });
                writer.Finish();

                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
            }
        }

        [Test]
        public void MotionStream_WrongFieldCount_Throws()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, MotionHeader(3));
                WriteEmptyFrames(writer, 3);
                writer.SetMotionFields(new[] { new byte[0] });

                Assert.Throws<InvalidOperationException>(() => writer.Finish());
            }
        }

        [Test]
        public void StreamWithoutMotion_IsWrittenAsVersion3AndReadsWithoutMotion()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamHeader header = MotionHeader(2);
                header.motionFlags = 0;
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, header);
                WriteEmptyFrames(writer, 2);
                writer.Finish();

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(stream);

                Assert.AreEqual(3, read.version);
                Assert.IsFalse(read.hasMotion);
                Assert.AreEqual(0, read.motionPairCount);
                Assert.Throws<InvalidOperationException>(() => writer.SetMotionFields(new byte[0][]));
            }
        }

        [Test]
        public void MotionStream_BoludinRepack_KeepsTheFields()
        {
            byte[] fieldZero = { 5, 0xFE, 1 };
            byte[] fieldTwo = { 0xFF, 3, 1 };

            using (MemoryStream source = new MemoryStream())
            using (MemoryStream scratch = new MemoryStream())
            using (MemoryStream output = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(source, MotionHeader(4));
                WriteEmptyFrames(writer, 4);
                writer.SetMotionFields(new[] { fieldZero, new byte[0], fieldTwo });
                writer.Finish();

                FrameVideoBoludinPacker packer = FrameVideoBoludinPacker.Pack(source, scratch, 1);
                packer.Write(output);

                FrameVideoStreamHeader read = FrameVideoStreamFormat.ReadHeader(output);
                Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, read.compression);
                Assert.AreEqual(3, read.motionPairCount);

                byte[] packed = new byte[3];
                byte[] field = new byte[3 + FrameVideoLz4Decoder.Slack];
                Assert.IsTrue(FrameVideoStreamFormat.ReadMotionField(output, read, 0, packed, field));
                CollectionAssert.AreEqual(fieldZero, new ArraySegment<byte>(field, 0, 3));
                Assert.IsFalse(FrameVideoStreamFormat.ReadMotionField(output, read, 1, packed, field));
                Assert.IsTrue(FrameVideoStreamFormat.ReadMotionField(output, read, 2, packed, field));
                CollectionAssert.AreEqual(fieldTwo, new ArraySegment<byte>(field, 0, 3));
            }
        }

        [TestCase(5, 2, 3)]  // 0, 2, 4
        [TestCase(7, 2, 4)]  // 0, 2, 4, 6
        [TestCase(5, 3, 3)]  // 0, 3, 4
        [TestCase(7, 3, 3)]  // 0, 3, 6
        [TestCase(8, 2, 5)]  // 0, 2, 4, 6, 7
        [TestCase(1, 2, 1)]
        public void MotionStoredFrameCount_StoresEveryNthFrameAndTheLast(int sourceFrames, int interval, int stored)
        {
            // Every Nth decoded frame is stored, from 0, plus the last one.
            Assert.AreEqual(stored, FrameVideoTiming.MotionStoredFrameCount(sourceFrames, interval));
        }

        // Stored: 0, 2 and 4. At 0.3 s, decoded frame 3 is halfway from 2 to 4.
        [TestCase(5, 2, 0.30, FrameVideoWrap.Hold, 1, 0.5)]
        [TestCase(5, 2, 0.45, FrameVideoWrap.Hold, 2, 0.0)]  // the last frame shows alone
        [TestCase(5, 2, 0.60, FrameVideoWrap.Hold, 2, 0.0)]  // Hold keeps the last frame past the end
        [TestCase(5, 2, 0.55, FrameVideoWrap.Loop, 0, 0.25)] // 0.05 s past the wrap, so decoded frame 0.5
        // Stored: 0, 2, 4 and 6. Decoded frame 5 is halfway from 4 to 6.
        [TestCase(7, 2, 0.50, FrameVideoWrap.Hold, 2, 0.5)]
        [TestCase(7, 2, 0.65, FrameVideoWrap.Hold, 3, 0.0)]
        // Stored: 0, 3 and 4. Decoded frame 3.5 is halfway through the short last pair.
        [TestCase(5, 3, 0.35, FrameVideoWrap.Hold, 1, 0.5)]
        [TestCase(5, 3, 0.20, FrameVideoWrap.Hold, 0, 2.0 / 3)] // two thirds of the way from 0 to 3
        [TestCase(5, 3, 0.45, FrameVideoWrap.Hold, 2, 0.0)]
        // Stored: 0, 3 and 6. Decoded frame 4.5 is halfway from 3 to 6.
        [TestCase(7, 3, 0.45, FrameVideoWrap.Hold, 1, 0.5)]
        [TestCase(7, 3, 0.62, FrameVideoWrap.Hold, 2, 0.0)]
        [TestCase(7, 3, 0.75, FrameVideoWrap.Loop, 0, 1.0 / 6)] // 0.05 s past the wrap, so decoded frame 0.5
        [TestCase(7, 3, -0.10, FrameVideoWrap.Hold, 0, 0.0)]
        public void MotionPositionAt_KeepsTheSourcesTiming(int sourceFrames, int interval, double time, FrameVideoWrap wrap, int frame, double fraction)
        {
            int stored = FrameVideoTiming.MotionStoredFrameCount(sourceFrames, interval);
            // Decoded at 10 fps, so stored at 10 / interval.
            int position = FrameVideoTiming.MotionPositionAt(time, 10.0 / interval, stored, interval, sourceFrames, wrap, false, out double actualFraction);

            Assert.AreEqual(frame, position);
            Assert.AreEqual(fraction, actualFraction, 1e-9);
        }

        [TestCase(5, 2)]
        [TestCase(7, 2)]
        [TestCase(5, 3)]
        [TestCase(7, 3)]
        public void MotionLength_IsTheSourcesLength(int sourceFrames, int interval)
        {
            Assert.AreEqual(sourceFrames / 10.0, FrameVideoTiming.MotionLength(10.0 / interval, interval, sourceFrames), 1e-12);
        }

        [Test]
        public void MotionFrameStart_SeekLandsOnTheFrame([Values(15.0, 23.976, 24.0, 25.0, 29.97, 30.0, 59.94, 60.0)] double decodeRate,
            [Values(2, 3, 4, 5, 6, 8)] int interval, [Values(false, true)] bool isBackward)
        {
            // The asset stores the rate as a float, which rounds the start times.
            float framesPerSecond = (float)(decodeRate / interval);
            int sourceFrames = 400 * interval + interval / 2 + 1;
            int stored = FrameVideoTiming.MotionStoredFrameCount(sourceFrames, interval);

            for (int frame = 0; frame < stored; frame++)
            {
                // A seek to a frame's start must show that frame, not the one before.
                double start = FrameVideoTiming.MotionFrameStart(frame, framesPerSecond, interval, stored, sourceFrames, isBackward);
                // Without a tolerance, frame 247 at 60 fps and interval 8 would be decoded frame 1975.9999999999998.
                int shown = FrameVideoTiming.MotionPositionAt(start, framesPerSecond, stored, interval, sourceFrames, FrameVideoWrap.Hold, isBackward, out double fraction);

                Assert.AreEqual(frame, shown, $"{decodeRate} fps, interval {interval}, frame {frame}");
                Assert.AreEqual(0, fraction, 1e-6, $"{decodeRate} fps, interval {interval}, frame {frame}");
            }
        }

        // Backward, frame 1 shows from 0.4 s down to just above 0.2 s.
        [TestCase(0.40, FrameVideoWrap.Hold, 1)]
        [TestCase(0.21, FrameVideoWrap.Hold, 1)]
        [TestCase(0.20, FrameVideoWrap.Hold, 0)]
        [TestCase(0.50, FrameVideoWrap.Hold, 2)]
        [TestCase(0.45, FrameVideoWrap.Hold, 2)]
        [TestCase(0.00, FrameVideoWrap.Hold, 0)]
        // Loop wraps to above 0, so 0 and the length both show the last frame.
        [TestCase(0.50, FrameVideoWrap.Loop, 2)]
        [TestCase(0.00, FrameVideoWrap.Loop, 2)]
        [TestCase(-0.05, FrameVideoWrap.Loop, 2)]
        [TestCase(1.05, FrameVideoWrap.Loop, 0)]
        public void MotionPositionAt_Backward_ShowsEachFrameFromItsEnd(double time, FrameVideoWrap wrap, int frame)
        {
            // 5 frames decoded at 10 fps, and stored at 5 fps as 0, 2 and 4.
            int shown = FrameVideoTiming.MotionPositionAt(time, 5, 3, 2, 5, wrap, true, out double fraction);

            Assert.AreEqual(frame, shown);
            Assert.AreEqual(0, fraction, "backward shows stored frames alone");
        }

        [Test]
        public void MotionFrameStart_Backward_ThenATickDown_StaysOnTheFrame()
        {
            // Stored: 0, 3 and 6. Frame 1 ends at 0.6 s, where a backward seek lands.
            double start = FrameVideoTiming.MotionFrameStart(1, 10.0 / 3, 3, 3, 7, true);
            Assert.AreEqual(0.6, start, 1e-12);
            // Frame 1 shows down to its start, 0.3 s.
            Assert.AreEqual(1, FrameVideoTiming.MotionPositionAt(start - 0.05, 10.0 / 3, 3, 3, 7, FrameVideoWrap.Hold, true, out double _));
            Assert.AreEqual(1, FrameVideoTiming.MotionPositionAt(0.31, 10.0 / 3, 3, 3, 7, FrameVideoWrap.Hold, true, out double _));
            Assert.AreEqual(0, FrameVideoTiming.MotionPositionAt(0.29, 10.0 / 3, 3, 3, 7, FrameVideoWrap.Hold, true, out double _));
        }

        [Test]
        public void ReadHeader_UnreleasedMotionVersion4_AsksForAReimport()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(stream, MotionHeader(2));
                WriteEmptyFrames(writer, 2);
                writer.SetMotionFields(new[] { new byte[0] });
                writer.Finish();

                // The version field follows the 4-byte magic.
                stream.Position = 4;
                stream.Write(BitConverter.GetBytes(4), 0, 4);

                InvalidDataException exception = Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
                StringAssert.Contains("Reimport the video file", exception.Message);
            }
        }

        [Test]
        public void MotionFrameStart_PutsTheLastFrameOnTheLastDecodedFrame()
        {
            // Frames 0, 3 and 4 at 10 fps start at 0, 0.3 and 0.4 s.
            Assert.AreEqual(0.0, FrameVideoTiming.MotionFrameStart(0, 10.0 / 3, 3, 3, 5), 1e-12);
            Assert.AreEqual(0.3, FrameVideoTiming.MotionFrameStart(1, 10.0 / 3, 3, 3, 5), 1e-12);
            Assert.AreEqual(0.4, FrameVideoTiming.MotionFrameStart(2, 10.0 / 3, 3, 3, 5), 1e-12);
        }

        [Test]
        public void Build_ShortLastPair_ChecksAtItsOwnGap()
        {
            // With one frame between, the check runs at t = 1/2, whatever the interval.
            byte[] a = Noise(64, 64, 23);
            byte[] middle = Moved(a, 64, 64, 2, 0);
            byte[] b = Moved(a, 64, 64, 4, 0);
            FrameVideoMotionSettings settings = new FrameVideoMotionSettings { interval = 4, blockSize = 8, searchRange = 16 };

            FrameVideoMotionResult result = FrameVideoMotionField.Build(a, b, new[] { middle }, 64, 64, false, settings);

            Assert.Greater(result.warpedBlocks, 32);
        }
    }
}
