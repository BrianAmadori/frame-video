using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Reads one surface's frames from a frame video's stream file.
    /// It keeps a ring of 4 frame buffers: the shown frame and the 3 frames after it in the playing direction,
    /// which the shared background worker reads while the video plays forward or backward.
    /// The reader tells the direction from the frames it is asked for, so callers pass only the frame.
    /// Call it from the main thread only, and dispose it when the surface stops showing frames.
    /// </summary>
    public sealed class FrameVideoReader : IDisposable
    {
        /// <summary>The number of frame buffers a reader keeps: the shown frame plus the frames read ahead.</summary>
        public const int RingSize = 4;

        const int ReadAheadCount = RingSize - 1;

        /// <summary>
        /// The ring plus one spare buffer, used only in a motion stream: it holds the frame after the shown one, which the shader blends toward,
        /// whichever way the video plays or scrubs.
        /// </summary>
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
            public byte[] pixels;

            /// <summary>In a motion stream, the field from this slot's frame to the next, unpacked, read with the frame.</summary>
            public byte[] motion;

            /// <summary>True when <see cref="motion"/> holds a field: the stream has motion and a pair starts at this slot's frame.</summary>
            public bool hasMotion;
        }

        /// <summary>Guards the slots, which the worker and the main thread both change.</summary>
        readonly object gate = new object();

        /// <summary>Guards the open file and the packed and frame data buffers, which one read at a time uses.</summary>
        readonly object fileGate = new object();

        readonly Slot[] slots = new Slot[SlotCount];
        readonly List<int> heldFrames = new List<int>(RingSize);
        readonly List<int> framesToDrop = new List<int>(RingSize);
        readonly List<int> framesToRequest = new List<int>(RingSize);

        Stream stream;
        FrameVideoStreamHeader headerValue;

        /// <summary>Receives a frame's data as the file stores it. It is <see cref="frameData"/> itself for a stream with no compression.</summary>
        byte[] packedData;

        /// <summary>Receives a frame's unpacked data, with the decoder's slack past the largest frame.</summary>
        byte[] frameData;

        /// <summary>Receives a motion field's stored bytes, in a motion stream.</summary>
        byte[] packedMotion;
        string openPath;

        /// <summary>True when the last try to open a stream file failed, at <see cref="failedPath"/> as last written at <see cref="failedWriteTime"/>.</summary>
        bool hasOpenFailed;

        string failedPath;
        DateTime failedWriteTime;
        bool isDisposed;

        /// <summary>The frame the last <see cref="Take"/> asked for, or -1 before the first one on the open stream.</summary>
        int lastFrame = -1;

        /// <summary>The direction the video last played in: <see cref="FrameVideoReadAhead.Forward"/> or <see cref="FrameVideoReadAhead.Backward"/>.</summary>
        int direction = FrameVideoReadAhead.Forward;

        int missCountValue;
        string lastErrorValue;

        static FrameVideoReader()
        {
            // The cache can't log from Core, which has no engine references.
            FrameVideoStreamCache.warning += message => Debug.LogWarning(message);
        }

        /// <summary>
        /// Loads the stream file into memory when this reader opens it, whatever the video's Load Type in <see cref="FrameVideoSettings"/>.
        /// A surface sets it from its own Compressed In Memory. It takes effect the next time the reader opens a file.
        /// </summary>
        public bool compressedInMemory { get; set; }

        /// <summary>The load type this reader opens its file with: Compressed In Memory when <see cref="compressedInMemory"/> is set, otherwise the video's.</summary>
        FrameVideoLoadType LoadTypeOf(FrameVideo video)
        {
            return compressedInMemory ? FrameVideoLoadType.CompressedInMemory : FrameVideoSettings.Current.LoadTypeOf(video.streamId);
        }

        /// <summary>
        /// Opens <paramref name="video"/>'s stream file now, without reading a frame, so loading it into memory starts before the first <see cref="Take"/>.
        /// Returns false when the file can't be opened. Call it on the thread that calls Take.
        /// </summary>
        public bool Prepare(FrameVideo video)
        {
            if (isDisposed)
                throw new ObjectDisposedException(nameof(FrameVideoReader));

            return Open(video);
        }

        /// <summary>Starts a reader with no file open. The first <see cref="Take"/> opens the video's stream file.</summary>
        public FrameVideoReader()
        {
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = new Slot();
            }

            FrameVideoWorker.AddReader();
        }

        /// <summary>The header of the open stream file, or null before a <see cref="Take"/> opens one.</summary>
        public FrameVideoStreamHeader header => headerValue;

        /// <summary>
        /// The number of <see cref="Take"/> calls that had to wait for their frame, because the read-ahead hadn't read it yet, and got it.
        /// The first frame and a jump always do. Playing steadily forward or backward shouldn't. A frame that fails to read doesn't count.
        /// </summary>
        public int missCount => missCountValue;

        /// <summary>Why the last failed <see cref="Take"/> got no frame: the stream file couldn't be opened or a frame couldn't be read. Null before any failure.</summary>
        public string lastError => lastErrorValue;

        /// <summary>
        /// Returns frame <paramref name="frame"/> of <paramref name="video"/>, rebuilt into the full compressed frame its texture expects,
        /// and asks the worker to read the frames after it.
        /// Waits only when the frame isn't read yet, as after a seek.
        /// Returns null when the video's stream file can't be read.
        /// The returned buffer stays valid until the next call.
        /// </summary>
        public byte[] Take(FrameVideo video, int frame)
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

                // A motion stream keeps the frame after the shown one too, which the shader blends toward, even while playing or scrubbing backward.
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

                // Counted only once the frame is read, so a frame that fails is an error, not a late frame.
                isMissed = shown == null || shown.state != SlotState.Ready;

                if (shown == null)
                    shown = Claim(FindFreeSlot(true), frame);

                while (shown.isReading)
                {
                    Monitor.Wait(gate);
                }

                // A frame the worker hasn't started yet is read here, so the main thread never waits behind other readers' queues.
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

                if (isMissed)
                    missCountValue++;

                return shown.pixels;
            }
        }

        /// <summary>
        /// Returns the motion field from <paramref name="frame"/> to the frame after it, unpacked as <see cref="FrameVideoMotion.PackField"/> lays it out,
        /// when the stream has motion and the reader holds that frame, as right after <see cref="Take"/> returned it. Returns null otherwise,
        /// as for the last frame of a video without a loop pair. The returned buffer stays valid until the next <see cref="Take"/>.
        /// </summary>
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
        /// Returns <paramref name="frame"/>'s pixels when the reader has read it, as the frame after the shown one, or null.
        /// When the reader doesn't hold it yet, asks the worker to read it into a free buffer, so a later call gets it. Never waits.
        /// The returned buffer stays valid until the next <see cref="Take"/>.
        /// </summary>
        public byte[] PeekOrRequestFrame(int frame)
        {
            lock (gate)
            {
                if (headerValue == null || frame < 0 || frame >= headerValue.frameCount)
                    return null;

                Slot slot = FindHeld(frame);
                if (slot != null)
                    return slot.state == SlotState.Ready ? slot.pixels : null;

                Slot free = FindFreeSlot(false);
                if (free != null)
                {
                    Claim(free, frame);
                    FrameVideoWorker.Enqueue(this, Array.IndexOf(slots, free), free.generation);
                }

                return null;
            }
        }

        /// <summary>The frame a motion stream blends toward from <paramref name="frame"/>, or -1 when it has none, as without motion.</summary>
        static int FollowingFrame(FrameVideoStreamHeader header, int frame)
        {
            if (header == null || !header.hasMotion)
                return -1;

            return frame + 1 < header.frameCount ? frame + 1 : -1;
        }

        /// <summary>
        /// Closes the stream file and drops every buffered frame. Waits for a read the worker is in the middle of.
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
        /// Reads a requested frame into its slot, unless the slot moved on to another frame since. Runs on the worker thread.
        /// </summary>
        internal void ReadRequestedFrame(int slotIndex, int generation)
        {
            Slot slot = slots[slotIndex];
            int frame;

            lock (gate)
            {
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
            // A new import of the video writes its new frames to a new stream file, so the path tells when the open file is out of date.
            string path = video.streamPath;

            bool isOpen = stream != null && path == openPath;
            if (isOpen)
                return true;

            // A failure stands until the path changes, as when an import bakes the video again, or until the file at the path is written again.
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
                    frameData = new byte[openedHeader.largestFrameSize + FrameVideoLz4Decoder.Slack];
                    packedData = openedHeader.compression == FrameVideoStreamFormat.CompressionNone ? frameData : new byte[openedHeader.packedBufferSize];
                    packedMotion = openedHeader.hasMotion ? new byte[openedHeader.motionFieldSize] : null;
                }

                lock (gate)
                {
                    for (int i = 0; i < slots.Length; i++)
                    {
                        // The spare buffer is for motion streams only.
                        bool isUsed = i < RingSize || openedHeader.hasMotion;
                        if (!isUsed)
                        {
                            slots[i].pixels = null;
                            slots[i].motion = null;
                            continue;
                        }

                        byte[] pixels = slots[i].pixels;
                        bool fits = pixels != null && pixels.Length == openedHeader.expandedFrameSize;

                        if (!fits)
                            slots[i].pixels = new byte[openedHeader.expandedFrameSize];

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

        /// <summary>The open stream, or null before a <see cref="Take"/> opens one, for tests.</summary>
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

        /// <summary>The frames the reader's buffers hold or are reading, for tests.</summary>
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

        /// <summary>True when <paramref name="frame"/> is read and ready to show, for tests.</summary>
        internal bool IsReady(int frame)
        {
            lock (gate)
            {
                Slot slot = FindHeld(frame);
                return slot != null && slot.state == SlotState.Ready;
            }
        }

        /// <summary>
        /// Reads one frame, unpacks it and rebuilds it into a slot's buffer, then marks the slot ready or failed and no longer reading.
        /// Mark the slot as reading first, so no other read and no reuse of the slot touches the buffer meanwhile.
        /// </summary>
        /// <param name="slot">The slot that receives the frame.</param>
        /// <param name="pixels">The slot's buffer.</param>
        /// <param name="frame">The frame to read.</param>
        /// <param name="generation">The slot's generation when the read started. A slot that moved on since keeps its new state.</param>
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
                        int size = FrameVideoFrameUnpacker.Unpack(headerValue, frame, packedData, packedSize, frameData);
                        FrameVideoBlockMap.Expand(frameData, size, headerValue.blockCount, headerValue.emptyBlock, pixels);

                        // The field from this frame to the next comes from the same stream, read with the frame, so the shader gets both at once.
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
                // Clearing the flag even when the read throws keeps Close from waiting on it forever.
                lock (gate)
                {
                    slot.isReading = false;

                    if (slot.generation == generation)
                        slot.state = SlotFinishedState(isRead);

                    Monitor.PulseAll(gate);
                }
            }
        }

        /// <summary>The motion pair that starts at <paramref name="frame"/>, or -1 when the stream has none there.</summary>
        static int MotionPairFrom(FrameVideoStreamHeader header, int frame)
        {
            if (!header.hasMotion)
                return -1;

            return frame < header.frameCount - 1 ? frame : -1;
        }

        // Call the methods below while holding the gate.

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
        /// Returns a free slot whose buffer no read is using, or null when there is none.
        /// </summary>
        /// <param name="waitForRead">True to wait for a read into a free slot's buffer to finish, rather than return null.</param>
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

                // A dropped slot can still be in the middle of a worker read into its buffer.
                // Waiting for that read is only worth it for the shown frame.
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
