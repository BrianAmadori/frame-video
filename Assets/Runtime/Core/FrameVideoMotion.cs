using System;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The motion field's inner loops: block matching between two stored frames, the 3x3 median, the CPU rebuild of an in-between frame,
    /// per-block errors and the field's packing. A video baked with motion stores, per pair of neighboring stored frames, one vector per block
    /// and one bit that says whether the block warps with it (1) or crossfades (0). The shader rebuilds frames between them.
    /// </summary>
    /// <remarks>
    /// Plain pointer code with no managed objects, so Burst compiles it, and integer math throughout, so Burst and managed code give the same bytes.
    /// Frames are RGBA32 with rows bottom first, at the stream's padded size, and a field's blocks run in the same order.
    /// A vector v is in whole pixels and points from frame A to frame B. Matching is symmetric about the middle of the pair:
    /// it compares A at p - v / 2 with B at p + v / 2, so a vector sits where the rebuild samples it.
    /// </remarks>
    public static unsafe class FrameVideoMotion
    {
        /// <summary>The fewest frames a stored frame stands for, decoded frames in between included.</summary>
        public const int MinInterval = 2;

        /// <summary>The most frames a stored frame stands for.</summary>
        public const int MaxInterval = 4;

        /// <summary>The field block sizes a stream can hold, in pixels.</summary>
        public const int SmallBlock = 8, LargeBlock = 16;

        /// <summary>The search ranges a bake can use, in pixels of motion between two stored frames.</summary>
        public const int ShortRange = 16, LongRange = 32;

        /// <summary>
        /// The fine search tries this many pixels each way around the coarse match. The coarse search steps 4 pixels, so 2 each way reaches every
        /// vector between its steps.
        /// </summary>
        const int FineRadius = 2;

        /// <summary>The cost of one pixel of vector length, per 64 pixels of block, so a tie goes to the shorter vector.</summary>
        const int FineLambdaPer64 = 16;

        /// <summary>The coarse search's cost of one quarter-resolution pixel of vector length, per 16 quarter pixels of support.</summary>
        const int CoarseLambdaPer16 = 8;

        /// <summary>The gray alpha frames are scored over, as the measurement composited them.</summary>
        public const int ScoreGray = 128;

        /// <summary>Returns the number of field blocks across <paramref name="pixels"/> pixels.</summary>
        public static int GridSize(int pixels, int blockSize)
        {
            return (pixels + blockSize - 1) / blockSize;
        }

        /// <summary>Returns the unpacked size of a field of <paramref name="blockCount"/> blocks: the x plane, the y plane, then one bit per block.</summary>
        public static int FieldSize(int blockCount)
        {
            return blockCount * 2 + (blockCount + 7) / 8;
        }

        /// <summary>True when <paramref name="value"/> is a block size a stream can hold.</summary>
        public static bool IsBlockSize(int value)
        {
            return value == SmallBlock || value == LargeBlock;
        }

        /// <summary>True when <paramref name="value"/> is a search range a bake can use.</summary>
        public static bool IsSearchRange(int value)
        {
            return value == ShortRange || value == LongRange;
        }

        /// <summary>
        /// Copies <paramref name="pixelCount"/> RGBA32 pixels into the plane the search matches on. With <paramref name="hasAlpha"/>,
        /// color is premultiplied by alpha, so invisible color never matches. Without it, alpha becomes 255.
        /// </summary>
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
        /// Averages each 4x4 pixel square of a <paramref name="width"/> x <paramref name="height"/> plane, both multiples of 4, into one pixel
        /// of the quarter-resolution plane <paramref name="quarter"/>.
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
        /// Returns the sum of absolute differences over RGBA between A sampled at p - v / 2 and B sampled at p + v / 2,
        /// over the <paramref name="size"/> x <paramref name="size"/> square of pixels p whose first corner is (<paramref name="x0"/>, <paramref name="y0"/>).
        /// An odd vector component samples halfway between pixels, as the rounded average of the two, and samples past an edge repeat the edge.
        /// </summary>
        public static int Sad(byte* a, byte* b, int width, int height, int x0, int y0, int size, int vx, int vy)
        {
            // Each side's sample is the average of the pixels at offsets o0 and o1, which are equal for an even component.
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

        /// <summary>
        /// The pixels of edge padding the search needs around a full-resolution plane, so it never samples outside: half the search range,
        /// one for a half-pixel tap, and a block, since the last block column or row can reach past the frame.
        /// </summary>
        public static int FullPadding(int blockSize, int searchRange)
        {
            return searchRange / 2 + 1 + blockSize;
        }

        /// <summary>The pixels of edge padding the search needs around a quarter-resolution plane.</summary>
        public static int QuarterPadding(int blockSize, int searchRange)
        {
            return searchRange / 8 + 2 + blockSize / 4 + 1;
        }

        /// <summary>
        /// Copies a <paramref name="width"/> x <paramref name="height"/> RGBA plane into <paramref name="padded"/>, (width + 2 x padding) x (height + 2 x padding),
        /// repeating its edges into the padding. A sample in the padding equals <see cref="Sad"/>'s clamped sample there.
        /// </summary>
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
        /// <see cref="Sad"/> on padded planes: the same sum, without the clamps. <paramref name="a"/> and <paramref name="b"/> point at pixel (0, 0)
        /// inside their padding, rows <paramref name="stride"/> bytes apart. Every sample must fall inside the padding.
        /// </summary>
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
        /// Finds the vector of every block in block row <paramref name="row"/>: a coarse search on the quarter-resolution planes,
        /// in steps of 4 pixels out to <paramref name="searchRange"/>, then a full-resolution search of 2 pixels each way around it,
        /// plus the zero vector and the vector of the block to the left. Rows are independent, so they may run on several threads.
        /// </summary>
        /// <param name="a">Frame A's match plane, <paramref name="width"/> x <paramref name="height"/>, padded by <see cref="FullPadding"/> with <see cref="PadPlane"/>, pointing at pixel (0, 0).</param>
        /// <param name="b">Frame B's match plane, padded the same way.</param>
        /// <param name="quarterA">Frame A's quarter-resolution plane, from <see cref="QuarterPlane"/>, padded by <see cref="QuarterPadding"/>, pointing at pixel (0, 0).</param>
        /// <param name="quarterB">Frame B's quarter-resolution plane, padded the same way.</param>
        /// <param name="width">The unpadded planes' width, a multiple of 4.</param>
        /// <param name="height">The unpadded planes' height, a multiple of 4.</param>
        /// <param name="blockSize">The field's block size, 8 or 16.</param>
        /// <param name="searchRange">The longest vector component, 16 or 32.</param>
        /// <param name="row">The block row to search.</param>
        /// <param name="vectorsX">Receives the row's x components, at the row's place in a grid of <see cref="GridSize"/> blocks across.</param>
        /// <param name="vectorsY">Receives the row's y components.</param>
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

                for (int dy = -FineRadius; dy <= FineRadius; dy++)
                {
                    for (int dx = -FineRadius; dx <= FineRadius; dx++)
                    {
                        TryFine(a, b, stride, x0, y0, blockSize, searchRange, fineLambda, coarseX * 4 + dx, coarseY * 4 + dy, ref best, ref bestX, ref bestY);
                    }
                }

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

            // Candidates come in a fixed order, and only a strictly lower cost wins, so every run picks the same vector.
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
        /// Writes the 3x3 median of each component of <paramref name="rawX"/> and <paramref name="rawY"/> into <paramref name="vectorsX"/> and <paramref name="vectorsY"/>.
        /// A block on the grid's edge takes the median of the neighbors it has, the upper one of the middle two when they are even.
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
                            if (x < 0 || y < 0 || x >= gridWidth || y >= gridHeight)
                                continue;

                            xs[count] = rawX[y * gridWidth + x];
                            ys[count] = rawY[y * gridWidth + x];
                            count++;
                        }
                    }

                    Sort(xs, count);
                    Sort(ys, count);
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
        /// Rebuilds the frame at <paramref name="tNumerator"/> / <paramref name="tDenominator"/> of the way from A to B, as the motion shader does,
        /// in fixed point: the vector and the per-block warp weight are each sampled bilinearly from the block grid, and multiplied,
        /// A is sampled at p - motion * t, B at p + motion * (1 - t), and the two are blended by t. Rows bottom first, RGBA32, edges repeat.
        /// </summary>
        /// <param name="warps">One byte per block: 1 to warp, 0 to crossfade. Null warps every block.</param>
        public static void Rebuild(byte* a, byte* b, int width, int height, sbyte* vectorsX, sbyte* vectorsY, byte* warps, int blockSize,
            int tNumerator, int tDenominator, int firstRow, int rowCount, byte* destination)
        {
            int gridWidth = GridSize(width, blockSize);
            int gridHeight = GridSize(height, blockSize);

            for (int y = firstRow; y < firstRow + rowCount; y++)
            {
                // The pixel center in block units, in 1/256ths: (y + 0.5) / blockSize - 0.5, which puts a block's own center at its index.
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

        /// <summary>Bilinear between four values, weights in 1/256, rounded to nearest. Exact for equal corners.</summary>
        static int Bilinear(int v00, int v01, int v10, int v11, int weightX, int weightY)
        {
            int top = v00 * (256 - weightX) + v01 * weightX;
            int bottom = v10 * (256 - weightX) + v11 * weightX;
            return Divide(top * (256 - weightY) + bottom * weightY, 65536);
        }

        /// <summary>Divides and rounds to nearest, halves away from zero, the same for negative values.</summary>
        static int Divide(int value, int divisor)
        {
            return value >= 0 ? (value + divisor / 2) / divisor : -((-value + divisor / 2) / divisor);
        }

        /// <summary>Samples one channel at a position in 1/256 pixel, pixel centers at n * 256 + 128, edges repeating, rounded to nearest.</summary>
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
        /// Adds each block's squared RGB error between <paramref name="truth"/> and <paramref name="rebuilt"/> to <paramref name="errors"/>,
        /// one sum per block of a grid <see cref="GridSize"/> blocks across. With <paramref name="hasAlpha"/>, both are composited over
        /// <see cref="ScoreGray"/> first, as a viewer sees them.
        /// </summary>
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
        /// True when a block keeps its motion: its motion error is at most its crossfade error scaled by (100 - <paramref name="biasPercent"/>) / 100.
        /// A positive bias favors crossfade, a negative one favors motion.
        /// </summary>
        public static bool KeepsMotion(long motionError, long crossfadeError, int biasPercent)
        {
            return motionError * 100 <= crossfadeError * (100 - biasPercent);
        }

        /// <summary>
        /// Packs a field into <paramref name="destination"/>, <see cref="FieldSize"/> bytes: the x plane, the y plane, then one bit per block,
        /// least significant bit first, set for a block that warps.
        /// </summary>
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

        /// <summary>Unpacks a field <see cref="PackField"/> packed. Every warp byte becomes 1 or 0.</summary>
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
