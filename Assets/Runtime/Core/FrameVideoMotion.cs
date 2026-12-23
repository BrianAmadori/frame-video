using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds, checks and packs the motion field of a motion pair, and rebuilds the frames in between on the CPU.
    /// </summary>
    /// <remarks>
    /// Use only pointers and integer math here. Burst can't compile managed objects, and integers give the same bytes with and without Burst.
    /// A field has one vector per motion block, plus one bit that says whether the block warps (1) or crossfades (0).
    /// Frames are RGBA32 at the padded size of the stream file, from the bottom row up. Motion blocks follow the same order.
    /// A vector v is in whole pixels and points from frame A to frame B. The search is symmetric about the middle of the pair:
    /// it compares A at p - v / 2 with B at p + v / 2, because the rebuild samples the vector there.
    /// </remarks>
    public static unsafe class FrameVideoMotion
    {
        /// <summary>The shortest stored frame interval, in decoded frames.</summary>
        public const int MinInterval = 2;

        /// <summary>The longest stored frame interval, in decoded frames.</summary>
        public const int MaxInterval = 4;

        /// <summary>The motion block sizes that a stream file can have, in pixels.</summary>
        public const int SmallBlock = 8, LargeBlock = 16;

        /// <summary>The search ranges that a bake can use, in pixels of motion between two stored frames.</summary>
        public const int ShortRange = 16, LongRange = 32;

        /// <summary>How many pixels the fine search tries each way, to reach every vector between the coarse steps of 4.</summary>
        const int FineRadius = 2;

        /// <summary>The cost of each pixel of vector length, per 64 pixels of motion block. The shorter vector wins a tie.</summary>
        const int FineLambdaPer64 = 16;

        /// <summary>The same cost in the coarse search, per 16 pixels compared. Its pixels are quarter-resolution ones.</summary>
        const int CoarseLambdaPer16 = 8;

        /// <summary>The gray that goes behind a frame with alpha when <see cref="AddBlockErrors"/> measures its error.</summary>
        public const int ScoreGray = 128;

        /// <summary>Returns how many motion blocks cover <paramref name="pixels"/> pixels, counting a partial one.</summary>
        public static int GridSize(int pixels, int blockSize)
        {
            return (pixels + blockSize - 1) / blockSize;
        }

        /// <summary>Returns the unpacked size of a motion field in bytes.</summary>
        public static int FieldSize(int blockCount)
        {
            return blockCount * 2 + (blockCount + 7) / 8;
        }

        /// <summary>Returns true when <paramref name="value"/> is a motion block size that a stream file can have.</summary>
        public static bool IsBlockSize(int value)
        {
            return value == SmallBlock || value == LargeBlock;
        }

        /// <summary>Returns true when <paramref name="value"/> is a search range that a bake can use.</summary>
        public static bool IsSearchRange(int value)
        {
            return value == ShortRange || value == LongRange;
        }

        /// <summary>
        /// Copies RGBA32 pixels into the plane that the search compares.
        /// </summary>
        /// <remarks>
        /// With <paramref name="hasAlpha"/>, multiplies the color by its alpha, so invisible colors don't count. Without it, sets the alpha to 255.
        /// </remarks>
        public static void MatchPlane(byte* rgba, int pixelCount, bool hasAlpha, byte* plane)
        {
            for (int i = 0; i < pixelCount; i++)
            {
                byte* source = rgba + i * 4;
                byte* destination = plane + i * 4;

                if (!hasAlpha)
                {
                    destination[0] = source[0];
                    destination[1] = source[1];
                    destination[2] = source[2];
                    destination[3] = 255;
                    continue;
                }

                int alpha = source[3];
                destination[0] = (byte)((source[0] * alpha + 127) / 255);
                destination[1] = (byte)((source[1] * alpha + 127) / 255);
                destination[2] = (byte)((source[2] * alpha + 127) / 255);
                destination[3] = (byte)alpha;
            }
        }

        /// <summary>
        /// Averages each square of 4x4 pixels of <paramref name="plane"/> into one pixel of <paramref name="quarter"/>.
        /// Both sizes must be multiples of 4.
        /// </summary>
        public static void QuarterPlane(byte* plane, int width, int height, byte* quarter)
        {
            int quarterWidth = width / 4;
            int quarterHeight = height / 4;

            for (int y = 0; y < quarterHeight; y++)
            {
                for (int x = 0; x < quarterWidth; x++)
                {
                    for (int channel = 0; channel < 4; channel++)
                    {
                        int sum = 0;
                        for (int j = 0; j < 4; j++)
                        {
                            byte* row = plane + ((y * 4 + j) * width + x * 4) * 4 + channel;
                            sum += row[0] + row[4] + row[8] + row[12];
                        }

                        quarter[(y * quarterWidth + x) * 4 + channel] = (byte)((sum + 8) >> 4);
                    }
                }
            }
        }

        /// <summary>
        /// Returns the sum of absolute RGBA differences between a square of A at -v / 2 and a square of B at +v / 2.
        /// </summary>
        /// <remarks>
        /// The square is <paramref name="size"/> pixels wide, and its lowest corner is at (<paramref name="x0"/>, <paramref name="y0"/>).
        /// An odd vector component samples halfway between two pixels, as their rounded average. A sample past an edge repeats the edge.
        /// </remarks>
        public static int Sad(byte* a, byte* b, int width, int height, int x0, int y0, int size, int vx, int vy)
        {
            // Average the pixels at both offsets, which are equal for an even component.
            int ax0 = (-vx) >> 1, ax1 = ax0 + (vx & 1);
            int ay0 = (-vy) >> 1, ay1 = ay0 + (vy & 1);
            int bx0 = vx >> 1, bx1 = bx0 + (vx & 1);
            int by0 = vy >> 1, by1 = by0 + (vy & 1);
            bool isHalfX = (vx & 1) != 0;
            bool isHalfY = (vy & 1) != 0;

            int sum = 0;

            for (int j = 0; j < size; j++)
            {
                int y = y0 + j;
                int ra0 = Clamp(y + ay0, height) * width, ra1 = Clamp(y + ay1, height) * width;
                int rb0 = Clamp(y + by0, height) * width, rb1 = Clamp(y + by1, height) * width;

                for (int i = 0; i < size; i++)
                {
                    int x = x0 + i;
                    int ca0 = Clamp(x + ax0, width), ca1 = Clamp(x + ax1, width);
                    int cb0 = Clamp(x + bx0, width), cb1 = Clamp(x + bx1, width);

                    for (int channel = 0; channel < 4; channel++)
                    {
                        int sampleA = Sample(a, ra0 + ca0, ra0 + ca1, ra1 + ca0, ra1 + ca1, channel, isHalfX, isHalfY);
                        int sampleB = Sample(b, rb0 + cb0, rb0 + cb1, rb1 + cb0, rb1 + cb1, channel, isHalfX, isHalfY);
                        int difference = sampleA - sampleB;
                        sum += difference < 0 ? -difference : difference;
                    }
                }
            }

            return sum;
        }

        static int Sample(byte* plane, int p00, int p01, int p10, int p11, int channel, bool isHalfX, bool isHalfY)
        {
            int value = plane[p00 * 4 + channel];
            if (isHalfX)
                value = (value + plane[p01 * 4 + channel] + 1) >> 1;

            if (isHalfY)
            {
                int other = plane[p10 * 4 + channel];
                if (isHalfX)
                    other = (other + plane[p11 * 4 + channel] + 1) >> 1;

                value = (value + other + 1) >> 1;
            }

            return value;
        }

        static int Clamp(int value, int size)
        {
            if (value < 0)
                return 0;

            return value >= size ? size - 1 : value;
        }

        /// <summary>Returns how many pixels of edge padding a full-resolution plane needs, so the search never samples outside of it.</summary>
        public static int FullPadding(int blockSize, int searchRange)
        {
            // Half the range, a half-pixel sample, and a motion block that reaches past the frame.
            return searchRange / 2 + 1 + blockSize;
        }

        /// <summary>Returns how many pixels of edge padding a quarter-resolution plane needs.</summary>
        public static int QuarterPadding(int blockSize, int searchRange)
        {
            return searchRange / 8 + 2 + blockSize / 4 + 1;
        }

        /// <summary>
        /// Copies an RGBA32 plane into <paramref name="padded"/>, and repeats its edges <paramref name="padding"/> pixels out.
        /// </summary>
        /// <remarks>
        /// <paramref name="padded"/> must hold (width + 2 x padding) x (height + 2 x padding) pixels.
        /// </remarks>
        public static void PadPlane(byte* plane, int width, int height, int padding, byte* padded)
        {
            int paddedWidth = width + 2 * padding;

            for (int y = -padding; y < height + padding; y++)
            {
                int sourceY = Clamp(y, height);
                byte* source = plane + sourceY * width * 4;
                byte* destination = padded + (y + padding) * paddedWidth * 4;

                for (int x = -padding; x < width + padding; x++)
                {
                    byte* from = source + Clamp(x, width) * 4;
                    byte* to = destination + (x + padding) * 4;
                    to[0] = from[0];
                    to[1] = from[1];
                    to[2] = from[2];
                    to[3] = from[3];
                }
            }
        }

        /// <summary>
        /// Returns the same sum as <see cref="Sad"/> without clamping, on planes that <see cref="PadPlane"/> padded.
        /// </summary>
        /// <remarks>
        /// Every sample must fall inside the padding. <paramref name="a"/> and <paramref name="b"/> point at pixel (0, 0) inside it,
        /// and <paramref name="stride"/> is the bytes per row.
        /// </remarks>
        public static int PaddedSad(byte* a, byte* b, int stride, int x0, int y0, int size, int vx, int vy)
        {
            byte* pa = a + (y0 + ((-vy) >> 1)) * stride + (x0 + ((-vx) >> 1)) * 4;
            byte* pb = b + (y0 + (vy >> 1)) * stride + (x0 + (vx >> 1)) * 4;
            bool isHalfX = (vx & 1) != 0;
            bool isHalfY = (vy & 1) != 0;
            int count = size * 4;
            int sum = 0;

            if (!isHalfX && !isHalfY)
            {
                for (int j = 0; j < size; j++)
                {
                    byte* ra = pa + j * stride;
                    byte* rb = pb + j * stride;
                    for (int i = 0; i < count; i++)
                    {
                        int difference = ra[i] - rb[i];
                        sum += (difference ^ (difference >> 31)) - (difference >> 31);
                    }
                }

                return sum;
            }

            if (!isHalfY)
            {
                for (int j = 0; j < size; j++)
                {
                    byte* ra = pa + j * stride;
                    byte* rb = pb + j * stride;
                    for (int i = 0; i < count; i++)
                    {
                        int difference = ((ra[i] + ra[i + 4] + 1) >> 1) - ((rb[i] + rb[i + 4] + 1) >> 1);
                        sum += (difference ^ (difference >> 31)) - (difference >> 31);
                    }
                }

                return sum;
            }

            if (!isHalfX)
            {
                for (int j = 0; j < size; j++)
                {
                    byte* ra = pa + j * stride;
                    byte* rb = pb + j * stride;
                    for (int i = 0; i < count; i++)
                    {
                        int difference = ((ra[i] + ra[i + stride] + 1) >> 1) - ((rb[i] + rb[i + stride] + 1) >> 1);
                        sum += (difference ^ (difference >> 31)) - (difference >> 31);
                    }
                }

                return sum;
            }

            for (int j = 0; j < size; j++)
            {
                byte* ra = pa + j * stride;
                byte* rb = pb + j * stride;
                for (int i = 0; i < count; i++)
                {
                    int sampleA = (((ra[i] + ra[i + 4] + 1) >> 1) + ((ra[i + stride] + ra[i + stride + 4] + 1) >> 1) + 1) >> 1;
                    int sampleB = (((rb[i] + rb[i + 4] + 1) >> 1) + ((rb[i + stride] + rb[i + stride + 4] + 1) >> 1) + 1) >> 1;
                    int difference = sampleA - sampleB;
                    sum += (difference ^ (difference >> 31)) - (difference >> 31);
                }
            }

            return sum;
        }

        /// <summary>
        /// Finds the vector of every motion block in one row.
        /// </summary>
        /// <remarks>
        /// Several threads can search different rows at once. All four planes must be padded with <see cref="PadPlane"/>.
        /// </remarks>
        /// <param name="a">Frame A's <see cref="MatchPlane"/>, padded by <see cref="FullPadding"/>. Points at pixel (0, 0).</param>
        /// <param name="b">Frame B's plane, padded the same way.</param>
        /// <param name="quarterA">Frame A's <see cref="QuarterPlane"/>, padded by <see cref="QuarterPadding"/>. Points at pixel (0, 0).</param>
        /// <param name="quarterB">Frame B's quarter-resolution plane, padded the same way.</param>
        /// <param name="width">The width of the planes without padding, a multiple of 4.</param>
        /// <param name="height">The height of the planes without padding, a multiple of 4.</param>
        /// <param name="blockSize">The motion block size, 8 or 16 pixels.</param>
        /// <param name="searchRange">The longest vector component, 16 or 32 pixels.</param>
        /// <param name="row">The row of motion blocks to search.</param>
        /// <param name="vectorsX">Receives the x components of the row, at its place in a field <see cref="GridSize"/> motion blocks wide.</param>
        /// <param name="vectorsY">Receives the y components of the row, at the same place.</param>
        public static void SearchRow(byte* a, byte* b, byte* quarterA, byte* quarterB, int width, int height, int blockSize, int searchRange, int row,
            sbyte* vectorsX, sbyte* vectorsY)
        {
            int gridWidth = GridSize(width, blockSize);
            int stride = (width + 2 * FullPadding(blockSize, searchRange)) * 4;
            int quarterStride = (width / 4 + 2 * QuarterPadding(blockSize, searchRange)) * 4;
            int coarseRange = searchRange / 4;
            int coarseSize = blockSize / 4 + 2;
            int coarseLambda = CoarseLambdaPer16 * coarseSize * coarseSize / 16;
            int fineLambda = FineLambdaPer64 * blockSize * blockSize / 64;

            for (int column = 0; column < gridWidth; column++)
            {
                int best = int.MaxValue;
                int coarseX = 0, coarseY = 0;

                // Coarse search at quarter resolution, every 4 pixels.
                for (int vy = -coarseRange; vy <= coarseRange; vy++)
                {
                    for (int vx = -coarseRange; vx <= coarseRange; vx++)
                    {
                        int cost = PaddedSad(quarterA, quarterB, quarterStride, column * blockSize / 4 - 1, row * blockSize / 4 - 1, coarseSize, vx, vy)
                                   + coarseLambda * (Abs(vx) + Abs(vy));
                        if (cost < best)
                        {
                            best = cost;
                            coarseX = vx;
                            coarseY = vy;
                        }
                    }
                }

                best = int.MaxValue;
                int bestX = 0, bestY = 0;
                int x0 = column * blockSize, y0 = row * blockSize;

                // Fine search at full resolution, around the coarse match.
                for (int dy = -FineRadius; dy <= FineRadius; dy++)
                {
                    for (int dx = -FineRadius; dx <= FineRadius; dx++)
                    {
                        TryFine(a, b, stride, x0, y0, blockSize, searchRange, fineLambda, coarseX * 4 + dx, coarseY * 4 + dy, ref best, ref bestX, ref bestY);
                    }
                }

                // Also try the zero vector, and the left neighbor's vector.
                TryFine(a, b, stride, x0, y0, blockSize, searchRange, fineLambda, 0, 0, ref best, ref bestX, ref bestY);

                int index = row * gridWidth + column;
                if (column > 0)
                    TryFine(a, b, stride, x0, y0, blockSize, searchRange, fineLambda, vectorsX[index - 1], vectorsY[index - 1], ref best, ref bestX, ref bestY);

                vectorsX[index] = (sbyte)bestX;
                vectorsY[index] = (sbyte)bestY;
            }
        }

        static void TryFine(byte* a, byte* b, int stride, int x0, int y0, int blockSize, int searchRange, int lambda, int vx, int vy,
            ref int best, ref int bestX, ref int bestY)
        {
            if (vx < -searchRange) vx = -searchRange;
            if (vx > searchRange) vx = searchRange;
            if (vy < -searchRange) vy = -searchRange;
            if (vy > searchRange) vy = searchRange;

            int cost = PaddedSad(a, b, stride, x0, y0, blockSize, vx, vy) + lambda * (Abs(vx) + Abs(vy));

            // Keep the first of equal costs, so every run picks the same vector.
            if (cost < best)
            {
                best = cost;
                bestX = vx;
                bestY = vy;
            }
        }

        static int Abs(int value)
        {
            return value < 0 ? -value : value;
        }

        /// <summary>
        /// Writes the 3x3 median of each vector component into <paramref name="vectorsX"/> and <paramref name="vectorsY"/>.
        /// </summary>
        public static void Median(sbyte* rawX, sbyte* rawY, int gridWidth, int gridHeight, sbyte* vectorsX, sbyte* vectorsY)
        {
            int* xs = stackalloc int[9];
            int* ys = stackalloc int[9];

            for (int row = 0; row < gridHeight; row++)
            {
                for (int column = 0; column < gridWidth; column++)
                {
                    int count = 0;
                    for (int j = -1; j <= 1; j++)
                    {
                        for (int i = -1; i <= 1; i++)
                        {
                            int x = column + i, y = row + j;
                            // Use only the motion blocks inside the grid.
                            if (x < 0 || y < 0 || x >= gridWidth || y >= gridHeight)
                                continue;

                            xs[count] = rawX[y * gridWidth + x];
                            ys[count] = rawY[y * gridWidth + x];
                            count++;
                        }
                    }

                    Sort(xs, count);
                    Sort(ys, count);
                    // An even count takes the higher of the two middle values.
                    vectorsX[row * gridWidth + column] = (sbyte)xs[count / 2];
                    vectorsY[row * gridWidth + column] = (sbyte)ys[count / 2];
                }
            }
        }

        static void Sort(int* values, int count)
        {
            for (int i = 1; i < count; i++)
            {
                int value = values[i];
                int j = i - 1;
                while (j >= 0 && values[j] > value)
                {
                    values[j + 1] = values[j];
                    j--;
                }

                values[j + 1] = value;
            }
        }

        /// <summary>
        /// Rebuilds some pixel rows of the frame at <paramref name="tNumerator"/> / <paramref name="tDenominator"/> of the way from A to B.
        /// </summary>
        /// <remarks>
        /// Uses the math of the motion shader in fixed point. Samples past an edge repeat it.
        /// <paramref name="destination"/> points at the full frame.
        /// </remarks>
        /// <param name="warps">One byte per motion block: 1 to warp, 0 to crossfade. Null warps every block.</param>
        public static void Rebuild(byte* a, byte* b, int width, int height, sbyte* vectorsX, sbyte* vectorsY, byte* warps, int blockSize,
            int tNumerator, int tDenominator, int firstRow, int rowCount, byte* destination)
        {
            int gridWidth = GridSize(width, blockSize);
            int gridHeight = GridSize(height, blockSize);

            for (int y = firstRow; y < firstRow + rowCount; y++)
            {
                // The pixel's center in motion blocks: (y + 0.5) / blockSize - 0.5, in 1/256.
                int gridY = Math.Min(Math.Max(((2 * y + 1) * 128) / blockSize - 128, 0), (gridHeight - 1) * 256);
                int rowY0 = gridY >> 8, rowY1 = Math.Min(rowY0 + 1, gridHeight - 1), weightY = gridY & 255;

                for (int x = 0; x < width; x++)
                {
                    int gridX = Math.Min(Math.Max(((2 * x + 1) * 128) / blockSize - 128, 0), (gridWidth - 1) * 256);
                    int columnX0 = gridX >> 8, columnX1 = Math.Min(columnX0 + 1, gridWidth - 1), weightX = gridX & 255;

                    int i00 = rowY0 * gridWidth + columnX0, i01 = rowY0 * gridWidth + columnX1;
                    int i10 = rowY1 * gridWidth + columnX0, i11 = rowY1 * gridWidth + columnX1;

                    // Vectors in 1/256 pixel, warp weight in 1/256.
                    int motionX = Bilinear(vectorsX[i00] * 256, vectorsX[i01] * 256, vectorsX[i10] * 256, vectorsX[i11] * 256, weightX, weightY);
                    int motionY = Bilinear(vectorsY[i00] * 256, vectorsY[i01] * 256, vectorsY[i10] * 256, vectorsY[i11] * 256, weightX, weightY);
                    int warp = warps == null ? 256 : Bilinear(warps[i00] * 256, warps[i01] * 256, warps[i10] * 256, warps[i11] * 256, weightX, weightY);
                    motionX = Divide(motionX * warp, 256);
                    motionY = Divide(motionY * warp, 256);

                    int centerX = x * 256 + 128, centerY = y * 256 + 128;
                    // Sample A behind by motion * t, and B ahead by the rest.
                    int shiftAX = Divide(motionX * tNumerator, tDenominator), shiftAY = Divide(motionY * tNumerator, tDenominator);
                    int shiftBX = motionX - shiftAX, shiftBY = motionY - shiftAY;

                    byte* output = destination + (y * width + x) * 4;
                    for (int channel = 0; channel < 4; channel++)
                    {
                        int fromA = SampleBilinear(a, width, height, centerX - shiftAX, centerY - shiftAY, channel);
                        int fromB = SampleBilinear(b, width, height, centerX + shiftBX, centerY + shiftBY, channel);
                        output[channel] = (byte)((fromA * (tDenominator - tNumerator) + fromB * tNumerator + tDenominator / 2) / tDenominator);
                    }
                }
            }
        }

        /// <summary>Interpolates between four values, with weights in 1/256, and rounds. Equal corners come back exact.</summary>
        static int Bilinear(int v00, int v01, int v10, int v11, int weightX, int weightY)
        {
            int top = v00 * (256 - weightX) + v01 * weightX;
            int bottom = v10 * (256 - weightX) + v11 * weightX;
            return Divide(top * (256 - weightY) + bottom * weightY, 65536);
        }

        /// <summary>Divides and rounds to the nearest. A half rounds away from zero.</summary>
        static int Divide(int value, int divisor)
        {
            return value >= 0 ? (value + divisor / 2) / divisor : -((-value + divisor / 2) / divisor);
        }

        /// <summary>Samples one channel at a position in 1/256 pixel, where pixel n has its center at n * 256 + 128.</summary>
        static int SampleBilinear(byte* plane, int width, int height, int x256, int y256, int channel)
        {
            int px = x256 - 128, py = y256 - 128;
            int x0 = px >> 8, y0 = py >> 8;
            int weightX = px & 255, weightY = py & 255;
            int xa = Clamp(x0, width), xb = Clamp(x0 + 1, width);
            int ya = Clamp(y0, height), yb = Clamp(y0 + 1, height);

            int top = plane[(ya * width + xa) * 4 + channel] * (256 - weightX) + plane[(ya * width + xb) * 4 + channel] * weightX;
            int bottom = plane[(yb * width + xa) * 4 + channel] * (256 - weightX) + plane[(yb * width + xb) * 4 + channel] * weightX;
            return (top * (256 - weightY) + bottom * weightY + 32768) >> 16;
        }

        /// <summary>
        /// Adds the squared RGB error of each motion block of <paramref name="rebuilt"/> to <paramref name="errors"/>.
        /// </summary>
        /// <remarks>
        /// <paramref name="errors"/> has one sum per motion block.
        /// With <paramref name="hasAlpha"/>, puts both frames over <see cref="ScoreGray"/> first, so invisible colors don't count.
        /// </remarks>
        public static void AddBlockErrors(byte* truth, byte* rebuilt, int width, int height, int blockSize, bool hasAlpha, long* errors)
        {
            int gridWidth = GridSize(width, blockSize);

            for (int y = 0; y < height; y++)
            {
                long* rowErrors = errors + (y / blockSize) * gridWidth;

                for (int x = 0; x < width; x++)
                {
                    byte* t = truth + (y * width + x) * 4;
                    byte* r = rebuilt + (y * width + x) * 4;
                    int error = 0;

                    for (int channel = 0; channel < 3; channel++)
                    {
                        int difference = hasAlpha ? Composite(t[channel], t[3]) - Composite(r[channel], r[3]) : t[channel] - r[channel];
                        error += difference * difference;
                    }

                    rowErrors[x / blockSize] += error;
                }
            }
        }

        static int Composite(int color, int alpha)
        {
            return (color * alpha + ScoreGray * (255 - alpha) + 127) / 255;
        }

        /// <summary>
        /// Returns true when a motion block should warp: its motion error is at most (100 - <paramref name="biasPercent"/>)% of its crossfade error.
        /// </summary>
        public static bool KeepsMotion(long motionError, long crossfadeError, int biasPercent)
        {
            return motionError * 100 <= crossfadeError * (100 - biasPercent);
        }

        /// <summary>
        /// Writes a motion field into <paramref name="destination"/>: the x plane, the y plane, then one bit per motion block.
        /// </summary>
        /// <remarks>
        /// <paramref name="destination"/> must hold <see cref="FieldSize"/> bytes. The bits go from the lowest one up, and a set bit means warp.
        /// </remarks>
        public static void PackField(sbyte* vectorsX, sbyte* vectorsY, byte* warps, int blockCount, byte* destination)
        {
            for (int i = 0; i < blockCount; i++)
            {
                destination[i] = (byte)vectorsX[i];
                destination[blockCount + i] = (byte)vectorsY[i];
            }

            byte* bits = destination + blockCount * 2;
            int bitBytes = (blockCount + 7) / 8;
            for (int i = 0; i < bitBytes; i++)
            {
                bits[i] = 0;
            }

            for (int i = 0; i < blockCount; i++)
            {
                if (warps[i] != 0)
                    bits[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        /// <summary>Reads back a motion field that <see cref="PackField"/> wrote. Every warp byte becomes 1 or 0.</summary>
        public static void UnpackField(byte* source, int blockCount, sbyte* vectorsX, sbyte* vectorsY, byte* warps)
        {
            byte* bits = source + blockCount * 2;

            for (int i = 0; i < blockCount; i++)
            {
                vectorsX[i] = (sbyte)source[i];
                vectorsY[i] = (sbyte)source[blockCount + i];
                warps[i] = (byte)((bits[i >> 3] >> (i & 7)) & 1);
            }
        }
    }
}
