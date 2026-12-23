using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>How a <see cref="FrameVideoReader"/> returns each frame.</summary>
    public enum FrameVideoFrameLayout
    {
        /// <summary>The full compressed frame that a texture needs. <see cref="FrameVideoReader.Take"/> returns it.</summary>
        Expanded,

        /// <summary>Only the frame's stored blocks and their runs, unpacked. <see cref="FrameVideoReader.TakeStored"/> returns them.</summary>
        StoredRuns,
    }

    /// <summary>A frame's stored blocks and their runs. Valid until the reader's next take.</summary>
    public struct FrameVideoStoredFrame
    {
        /// <summary>The frame's unpacked data: its block map, then its stored blocks.</summary>
        public byte[] data;

        /// <summary>Where the stored blocks start in <see cref="data"/>.</summary>
        public int storedStart;

        /// <summary>The size of the stored blocks, in bytes.</summary>
        public int storedLength;

        /// <summary>
        /// The runs, <see cref="FrameVideoBlockMap.IntsPerRun"/> ints each, as <see cref="FrameVideoBlockMap.GetStoredRuns"/> lists them.
        /// </summary>
        public int[] runs;

        /// <summary>How many runs <see cref="runs"/> holds.</summary>
        public int runCount;
    }

    /// <summary>
    /// Reads one surface's frames from a stream file, ahead of time and off the main thread.
    /// </summary>
    /// <remarks>
    /// Keeps the shown frame and the 3 that come next in the direction the video plays. A shared background worker reads those 3.
    /// The reader finds the direction from the frames it is asked for.
    /// Call it from the main thread only, and dispose it when the surface stops showing frames.
    /// </remarks>
    public sealed class FrameVideoReader : IDisposable
    {
        /// <summary>How many frames a reader keeps: the shown one, and the ones read ahead.</summary>
        public const int RingSize = 4;

        const int ReadAheadCount = RingSize - 1;

        /// <summary>The ring plus a spare buffer for the next stored frame, which only a video with motion uses.</summary>
        const int SlotCount = RingSize + 1;

        enum SlotState
        {
            Free,
            Requested,
            Ready,
            Failed,
        }

        sealed class Slot
        {
            public int frame = -1;
            public SlotState state;
            public int generation;
            public bool isReading;

            /// <summary>The full frame, or its unpacked data for <see cref="FrameVideoFrameLayout.StoredRuns"/>.</summary>
            public byte[] pixels;

            // Each read sets these, for StoredRuns only.
            public int[] runs;
            public int runCount;
            public int storedStart;
            public int storedLength;

            /// <summary>The unpacked motion field from this frame to the next. Null without motion.</summary>
            public byte[] motion;

            /// <summary>True when a motion pair starts at this slot's frame, so <see cref="motion"/> holds its field.</summary>
            public bool hasMotion;
        }

        /// <summary>Guards the state of the slots, which the worker and the main thread both change.</summary>
        readonly object gate = new object();

        /// <summary>Guards the open stream file and the buffers that every read shares.</summary>
        readonly object fileGate = new object();

        readonly Slot[] slots = new Slot[SlotCount];
        readonly List<int> heldFrames = new List<int>(RingSize);
        readonly List<int> framesToDrop = new List<int>(RingSize);
        readonly List<int> framesToRequest = new List<int>(RingSize);

        Stream stream;
        FrameVideoStreamHeader headerValue;

        /// <summary>Receives a frame as the stream file stores it. Is <see cref="frameData"/> itself when the frames aren't packed.</summary>
        byte[] packedData;

        /// <summary>Receives an unpacked frame, plus <see cref="FrameVideoLz4Decoder.Slack"/> spare bytes for the decoder.</summary>
        byte[] frameData;

        /// <summary>Receives a motion field as the stream file stores it. Null without motion.</summary>
        byte[] packedMotion;
        string openPath;

        /// <summary>True when the file at <see cref="failedPath"/>, last written at <see cref="failedWriteTime"/>, failed to open.</summary>
        bool hasOpenFailed;

        string failedPath;
        DateTime failedWriteTime;
        bool isDisposed;

        /// <summary>The last frame that a take asked for, or -1 before the first one.</summary>
        int lastFrame = -1;

        /// <summary>The video's last direction, <see cref="FrameVideoReadAhead.Forward"/> or <see cref="FrameVideoReadAhead.Backward"/>.</summary>
        int direction = FrameVideoReadAhead.Forward;

        int missCountValue;
        string lastErrorValue;

        static FrameVideoReader()
        {
            // Log the cache's warnings here because Core has no engine references.
            FrameVideoStreamCache.warning += message => Debug.LogWarning(message);
        }

        /// <summary>
        /// Loads the stream file into memory, whatever the video's own Load Type is. Applies the next time the reader opens a file.
        /// </summary>
        public bool compressedInMemory { get; set; }

        /// <summary>Returns the load type to open <paramref name="video"/> with.</summary>
        FrameVideoLoadType LoadTypeOf(FrameVideo video)
        {
            return compressedInMemory ? FrameVideoLoadType.CompressedInMemory : FrameVideoSettings.Current.LoadTypeOf(video.streamId);
        }

        /// <summary>
        /// Opens <paramref name="video"/>'s stream file before the first take, so it can start loading into memory.
        /// Returns false when it can't be opened.
        /// </summary>
        /// <remarks>Call it on the thread that takes the frames.</remarks>
        public bool Prepare(FrameVideo video)
        {
            if (isDisposed)
                throw new ObjectDisposedException(nameof(FrameVideoReader));

            return Open(video);
        }

        /// <summary>
        /// Creates a reader with no file open. <see cref="Prepare"/> or the first take opens one.
        /// </summary>
        /// <param name="layout">How the reader returns each frame: through <see cref="Take"/> or <see cref="TakeStored"/>.</param>
        public FrameVideoReader(FrameVideoFrameLayout layout = FrameVideoFrameLayout.Expanded)
        {
            this.layout = layout;

            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = new Slot();
            }

            FrameVideoWorker.AddReader();
        }

        /// <summary>How this reader returns each frame.</summary>
        public FrameVideoFrameLayout layout { get; }

        /// <summary>The header of the open stream file, or null while no file is open.</summary>
        public FrameVideoStreamHeader header => headerValue;

        /// <summary>
        /// How many frames were read late, so their take had to wait.
        /// </summary>
        /// <remarks>
        /// The first frame and a jump always count. Playing steadily forward or backward shouldn't. A frame that fails to read doesn't count.
        /// </remarks>
        public int missCount => missCountValue;

        /// <summary>Why the reader last failed to open a stream file or to read a frame. Null before any failure.</summary>
        public string lastError => lastErrorValue;

        /// <summary>
        /// Returns a frame of <paramref name="video"/> as the full compressed frame that its texture needs, or null when it can't be read.
        /// </summary>
        /// <remarks>
        /// Waits only when the frame isn't read yet, as after a seek. Asks the worker to read the frames that come next.
        /// The returned buffer stays valid until the next take. Call it on an <see cref="FrameVideoFrameLayout.Expanded"/> reader only.
        /// </remarks>
        public byte[] Take(FrameVideo video, int frame)
        {
            if (layout != FrameVideoFrameLayout.Expanded)
                throw new InvalidOperationException("A reader of stored runs hands over frames through TakeStored.");

            Slot shown = TakeSlot(video, frame);
            return shown?.pixels;
        }

        /// <summary>
        /// Gets a frame of <paramref name="video"/> as its stored blocks and their runs. Returns false when it can't be read.
        /// </summary>
        /// <remarks>
        /// Waits and reads ahead like <see cref="Take"/>. <paramref name="stored"/> stays valid until the next take.
        /// Call it on a <see cref="FrameVideoFrameLayout.StoredRuns"/> reader only.
        /// </remarks>
        public bool TakeStored(FrameVideo video, int frame, out FrameVideoStoredFrame stored)
        {
            if (layout != FrameVideoFrameLayout.StoredRuns)
                throw new InvalidOperationException("A reader of expanded frames hands over frames through Take.");

            Slot shown = TakeSlot(video, frame);
            return ToStored(shown, out stored);
        }

        /// <summary>Returns the slot that holds <paramref name="frame"/>, or null when the frame can't be read.</summary>
        Slot TakeSlot(FrameVideo video, int frame)
        {
            if (isDisposed)
                throw new ObjectDisposedException(nameof(FrameVideoReader));

            if (!Open(video))
                return null;

            int frameCount = headerValue.frameCount;
            frame = Mathf.Clamp(frame, 0, frameCount - 1);

            direction = FrameVideoReadAhead.DirectionOf(lastFrame, frame, frameCount, video.wrap, ReadAheadCount, direction);
            lastFrame = frame;

            Slot shown;
            byte[] shownPixels;
            bool mustReadHere = false;
            bool isMissed;

            lock (gate)
            {
                heldFrames.Clear();

                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i].state != SlotState.Free)
                        heldFrames.Add(slots[i].frame);
                }

                FrameVideoReadAhead.Plan(frame, frameCount, video.wrap, ReadAheadCount, direction, heldFrames, framesToDrop, framesToRequest);

                // Keep the next stored frame in both directions, because the shader blends toward it.
                int following = FollowingFrame(headerValue, frame);
                if (following >= 0)
                {
                    framesToDrop.Remove(following);
                    if (!heldFrames.Contains(following) && !framesToRequest.Contains(following))
                        framesToRequest.Insert(0, following);
                }

                for (int i = 0; i < slots.Length; i++)
                {
                    Slot slot = slots[i];
                    bool isDropped = slot.state != SlotState.Free && framesToDrop.Contains(slot.frame);

                    if (isDropped)
                        Release(slot);
                }

                shown = FindHeld(frame);

                isMissed = shown == null || shown.state != SlotState.Ready;

                if (shown == null)
                    shown = Claim(FindFreeSlot(true), frame);

                while (shown.isReading)
                {
                    Monitor.Wait(gate);
                }

                // Read a queued frame here, or the main thread would wait behind other readers.
                if (shown.state == SlotState.Requested)
                {
                    shown.generation++;
                    shown.isReading = true;
                    mustReadHere = true;
                }

                shownPixels = shown.pixels;
            }

            if (mustReadHere)
                ReadIntoSlot(shown, shownPixels, frame, shown.generation);

            lock (gate)
            {
                for (int i = 0; i < framesToRequest.Count; i++)
                {
                    Slot free = FindFreeSlot(false);
                    if (free == null)
                        break;

                    Claim(free, framesToRequest[i]);
                    FrameVideoWorker.Enqueue(this, Array.IndexOf(slots, free), free.generation);
                }

                if (shown.state != SlotState.Ready)
                {
                    lastErrorValue = $"Frame video '{video.name}' can't read frame {frame} of its stream file {openPath}.";
                    return null;
                }

                // A failed read is an error, not a late frame.
                if (isMissed)
                    missCountValue++;

                return shown;
            }
        }

        /// <summary>
        /// Returns the motion field from <paramref name="frame"/> to the next stored frame, or null when there is none.
        /// </summary>
        /// <remarks>
        /// The last frame has no field. Call it right after taking the frame, because it also returns null for a frame that isn't buffered.
        /// The field is unpacked, in the layout of <see cref="FrameVideoMotion.PackField"/>. The returned buffer stays valid until the next take.
        /// </remarks>
        public byte[] TakeMotionField(int frame)
        {
            lock (gate)
            {
                Slot slot = FindHeld(frame);
                bool hasField = slot != null && slot.state == SlotState.Ready && slot.hasMotion;
                return hasField ? slot.motion : null;
            }
        }

        /// <summary>
        /// Returns the full compressed frame if it is already read, or null. Never waits.
        /// </summary>
        /// <remarks>
        /// Asks the worker to read a frame that isn't buffered, if a buffer is free, so a later call can return it.
        /// The returned buffer stays valid until the next take. Call it on an <see cref="FrameVideoFrameLayout.Expanded"/> reader only.
        /// </remarks>
        public byte[] PeekOrRequestFrame(int frame)
        {
            if (layout != FrameVideoFrameLayout.Expanded)
                throw new InvalidOperationException("A reader of stored runs hands over frames through PeekOrRequestStored.");

            return PeekOrRequestSlot(frame)?.pixels;
        }

        /// <summary>
        /// Gets the stored blocks and runs of a frame that is already read, or returns false. Never waits.
        /// </summary>
        /// <remarks>
        /// Asks the worker for the frame like <see cref="PeekOrRequestFrame"/>. <paramref name="stored"/> stays valid until the next take.
        /// Call it on a <see cref="FrameVideoFrameLayout.StoredRuns"/> reader only.
        /// </remarks>
        public bool PeekOrRequestStored(int frame, out FrameVideoStoredFrame stored)
        {
            if (layout != FrameVideoFrameLayout.StoredRuns)
                throw new InvalidOperationException("A reader of expanded frames hands over frames through PeekOrRequestFrame.");

            return ToStored(PeekOrRequestSlot(frame), out stored);
        }

        /// <summary>
        /// Returns the ready slot that holds <paramref name="frame"/>, or null. Requests a frame that isn't buffered, if a slot is free.
        /// </summary>
        Slot PeekOrRequestSlot(int frame)
        {
            lock (gate)
            {
                if (headerValue == null || frame < 0 || frame >= headerValue.frameCount)
                    return null;

                Slot slot = FindHeld(frame);
                if (slot != null)
                    return slot.state == SlotState.Ready ? slot : null;

                Slot free = FindFreeSlot(false);
                if (free != null)
                {
                    Claim(free, frame);
                    FrameVideoWorker.Enqueue(this, Array.IndexOf(slots, free), free.generation);
                }

                return null;
            }
        }

        /// <summary>
        /// Points <paramref name="stored"/> at a slot's stored blocks and runs, without copying them. Returns false for a null slot.
        /// </summary>
        static bool ToStored(Slot slot, out FrameVideoStoredFrame stored)
        {
            stored = default;
            if (slot == null)
                return false;

            stored.data = slot.pixels;
            stored.storedStart = slot.storedStart;
            stored.storedLength = slot.storedLength;
            stored.runs = slot.runs;
            stored.runCount = slot.runCount;
            return true;
        }

        /// <summary>
        /// Returns the stored frame that the shader blends toward, or -1 for the last frame or a video without motion.
        /// </summary>
        static int FollowingFrame(FrameVideoStreamHeader header, int frame)
        {
            if (header == null || !header.hasMotion)
                return -1;

            return frame + 1 < header.frameCount ? frame + 1 : -1;
        }

        /// <summary>
        /// Closes the stream file and drops every buffered frame. Waits for a read that has already started.
        /// </summary>
        public void Dispose()
        {
            if (isDisposed)
                return;

            Close();
            isDisposed = true;
            FrameVideoWorker.RemoveReader();
        }

        /// <summary>
        /// Reads a requested frame into its slot, unless the slot's <paramref name="generation"/> has changed. Runs on the worker thread.
        /// </summary>
        internal void ReadRequestedFrame(int slotIndex, int generation)
        {
            Slot slot = slots[slotIndex];
            int frame;

            lock (gate)
            {
                // Skip a slot that was dropped or reused, or that the main thread took.
                bool isStillWanted = !isDisposed && slot.generation == generation && slot.state == SlotState.Requested;
                if (!isStillWanted)
                    return;

                slot.isReading = true;
                frame = slot.frame;
            }

            ReadIntoSlot(slot, slot.pixels, frame, generation);
        }

        bool Open(FrameVideo video)
        {
            // Compare the paths, because a new import writes a new stream file.
            string path = video.streamPath;

            bool isOpen = stream != null && path == openPath;
            if (isOpen)
                return true;

            // Don't retry a failed file until it changes, or every frame would log a warning.
            DateTime writeTime = LastWriteTimeOf(path);
            bool hasFailedBefore = hasOpenFailed && path == failedPath && writeTime == failedWriteTime;
            if (hasFailedBefore)
                return false;

            Close();

            Stream opened = null;

            try
            {
                if (path == null)
                    throw new FileNotFoundException("The frame video has no stream file to read.");

                opened = FrameVideoStreamCache.Open(path, LoadTypeOf(video), video.name);
                FrameVideoStreamHeader openedHeader = FrameVideoStreamFormat.ReadHeader(opened);

                lock (fileGate)
                {
                    stream = opened;
                    headerValue = openedHeader;
                    bool isPacked = openedHeader.compression != FrameVideoStreamFormat.CompressionNone;

                    // Packed frames with stored runs unpack straight into the slots.
                    bool needsFrameData = layout == FrameVideoFrameLayout.Expanded || !isPacked;
                    frameData = needsFrameData ? new byte[openedHeader.largestFrameSize + FrameVideoLz4Decoder.Slack] : null;
                    packedData = isPacked ? new byte[openedHeader.packedBufferSize] : frameData;
                    packedMotion = openedHeader.hasMotion ? new byte[openedHeader.motionFieldSize] : null;
                }

                // With stored runs, the slots don't need space for the empty blocks.
                int slotSize = layout == FrameVideoFrameLayout.Expanded ? openedHeader.expandedFrameSize : openedHeader.largestFrameSize + FrameVideoLz4Decoder.Slack;

                lock (gate)
                {
                    for (int i = 0; i < slots.Length; i++)
                    {
                        // Only a video with motion uses the spare buffer.
                        bool isUsed = i < RingSize || openedHeader.hasMotion;
                        if (!isUsed)
                        {
                            slots[i].pixels = null;
                            slots[i].motion = null;
                            continue;
                        }

                        byte[] pixels = slots[i].pixels;
                        bool fits = pixels != null && pixels.Length == slotSize;

                        if (!fits)
                            slots[i].pixels = new byte[slotSize];

                        int motionSize = openedHeader.hasMotion ? openedHeader.motionFieldSize + FrameVideoLz4Decoder.Slack : 0;
                        bool motionFits = slots[i].motion != null && slots[i].motion.Length == motionSize;
                        if (!motionFits)
                            slots[i].motion = motionSize > 0 ? new byte[motionSize] : null;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException)
            {
                opened?.Dispose();
                hasOpenFailed = true;
                failedPath = path;
                failedWriteTime = writeTime;
                lastErrorValue = $"Frame video '{video.name}' can't read its stream file {path}: {exception.Message}";
                Debug.LogWarning(lastErrorValue, video);
                return false;
            }

            openPath = path;
            hasOpenFailed = false;
            failedPath = null;
            return true;
        }

        static DateTime LastWriteTimeOf(string path)
        {
            if (path == null)
                return DateTime.MinValue;

            return File.GetLastWriteTimeUtc(path);
        }

        void Close()
        {
            lock (gate)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    Release(slots[i]);
                }

                while (IsAnySlotReading())
                {
                    Monitor.Wait(gate);
                }
            }

            lock (fileGate)
            {
                stream?.Dispose();
                stream = null;
                headerValue = null;
                packedData = null;
                frameData = null;
                packedMotion = null;
            }

            openPath = null;
            lastFrame = -1;
            direction = FrameVideoReadAhead.Forward;
        }

        /// <summary>The open stream, or null while no file is open. For tests.</summary>
        internal Stream openStream
        {
            get
            {
                lock (fileGate)
                {
                    return stream;
                }
            }
        }

        /// <summary>Returns the frame of every buffer in use, read or not. For tests.</summary>
        internal List<int> GetHeldFrames()
        {
            List<int> held = new List<int>(RingSize);

            lock (gate)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i].state != SlotState.Free)
                        held.Add(slots[i].frame);
                }
            }

            return held;
        }

        /// <summary>Returns true when <paramref name="frame"/> is read and ready to show. For tests.</summary>
        internal bool IsReady(int frame)
        {
            lock (gate)
            {
                Slot slot = FindHeld(frame);
                return slot != null && slot.state == SlotState.Ready;
            }
        }

        /// <summary>
        /// Reads a frame and its motion field into a slot, then marks the slot as ready or failed.
        /// </summary>
        /// <remarks>
        /// Set <see cref="Slot.isReading"/> before the call, or another read could use the buffer at the same time. The call clears it.
        /// </remarks>
        /// <param name="slot">The slot that receives the frame.</param>
        /// <param name="pixels">The slot's buffer.</param>
        /// <param name="frame">The frame to read.</param>
        /// <param name="generation">The slot's generation when the read started. A slot that has changed since keeps its state.</param>
        void ReadIntoSlot(Slot slot, byte[] pixels, int frame, int generation)
        {
            bool isRead = false;

            try
            {
                lock (fileGate)
                {
                    if (stream != null)
                    {
                        int packedSize = FrameVideoStreamFormat.ReadFrame(stream, headerValue, frame, packedData);

                        if (layout == FrameVideoFrameLayout.Expanded)
                        {
                            int size = FrameVideoFrameUnpacker.Unpack(headerValue, frame, packedData, packedSize, frameData);
                            FrameVideoBlockMap.Expand(frameData, size, headerValue.blockCount, headerValue.emptyBlock, pixels);
                        }
                        else
                        {
                            // Only read the block map, because the stored blocks stay in place.
                            int size = FrameVideoFrameUnpacker.Unpack(headerValue, frame, packedData, packedSize, pixels);
                            slot.runCount = FrameVideoBlockMap.GetStoredRuns(pixels, size, headerValue.blockCount, headerValue.blockSize, ref slot.runs, out int storedStart);
                            slot.storedStart = storedStart;
                            slot.storedLength = size - storedStart;
                        }

                        // Read the field with its frame, so the shader gets both together.
                        int pair = MotionPairFrom(headerValue, frame);
                        slot.hasMotion = pair >= 0;
                        if (slot.hasMotion)
                            FrameVideoStreamFormat.ReadMotionField(stream, headerValue, pair, packedMotion, slot.motion);

                        isRead = true;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is ObjectDisposedException)
            {
                Debug.LogWarning($"A frame video stream file failed to read frame {frame}: {exception.Message}");
            }
            finally
            {
                // Clear the flag even after an exception, or Close would wait forever.
                lock (gate)
                {
                    slot.isReading = false;

                    if (slot.generation == generation)
                        slot.state = SlotFinishedState(isRead);

                    Monitor.PulseAll(gate);
                }
            }
        }

        /// <summary>Returns the motion pair that starts at <paramref name="frame"/>, or -1 when there is none.</summary>
        static int MotionPairFrom(FrameVideoStreamHeader header, int frame)
        {
            if (!header.hasMotion)
                return -1;

            return frame < header.frameCount - 1 ? frame : -1;
        }

        // Hold the gate when calling the methods below.

        Slot FindHeld(int frame)
        {
            for (int i = 0; i < slots.Length; i++)
            {
                Slot slot = slots[i];
                bool isHeld = slot.state != SlotState.Free && slot.frame == frame;

                if (isHeld)
                    return slot;
            }

            return null;
        }

        /// <summary>
        /// Returns a free slot that isn't being read into, or null when there is none.
        /// </summary>
        /// <param name="waitForRead">True to wait for a free slot's unfinished read, instead of returning null.</param>
        Slot FindFreeSlot(bool waitForRead)
        {
            while (true)
            {
                Slot readingSlot = null;

                for (int i = 0; i < slots.Length; i++)
                {
                    Slot slot = slots[i];
                    if (slot.state != SlotState.Free || slot.pixels == null)
                        continue;

                    if (!slot.isReading)
                        return slot;

                    readingSlot = slot;
                }

                // Only wait for a read when the frame has to show now.
                bool canWait = waitForRead && readingSlot != null;
                if (!canWait)
                    return null;

                Monitor.Wait(gate);
            }
        }

        static Slot Claim(Slot slot, int frame)
        {
            slot.frame = frame;
            slot.state = SlotState.Requested;
            slot.generation++;
            return slot;
        }

        static void Release(Slot slot)
        {
            slot.frame = -1;
            slot.state = SlotState.Free;
            slot.generation++;
        }

        bool IsAnySlotReading()
        {
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].isReading)
                    return true;
            }

            return false;
        }

        static SlotState SlotFinishedState(bool isRead)
        {
            if (isRead)
                return SlotState.Ready;

            return SlotState.Failed;
        }
    }
}
