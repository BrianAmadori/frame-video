using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Serialization;
#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.UI;
#endif

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shows a <see cref="FrameVideo"/> on its GameObject's <see cref="FrameVideoImage"/> or renderer. Any frame shows at once, in edit mode too.
    /// </summary>
    /// <remarks>
    /// A renderer gets the frames through a material property block. The next frames are read ahead, in the direction that the video plays.
    /// <see cref="Play"/>, <see cref="Pause"/>, <see cref="Stop"/>, and setting <see cref="playbackTime"/> or <see cref="frame"/> control playback.
    /// They work in play mode only, on an enabled surface.
    /// With <see cref="playOnEnable"/> on, the surface calls <see cref="Play"/> each time it is enabled in play mode.
    /// The surface shows <see cref="time"/> in edit mode, and in play mode until the first Play, Stop or seek after it is enabled.
    /// An Animator or the Animation window can key it.
    /// A Timeline track, an Animator that keys <see cref="time"/>, and <see cref="Show"/> change the frame, but not the <see cref="state"/>.
    /// While a <see cref="FrameVideoTrack"/> drives the surface, the surface doesn't play or show its own video,
    /// and the playback calls change the state and the clock, but not the frame.
    /// The events fire in play mode only. Each step (an update, a playback call, a Show call or a keyed time)
    /// updates the state and the frame, and then raises its events. <see cref="OnLooped"/> comes first,
    /// then <see cref="OnStateChanged"/> and the event for the new state, then <see cref="OnSeeked"/>, <see cref="OnError"/>,
    /// <see cref="OnFrameChanged"/> and <see cref="OnFrameReadLate"/>.
    /// When a handler changes playback, its events come after the ones already queued. Frame events wait until every other event is raised.
    /// Every state change is raised, in the order it happened.
    /// An <see cref="OnLooped"/> is dropped when playback has changed since.
    /// An <see cref="OnFrameChanged"/> is dropped when the surface has shown another frame, or nothing, since.
    /// When a handler throws, the exception is logged and the handlers after it still run.
    /// </remarks>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("Frame Video/Frame Video Surface")]
    public class FrameVideoSurface : MonoBehaviour
    {
        [Tooltip("The frame video this surface shows.")]
        public FrameVideo video;

        [Tooltip(CompressedInMemoryTooltip)]
        [FormerlySerializedAs("loadIntoMemory")]
        public bool compressedInMemory;

        [Tooltip("In play mode, call Play each time the object is enabled, so the video plays from its start. Turn it off to key Time instead, or to call Play from code.")]
        public bool playOnEnable = true;

        [Tooltip("How fast the surface plays: 1 is normal speed, 2 twice as fast. A negative speed when playing starts plays backward from the video's last frame, finishing or looping at frame 0 by the video's Wrap.")]
        public float speed = 1;

        [Tooltip("The playback time in seconds the surface shows in edit mode, and in play mode while Play On Enable is off and no code has called Play, Pause, Stop or a seek. Animatable.")]
        public float time;

        [Tooltip("On a renderer, the material's texture property that shows the frames. The surface sets it through a material property block, so no material asset changes. _BaseMap suits URP shaders, _MainTex built-in ones.")]
        public string textureProperty = "_BaseMap";

        [Tooltip("On a renderer with several materials, the index of the one that shows the frames. The others keep their own textures.")]
        [Min(0)]
        public int materialIndex;

        internal const string CompressedInMemoryTooltip = "Loads the video into memory before it plays, so its first loop doesn't hitch. Overrides the video's Load Type.";

        FrameVideoReader reader;

        /// <summary>Holds the textures that the surface shows, and uploads every frame to them.</summary>
        readonly FrameVideoFrameTextures frameTextures = new FrameVideoFrameTextures();

        /// <summary>The current frame's texture, or null before the first frame.</summary>
        Texture2D texture => frameTextures.current;

        /// <summary>The textures that the surface shows, for tests.</summary>
        internal FrameVideoFrameTextures textures => frameTextures;

        /// <summary>
        /// How far playback is toward the next frame, 0 to below 1. A frame lookup sets it, even when that frame doesn't show.
        /// </summary>
        double shownFraction;

        /// <summary>True while the renderer slot has motion properties, which a later video without motion must reset.</summary>
        bool hasSetMotion;

        FrameVideo shownVideo;
        string shownStreamPath;
        int shownFrame = -1;
        Rect shownContentUv;

        /// <summary>The position of the playback clock in the video, in seconds. See <see cref="playbackTime"/>.</summary>
        double clock;

        /// <summary>
        /// True when the clock started at a negative speed, so it shows frames like a reversed clip. Changing the speed later doesn't change it.
        /// </summary>
        bool playsBackward;

        /// <summary>
        /// True from the first Play, Stop or seek until the surface is disabled. The clock then picks the frame, not <see cref="time"/>.
        /// </summary>
        bool usesClock;

        FrameVideoPlaybackState playbackState;

        /// <summary>Goes up on each state change, seek and Stop, to tell which <see cref="OnLooped"/> events are outdated.</summary>
        int playbackVersion;

        /// <summary>
        /// True once <see cref="OnError"/> has reported <see cref="errorVideo"/>, until a frame shows again or the surface is disabled.
        /// </summary>
        bool isErrorReported;
        FrameVideo errorVideo;
        string errorStreamPath;

        /// <summary>The video that the clock started for.</summary>
        FrameVideo clockVideo;

        /// <summary>Lets EditMode tests act as play mode: the playback calls work and the events fire.</summary>
        internal bool playModeForTests;

        enum PendingEventKind { Looped, StateChange, Seeked, Frame, Error }

        /// <summary>An event that waits until its step has updated the state and the frame.</summary>
        struct PendingEvent
        {
            public PendingEventKind kind;
            public int version;
            public FrameVideoPlaybackState previous;
            public FrameVideoPlaybackState current;
            public int sequence;
            public int frame;
            public bool isReadLate;
            public string message;
        }

        /// <summary>Queued wrap, state, seek and error events, raised before any queued frame event.</summary>
        readonly List<PendingEvent> pendingEvents = new List<PendingEvent>();

        /// <summary>Queued frame events, raised once no other event waits.</summary>
        readonly List<PendingEvent> pendingFrames = new List<PendingEvent>();

        /// <summary>Goes up each time the shown frame changes, to tell which <see cref="OnFrameChanged"/> events are outdated.</summary>
        int shownFrameSequence;
        bool isRaisingEvents;

        /// <summary>True while a new frame waits for its step to queue its events.</summary>
        bool hasUnreportedFrame;
        int unreportedSequence;
        int unreportedFrame;
        bool isUnreportedFrameLate;
        string unreportedError;

        /// <summary>True once the clock has started, which waits for a baked video.</summary>
        bool hasPlayStart;

        static readonly List<Material> SharedMaterials = new List<Material>();

        // Time the read and upload of each new frame, in the editor and Development builds.
        static readonly ProfilerMarker TakeMarker = new ProfilerMarker(ProfilerCategory.Scripts, "FrameVideo.Take");
        static readonly ProfilerMarker UploadMarker = new ProfilerMarker(ProfilerCategory.Scripts, "FrameVideo.Upload");

        MaterialPropertyBlock propertyBlock;

        /// <summary>The renderer that the surface last set a frame on.</summary>
        Renderer shownRenderer;

        string propertyIdsName;
        int textureId;
        int scaleOffsetId;
        int shownMaterialIndex;
        string shownTextureName;
        int shownTextureId;
        int shownScaleOffsetId;

        /// <summary>
        /// True when the material slot already had a property block. The slot fields below keep its values, to put them back later.
        /// </summary>
        bool slotHadBlock;
        bool slotHadTexture;
        Texture slotTexture;
        bool slotHadScaleOffset;
        Vector4 slotScaleOffset;

        /// <summary>The value of <see cref="video"/> when the surface last showed its own frame.</summary>
        FrameVideo appliedVideo;

        /// <summary>The value of <see cref="time"/> when the surface last showed its own frame.</summary>
        float appliedTime;

        /// <summary>True from a <see cref="Show"/> call until the surface goes back to its own frame.</summary>
        bool isShowingExternalFrame;

        /// <summary>The graphs of the Timeline tracks that drive the surface, one entry per track. Two tracks can add the same graph.</summary>
        readonly List<PlayableGraph> drivingGraphs = new List<PlayableGraph>(1);

        /// <summary>True from the first driving track until <see cref="isDriven"/> finds none left.</summary>
        bool wasDriven;

        /// <summary>
        /// Returns true while a Timeline graph drives the surface. Once the last graph is gone, reading it also ends the track's frame.
        /// </summary>
        bool isDriven
        {
            get
            {
                for (int i = drivingGraphs.Count - 1; i >= 0; i--)
                {
                    if (!drivingGraphs[i].IsValid())
                        drivingGraphs.RemoveAt(i);
                }

                bool isDrivenNow = drivingGraphs.Count > 0;

                if (wasDriven && !isDrivenNow)
                {
                    wasDriven = false;
                    isShowingExternalFrame = false;
                }

                return isDrivenNow;
            }
        }

        bool isInPlayMode => Application.isPlaying || playModeForTests;

        /// <summary>True when the playback calls work: in play mode, on an active and enabled surface.</summary>
        bool canControlPlayback => isInPlayMode && isActiveAndEnabled;

        bool isExternalFrameStanding => isShowingExternalFrame && video == appliedVideo && time == appliedTime;

        /// <summary>The video that the surface shows, or null when it shows nothing.</summary>
        internal FrameVideo showingVideo => shownVideo;

        /// <summary>The index of the frame that the surface shows, or -1 when it shows nothing.</summary>
        internal int showingFrame => shownFrame;

        /// <summary>
        /// Returns how many frames showed late since the surface was enabled, because the main thread waited for their read.
        /// </summary>
        /// <remarks>
        /// The first frame of a video always counts, and so does a jump to a frame that wasn't read ahead.
        /// Playing steadily forward or backward shouldn't add to it.
        /// A frame that can't be read doesn't count, because <see cref="OnError"/> reports it.
        /// </remarks>
        public int framesReadLate => reader != null ? reader.missCount : 0;

        /// <summary>Returns whether the surface's own video is stopped, playing, paused or finished.</summary>
        public FrameVideoPlaybackState state => playbackState;

        /// <summary>True while <see cref="state"/> is <see cref="FrameVideoPlaybackState.Playing"/>.</summary>
        public bool isPlaying => playbackState == FrameVideoPlaybackState.Playing;

        /// <summary>The position of the playback clock in the surface's own video, in seconds. Setting it seeks.</summary>
        /// <remarks>
        /// It goes from 0 to <see cref="length"/>, and playing moves it by <see cref="speed"/> times the frame time.
        /// A seek shows the frame there, pauses a stopped or finished surface, and raises <see cref="OnSeeked"/>.
        /// A Hold video keeps the value between 0 and the length, and a Loop video wraps it.
        /// Setting it does nothing without a baked video, in edit mode, or on a disabled surface.
        /// On a stopped or disabled surface it reads the start, which is 0, or the length at a negative speed.
        /// </remarks>
        public double playbackTime
        {
            get => clock;
            set => Seek(value);
        }

        /// <summary>The index of the frame that the surface shows, or -1 when it shows nothing. Setting it seeks to that frame.</summary>
        /// <remarks>
        /// The frame can come from any source. A seek works like setting <see cref="playbackTime"/>. It goes to the frame's start time,
        /// or to its end time when the clock started at a negative speed. An index outside the video goes to the first or the last frame.
        /// </remarks>
        public int frame
        {
            get => shownFrame;
            set => SeekToFrame(value);
        }

        /// <summary>Returns the length of <see cref="video"/> in seconds, or 0 without a baked video.</summary>
        public double length => video != null && video.isBaked ? ClockLength() : 0;

        /// <summary>
        /// Raised each time <see cref="state"/> changes, with the previous state and the new one, before the event for the new state.
        /// </summary>
        public event Action<FrameVideoSurface, FrameVideoPlaybackState, FrameVideoPlaybackState> OnStateChanged;

        /// <summary>Raised when the surface starts playing from Stopped or Finished, always from the start.</summary>
        public event Action<FrameVideoSurface> OnStarted;

        /// <summary>Raised when the surface pauses, by <see cref="Pause"/> or by a seek while stopped or finished.</summary>
        public event Action<FrameVideoSurface> OnPaused;

        /// <summary>Raised when the surface plays again from Paused.</summary>
        public event Action<FrameVideoSurface> OnResumed;

        /// <summary>Raised when the surface stops, by <see cref="Stop"/> or by being disabled.</summary>
        public event Action<FrameVideoSurface> OnStopped;

        /// <summary>Raised once when a Hold video plays to its end, which is frame 0 at a negative speed.</summary>
        public event Action<FrameVideoSurface> OnFinished;

        /// <summary>Raised once for each wrap of a playing Loop video, even several times in one update.</summary>
        public event Action<FrameVideoSurface> OnLooped;

        /// <summary>Raised each time <see cref="playbackTime"/> or <see cref="frame"/> is set, unless setting it does nothing.</summary>
        public event Action<FrameVideoSurface> OnSeeked;

        /// <summary>Raised with the index of each different frame that shows, from any source.</summary>
        /// <remarks>
        /// The source can be playback, a track, an Animator or <see cref="Show"/>. Showing nothing doesn't raise it.
        /// It doesn't fire for the frames that playback skips between two updates,
        /// or when the surface has shown another frame, or nothing, before the event was raised.
        /// </remarks>
        public event Action<FrameVideoSurface, int> OnFrameChanged;

        /// <summary>Raised with the index of a frame that showed late, because the main thread waited for its read.</summary>
        /// <remarks>
        /// <see cref="framesReadLate"/> counts these frames.
        /// It fires for every late frame, even when that frame's <see cref="OnFrameChanged"/> is dropped.
        /// A frame that can't be read raises <see cref="OnError"/> instead.
        /// </remarks>
        public event Action<FrameVideoSurface, int> OnFrameReadLate;

        /// <summary>Raised with a message when the video's stream file is missing or can't be read, once per failure.</summary>
        /// <remarks>
        /// It can fire again for the same video after a frame shows, the video or its bake changes, or the surface is enabled again.
        /// </remarks>
        public event Action<FrameVideoSurface, string> OnError;

        /// <summary>Plays the surface's own video, from the start when stopped or finished, or from where it paused.</summary>
        /// <remarks>
        /// The start is frame 0, or the last frame when <see cref="speed"/> is negative. When the video already plays, the state doesn't change.
        /// Every call takes the frame back from a <see cref="Show"/> call.
        /// Without a baked video, the state still changes and its events fire, but the surface shows nothing until it has one.
        /// Then it plays from the start.
        /// While a track drives the surface, the state and the clock change but the frame doesn't.
        /// It does nothing in edit mode or on a disabled surface.
        /// </remarks>
        public void Play()
        {
            if (!canControlPlayback)
                return;

            FrameVideoPlaybackState previous = playbackState;
            if (previous == FrameVideoPlaybackState.Playing)
            {
                TakeFrame();
                ShowClockFrame();
                FlushEvents();
                return;
            }

            if (previous != FrameVideoPlaybackState.Paused)
                RestartClock();

            TakeFrame();
            int version = SetState(FrameVideoPlaybackState.Playing);
            ShowClockFrame();
            EnqueueStateChange(previous, FrameVideoPlaybackState.Playing, version);
            FlushEvents();
        }

        /// <summary>Pauses a playing surface, and keeps its frame on screen.</summary>
        /// <remarks>It does nothing when the surface isn't playing, in edit mode, or when disabled.</remarks>
        public void Pause()
        {
            if (!canControlPlayback || playbackState != FrameVideoPlaybackState.Playing)
                return;

            int version = SetState(FrameVideoPlaybackState.Paused);
            EnqueueStateChange(FrameVideoPlaybackState.Playing, FrameVideoPlaybackState.Paused, version);
            FlushEvents();
        }

        /// <summary>Stops playback and shows the start: frame 0, or the last frame when <see cref="speed"/> is negative.</summary>
        /// <remarks>
        /// It also takes the frame back from a <see cref="Show"/> call. While a track drives the surface, the track keeps its frame.
        /// It does nothing in edit mode or on a disabled surface.
        /// </remarks>
        public void Stop()
        {
            if (!canControlPlayback)
                return;

            FrameVideoPlaybackState previous = playbackState;
            RestartClock();
            TakeFrame();
            int version = SetState(FrameVideoPlaybackState.Stopped);
            ShowClockFrame();

            if (previous != FrameVideoPlaybackState.Stopped)
                EnqueueStateChange(previous, FrameVideoPlaybackState.Stopped, version);

            FlushEvents();
        }

        /// <summary>Shows the frame of <paramref name="video"/> at <paramref name="time"/> seconds at once, in edit mode too.</summary>
        /// <remarks>
        /// The frame stays until the next Show, <see cref="Play"/>, <see cref="Stop"/> or seek,
        /// or until the surface's own <see cref="video"/> or <see cref="time"/> change. Until then, the surface's own video doesn't play.
        /// A null or unbaked video shows nothing. A disabled surface ignores the call.
        /// It doesn't write any serialized field, so a Timeline preview has nothing to restore.
        /// </remarks>
        public void Show(FrameVideo video, float time)
        {
            isShowingExternalFrame = true;
            ShowFrame(video, FrameOf(video, time));
            FlushEvents();
        }

        /// <summary>Marks the surface as driven by one more Timeline track in <paramref name="graph"/>, and clears its own frame.</summary>
        /// <remarks>
        /// Only the track picks the frame until <see cref="RemoveDriver"/> or until the graph is destroyed, also between its clips.
        /// Clearing the frame never flashes in play mode, because the director evaluates before rendering.
        /// </remarks>
        internal void AddDriver(PlayableGraph graph)
        {
            drivingGraphs.Add(graph);
            wasDriven = true;

            // Clear the surface's own frame, or it would stay frozen before the first clip.
            if (!isShowingExternalFrame)
                ShowNothing();
        }

        /// <summary>Removes one Timeline track in <paramref name="graph"/> from the ones that drive the surface.</summary>
        /// <remarks>
        /// Another track in the same graph keeps it driven. Without any left, the surface goes back to its own video on its next update.
        /// </remarks>
        internal void RemoveDriver(PlayableGraph graph)
        {
            drivingGraphs.Remove(graph);
        }

        void OnEnable()
        {
#if UNITY_EDITOR
            EditorApplication.update -= PollBlendFrameInEditor;
            EditorApplication.update += PollBlendFrameInEditor;
#endif
            playbackState = FrameVideoPlaybackState.Stopped;
            usesClock = false;
            RestartClock();
            isShowingExternalFrame = false;
            PrepareCompressedInMemory();

            if (isInPlayMode && playOnEnable)
            {
                Play();
                return;
            }

            ShowFields(time);
            FlushEvents();
        }

        void OnDisable()
        {
#if UNITY_EDITOR
            EditorApplication.update -= PollBlendFrameInEditor;
#endif
            // Disabling stops playback and resets the clock, like Stop.
            FrameVideoPlaybackState previous = playbackState;
            int version = SetState(FrameVideoPlaybackState.Stopped);
            usesClock = false;
            RestartClock();
            Release();

            if (previous != FrameVideoPlaybackState.Stopped)
                EnqueueStateChange(previous, FrameVideoPlaybackState.Stopped, version);

            FlushEvents();
        }

        void OnDestroy()
        {
            Release();
        }

        void Update()
        {
            bool isPlayingThisFrame = Application.isPlaying && playbackState == FrameVideoPlaybackState.Playing && !isDriven && !isExternalFrameStanding;
            if (!isPlayingThisFrame)
                return;

            PlayFor(Time.deltaTime);
        }

        /// <summary>
        /// Moves the clock by <paramref name="deltaTime"/> seconds times <see cref="speed"/>, shows its frame, then raises the events.
        /// </summary>
        /// <remarks>
        /// It does nothing unless the surface is playing. The first call after <see cref="video"/> changes,
        /// or after a start that waited for a baked video, shows the start without moving the clock.
        /// </remarks>
        internal void PlayFor(float deltaTime)
        {
            if (playbackState != FrameVideoPlaybackState.Playing)
                return;

            SyncClockToVideo();
            bool startsNow = StartClock();
            if (startsNow || !hasPlayStart)
            {
                ShowClockFrame();
                FlushEvents();
                return;
            }

            clock = FrameVideoPlaybackClock.Advance(clock, deltaTime * (double)speed, ClockLength(), video.wrap, out int loops, out bool isFinished);
            int version = isFinished ? SetState(FrameVideoPlaybackState.Finished) : playbackVersion;
            ShowClockFrame();

            for (int i = 0; i < loops; i++)
            {
                Enqueue(new PendingEvent { kind = PendingEventKind.Looped, version = version });
            }

            if (isFinished)
                EnqueueStateChange(FrameVideoPlaybackState.Playing, FrameVideoPlaybackState.Finished, version);

            FlushEvents();
        }

        /// <summary>Puts the clock back at the start, or at 0 until there is a baked video.</summary>
        void RestartClock()
        {
            hasPlayStart = false;
            clock = 0;
            StartClock();
        }

        /// <summary>
        /// Starts the clock once there is a baked video, in the direction of <see cref="speed"/>. Returns true when it started now.
        /// </summary>
        bool StartClock()
        {
            bool canStart = !hasPlayStart && video != null && video.isBaked;
            if (!canStart)
                return false;

            playsBackward = speed < 0;
            clock = FrameVideoPlaybackClock.StartOf(ClockLength(), playsBackward);
            clockVideo = video;
            hasPlayStart = true;
            return true;
        }

        /// <summary>Makes the clock start again when <see cref="video"/> isn't the one it started for.</summary>
        void SyncClockToVideo()
        {
            if (hasPlayStart && clockVideo != video)
                hasPlayStart = false;
        }

        /// <summary>Returns the video's length in seconds, as a double. Call it only with a baked video.</summary>
        double ClockLength()
        {
            if (video.hasMotionTiming)
                return FrameVideoTiming.MotionLength(video.framesPerSecond, video.motionInterval, video.motionSourceFrames);

            return video.frameCount / (double)video.framesPerSecond;
        }

        /// <summary>Returns the clock's frame, or -1 without a baked video. Also sets <see cref="shownFraction"/>.</summary>
        int ClockFrame()
        {
            if (video == null || !video.isBaked)
                return -1;

            SyncClockToVideo();
            StartClock();
            shownFraction = 0;

            // Playing backward can't blend, because the motion fields only run forward.
            if (video.hasMotionTiming)
            {
                int motionFrame = MotionFrameAt(video, clock, playsBackward, out double fraction);
                shownFraction = fraction;
                return motionFrame;
            }

            return FrameVideoPlaybackClock.FrameAt(clock, video.framesPerSecond, video.frameCount, video.wrap, playsBackward);
        }

        void Seek(double position)
        {
            if (!canControlPlayback || video == null || !video.isBaked)
                return;

            SyncClockToVideo();
            StartClock();
            SeekTo(position);
        }

        void SeekToFrame(int target)
        {
            if (!canControlPlayback || video == null || !video.isBaked)
                return;

            SyncClockToVideo();
            StartClock();
            int clamped = Mathf.Clamp(target, 0, video.frameCount - 1);
            if (video.hasMotionTiming)
            {
                SeekTo(FrameVideoTiming.MotionFrameStart(clamped, video.framesPerSecond, video.motionInterval, video.frameCount, video.motionSourceFrames, playsBackward));
                return;
            }

            SeekTo(FrameVideoPlaybackClock.FrameStart(clamped, video.framesPerSecond, playsBackward));
        }

        /// <summary>
        /// Moves the clock to <paramref name="position"/>, shows its frame and raises the events. A stopped or finished surface becomes paused.
        /// </summary>
        void SeekTo(double position)
        {
            clock = FrameVideoPlaybackClock.Normalize(position, ClockLength(), video.wrap, playsBackward);
            TakeFrame();

            FrameVideoPlaybackState previous = playbackState;
            bool leavesEnd = previous == FrameVideoPlaybackState.Stopped || previous == FrameVideoPlaybackState.Finished;
            int version = SetState(leavesEnd ? FrameVideoPlaybackState.Paused : previous);
            ShowClockFrame();

            if (leavesEnd)
                EnqueueStateChange(previous, FrameVideoPlaybackState.Paused, version);

            Enqueue(new PendingEvent { kind = PendingEventKind.Seeked, version = version });
            FlushEvents();
        }

        /// <summary>Makes the clock pick the frame, and ends the frame of a <see cref="Show"/> call.</summary>
        void TakeFrame()
        {
            usesClock = true;
            isShowingExternalFrame = false;
        }

        /// <summary>Sets the state and returns the new <see cref="playbackVersion"/>, for the events of this change.</summary>
        int SetState(FrameVideoPlaybackState newState)
        {
            playbackState = newState;
            playbackVersion++;
            return playbackVersion;
        }

        void EnqueueStateChange(FrameVideoPlaybackState previous, FrameVideoPlaybackState current, int version)
        {
            Enqueue(new PendingEvent { kind = PendingEventKind.StateChange, previous = previous, current = current, version = version });
        }

        void Enqueue(PendingEvent pending)
        {
            if (!isInPlayMode)
                return;

            // Keep frame events apart, so every state change is reported first.
            if (pending.kind == PendingEventKind.Frame)
                pendingFrames.Add(pending);
            else
                pendingEvents.Add(pending);
        }

        /// <summary>Queues the events of the last show, then raises everything queued. Inside a handler, it only queues.</summary>
        void FlushEvents()
        {
            if (unreportedError != null)
            {
                Enqueue(new PendingEvent { kind = PendingEventKind.Error, message = unreportedError });
                unreportedError = null;
            }

            if (hasUnreportedFrame)
            {
                Enqueue(new PendingEvent { kind = PendingEventKind.Frame, sequence = unreportedSequence, frame = unreportedFrame, isReadLate = isUnreportedFrameLate });
                hasUnreportedFrame = false;
            }

            if (isRaisingEvents)
                return;

            isRaisingEvents = true;

            try
            {
                int nextEvent = 0;
                int nextFrame = 0;

                while (true)
                {
                    // Read the counts on each pass, because handlers can queue more events.
                    if (nextEvent < pendingEvents.Count)
                        RaisePending(pendingEvents[nextEvent++]);
                    else if (nextFrame < pendingFrames.Count)
                        RaisePending(pendingFrames[nextFrame++]);
                    else
                        break;
                }
            }
            finally
            {
                pendingEvents.Clear();
                pendingFrames.Clear();
                isRaisingEvents = false;
            }
        }

        void RaisePending(PendingEvent pending)
        {
            switch (pending.kind)
            {
                case PendingEventKind.Looped:
                    // Drop it when playback has changed since the wrap.
                    if (pending.version == playbackVersion)
                        Raise(OnLooped);
                    break;

                case PendingEventKind.StateChange:
                    // Never drop it, so each previous state is the last one reported.
                    Raise(OnStateChanged, pending.previous, pending.current);
                    RaiseStateEvent(pending.previous, pending.current);
                    break;

                case PendingEventKind.Seeked:
                    Raise(OnSeeked);
                    break;

                case PendingEventKind.Frame:
                    // Drop it when the surface has shown another frame, or nothing, since.
                    if (pending.sequence == shownFrameSequence)
                        Raise(OnFrameChanged, pending.frame);

                    // Always raise it, because the main thread did wait.
                    if (pending.isReadLate)
                        Raise(OnFrameReadLate, pending.frame);
                    break;

                case PendingEventKind.Error:
                    Raise(OnError, pending.message);
                    break;
            }
        }

        void RaiseStateEvent(FrameVideoPlaybackState previous, FrameVideoPlaybackState current)
        {
            switch (current)
            {
                case FrameVideoPlaybackState.Playing:
                    Raise(previous == FrameVideoPlaybackState.Paused ? OnResumed : OnStarted);
                    break;
                case FrameVideoPlaybackState.Paused:
                    Raise(OnPaused);
                    break;
                case FrameVideoPlaybackState.Stopped:
                    Raise(OnStopped);
                    break;
                case FrameVideoPlaybackState.Finished:
                    Raise(OnFinished);
                    break;
            }
        }

        // Call each handler on its own, so one that throws doesn't stop the rest.

        void Raise(Action<FrameVideoSurface> handlers)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<FrameVideoSurface>)handler)(this);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                }
            }
        }

        void Raise<T>(Action<FrameVideoSurface, T> handlers, T value)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<FrameVideoSurface, T>)handler)(this, value);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                }
            }
        }

        void Raise(Action<FrameVideoSurface, FrameVideoPlaybackState, FrameVideoPlaybackState> handlers, FrameVideoPlaybackState previous, FrameVideoPlaybackState current)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<FrameVideoSurface, FrameVideoPlaybackState, FrameVideoPlaybackState>)handler)(this, previous, current);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                }
            }
        }

        void LateUpdate()
        {
            PollBlendFrame();

            // Show a time set by code, after any Animator has written its keys.
            if (!usesClock)
                ShowFields(time);
            else if (playbackState != FrameVideoPlaybackState.Playing)
                ShowClockFrame(); // Set the frame again, because the renderer target may have changed.
            else if (isDriven || isExternalFrameStanding)
                ShowHeldFrameOnNewTarget();

            FlushEvents();
        }

        void OnDidApplyAnimationProperties()
        {
            // Unity sends this after an Animator or the Animation window writes the animated fields.
            ShowCurrent();
            FlushEvents();
        }

#if UNITY_EDITOR
        void OnValidate()
        {
            // Show it later. OnValidate also runs during imports, where reading files and creating textures is unsafe.
            EditorApplication.delayCall -= ShowAfterValidate;
            EditorApplication.delayCall += ShowAfterValidate;
        }

        void ShowAfterValidate()
        {
            if (this == null)
                return;

            ShowCurrent();
            FlushEvents();
        }

        void Reset()
        {
            bool needsImage = GetComponentInParent<Canvas>() != null && !TryGetComponent(out Graphic _) && !TryGetComponent(out Renderer _);
            if (needsImage)
                Undo.AddComponent<FrameVideoImage>(gameObject);

            // Built-in shaders call their main texture _MainTex, not _BaseMap.
            bool isBuiltInShader = TryGetComponent(out Renderer target) && target.sharedMaterial != null
                && !target.sharedMaterial.HasProperty(textureProperty) && target.sharedMaterial.HasProperty("_MainTex");
            if (isBuiltInShader)
                textureProperty = "_MainTex";
        }
#endif

        /// <summary>Shows the surface's own frame, from the clock or from <see cref="time"/>.</summary>
        void ShowCurrent()
        {
            if (usesClock)
                ShowClockFrame();
            else
                ShowFields(time);
        }

        /// <summary>Shows the serialized <see cref="video"/> at <paramref name="shownTime"/>. See <see cref="ShowOwnFrame"/>.</summary>
        void ShowFields(float shownTime)
        {
            ShowOwnFrame(FrameOf(video, shownTime));
        }

        void ShowClockFrame()
        {
            ShowOwnFrame(ClockFrame());
        }

        /// <summary>Shows <paramref name="ownFrame"/> of <see cref="video"/>, unless a track or a <see cref="Show"/> call picks the frame.</summary>
        void ShowOwnFrame(int ownFrame)
        {
            if (isDriven || isExternalFrameStanding)
            {
                ShowHeldFrameOnNewTarget();
                return;
            }

            isShowingExternalFrame = false;
            appliedVideo = video;
            appliedTime = time;
            ShowFrame(video, ownFrame);
        }

        /// <summary>
        /// Returns the frame of <paramref name="frameVideo"/> at <paramref name="shownTime"/>, or -1 when it isn't baked.
        /// Also sets <see cref="shownFraction"/>.
        /// </summary>
        int FrameOf(FrameVideo frameVideo, float shownTime)
        {
            shownFraction = 0;
            if (frameVideo == null || !frameVideo.isBaked)
                return -1;

            if (!frameVideo.hasMotionTiming)
                return frameVideo.FrameAt(shownTime);

            int frame = MotionFrameAt(frameVideo, shownTime, false, out double fraction);
            shownFraction = fraction;
            return frame;
        }

        static int MotionFrameAt(FrameVideo frameVideo, double shownTime, bool isBackward, out double fraction)
        {
            return FrameVideoTiming.MotionPositionAt(shownTime, frameVideo.framesPerSecond, frameVideo.frameCount, frameVideo.motionInterval,
                frameVideo.motionSourceFrames, frameVideo.wrap, isBackward, out fraction);
        }

        /// <summary>
        /// Moves the frame of a track or a <see cref="Show"/> call to a new renderer, <see cref="textureProperty"/> or <see cref="materialIndex"/>.
        /// </summary>
        void ShowHeldFrameOnNewTarget()
        {
            bool hasFrame = shownVideo != null && texture != null;
            if (!hasFrame || !CanShow() || !TryGetComponent(out Renderer targetRenderer))
                return;

            bool isTargetChanged = targetRenderer != shownRenderer || materialIndex != shownMaterialIndex || textureProperty != shownTextureName;
            if (isTargetChanged)
                ShowOnRenderer(targetRenderer);
        }

        /// <summary>
        /// Shows <paramref name="frame"/> of <paramref name="frameVideo"/>, or nothing for -1 or an unbaked video.
        /// <see cref="FlushEvents"/> raises its events.
        /// </summary>
        void ShowFrame(FrameVideo frameVideo, int frame)
        {
            if (!CanShow())
                return;

            bool isPlayable = frameVideo != null && frameVideo.isBaked && frame >= 0;
            if (!isPlayable)
            {
                ShowNothing();
                return;
            }

            // Compare the path too, because a new bake writes a new stream file.
            string streamPath = frameVideo.streamPath;
            bool isShown = frameVideo == shownVideo && frame == shownFrame && streamPath == shownStreamPath;
            bool isReadLate = false;

            if (!isShown)
            {
                // Upload only the stored blocks when the GPU can place them.
                FrameVideoFrameLayout layout = LayoutFor(frameVideo);
                bool placesOnGpu = layout == FrameVideoFrameLayout.StoredRuns;
                EnsureReader(layout);

                reader.compressedInMemory = compressedInMemory;
                int missesBefore = reader.missCount;
                byte[] pixels = null;
                FrameVideoStoredFrame stored = default;
                bool isRead;
                using (TakeMarker.Auto())
                    isRead = placesOnGpu ? reader.TakeStored(frameVideo, frame, out stored) : (pixels = reader.Take(frameVideo, frame)) != null;

                if (!isRead)
                {
                    ShowNothing();
                    ReportError(frameVideo, frame);
                    return;
                }

                isReadLate = reader.missCount > missesBefore;
                isErrorReported = false;

                FrameVideoStreamHeader header = reader.header;
                using (UploadMarker.Auto())
                {
                    frameTextures.Prepare(header, streamPath, frameVideo.name, placesOnGpu);

                    if (placesOnGpu)
                        frameTextures.ShowStoredFrame(frame, stored);
                    else
                        frameTextures.ShowFrame(frame, pixels);
                }

                shownVideo = frameVideo;
                shownFrame = frame;
                shownStreamPath = streamPath;
                shownContentUv = new Rect(0, 0, FrameVideoPadding.ContentUvSize(header.contentWidth, header.width), FrameVideoPadding.ContentUvSize(header.contentHeight, header.height));
            }

            // Try on every call, because the reader may not have the next frame yet.
            if (reader != null)
                frameTextures.UpdateNext(reader);

            // Push on every call, or a new filter mode, image or fraction wouldn't show.
            PushShownFrame(frameVideo);

            if (isShown)
                return;

            // Leave the events for FlushEvents, because they come after the state events.
            shownFrameSequence++;
            hasUnreportedFrame = true;
            unreportedSequence = shownFrameSequence;
            unreportedFrame = frame;
            isUnreportedFrameLate = isReadLate;
        }

        /// <summary>Sets the shown frame on the image and the renderer, with its motion values when it has them.</summary>
        void PushShownFrame(FrameVideo frameVideo)
        {
            frameTextures.SetFilterMode(frameVideo.filterMode);

            if (TryGetComponent(out FrameVideoImage image))
            {
                image.SetTexture(texture, shownContentUv);
                if (frameTextures.hasMotionStream)
                    image.SetMotion(frameTextures.next, frameTextures.motion, frameTextures.Params(shownFraction), frameTextures.scale);
                else
                    image.ClearMotion();
            }

            if (TryGetComponent(out Renderer targetRenderer))
                ShowOnRenderer(targetRenderer);
        }

        /// <summary>
        /// Uploads the next stored frame once the reader has it, so the shown frame blends toward it. Returns true when the blend started.
        /// </summary>
        /// <remarks>
        /// Call it on every update, because a paused director or a scrubbed Timeline shows a frame only once.
        /// In edit mode, it also asks the editor to draw.
        /// </remarks>
        internal bool PollBlendFrame()
        {
            bool isWaiting = reader != null && shownVideo != null && frameTextures.IsWaitingForNext(shownFraction);
            if (!isWaiting)
                return false;

            frameTextures.UpdateNext(reader);
            if (!frameTextures.canBlend)
                return false;

            PushShownFrame(shownVideo);
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            }
#endif
            return true;
        }

#if UNITY_EDITOR
        /// <summary>Polls in edit mode, where LateUpdate runs only when something else changes.</summary>
        void PollBlendFrameInEditor()
        {
            if (this == null || Application.isPlaying)
                return;

            PollBlendFrame();
        }
#endif

        /// <summary>
        /// Records an <see cref="OnError"/> for <see cref="FlushEvents"/> to raise, once per video and stream file until a frame shows again.
        /// </summary>
        void ReportError(FrameVideo frameVideo, int frame)
        {
            string streamPath = frameVideo.streamPath;
            bool isReported = isErrorReported && errorVideo == frameVideo && errorStreamPath == streamPath;
            if (isReported || !isInPlayMode)
                return;

            isErrorReported = true;
            errorVideo = frameVideo;
            errorStreamPath = streamPath;
            unreportedError = reader.lastError ?? $"Frame video '{frameVideo.name}' can't read frame {frame}.";
        }

        /// <summary>
        /// Sets the frame on the <see cref="materialIndex"/> slot, through a material property block, and crops the bake's padding.
        /// </summary>
        void ShowOnRenderer(Renderer target)
        {
            // Without a property to show on, take the frame off the old one.
            if (string.IsNullOrEmpty(textureProperty))
            {
                RestoreRenderer();
                return;
            }

            Material material = SharedMaterialAt(target, materialIndex);
            bool hasSlot = materialIndex >= 0 && materialIndex < SharedMaterials.Count;
            if (!hasSlot)
            {
                RestoreRenderer();
                return;
            }

            if (propertyIdsName != textureProperty)
            {
                propertyIdsName = textureProperty;
                textureId = Shader.PropertyToID(textureProperty);
                scaleOffsetId = Shader.PropertyToID(textureProperty + "_ST");
            }

            if (propertyBlock == null)
                propertyBlock = new MaterialPropertyBlock();

            // Give the old target its own look back before the frame moves.
            bool isNewTarget = target != shownRenderer || materialIndex != shownMaterialIndex || textureId != shownTextureId;
            if (isNewTarget)
            {
                RestoreRenderer();
                CaptureSlot(target);
            }

            Vector4 materialScaleOffset = MaterialScaleOffset(material, scaleOffsetId);
            Vector4 scaleOffset = new Vector4(
                materialScaleOffset.x * shownContentUv.width,
                materialScaleOffset.y * shownContentUv.height,
                materialScaleOffset.z * shownContentUv.width,
                materialScaleOffset.w * shownContentUv.height);

            // Read the block first to keep the values that other scripts set.
            target.GetPropertyBlock(propertyBlock, materialIndex);
            propertyBlock.SetTexture(textureId, texture);
            propertyBlock.SetVector(scaleOffsetId, scaleOffset);

            // A motion shader reads these. Other shaders ignore them.
            if (frameTextures.hasMotionStream)
            {
                propertyBlock.SetTexture(FrameVideoFrameTextures.NextId, frameTextures.next);
                propertyBlock.SetTexture(FrameVideoFrameTextures.MotionId, frameTextures.motion);
                propertyBlock.SetVector(FrameVideoFrameTextures.ParamsId, frameTextures.Params(shownFraction));
                propertyBlock.SetVector(FrameVideoFrameTextures.ScaleId, frameTextures.scale);
                hasSetMotion = true;
            }
            else if (hasSetMotion)
            {
                propertyBlock.SetVector(FrameVideoFrameTextures.ParamsId, Vector4.zero);
                propertyBlock.SetTexture(FrameVideoFrameTextures.NextId, texture);
            }

            target.SetPropertyBlock(propertyBlock, materialIndex);

            shownRenderer = target;
            shownMaterialIndex = materialIndex;
            shownTextureName = textureProperty;
            shownTextureId = textureId;
            shownScaleOffsetId = scaleOffsetId;
        }

        /// <summary>Saves what the slot's property block held before the surface's first write.</summary>
        void CaptureSlot(Renderer target)
        {
            target.GetPropertyBlock(propertyBlock, materialIndex);
            slotHadBlock = !propertyBlock.isEmpty;
            slotHadTexture = slotHadBlock && propertyBlock.HasTexture(textureId);
            slotTexture = slotHadTexture ? propertyBlock.GetTexture(textureId) : null;
            slotHadScaleOffset = slotHadBlock && propertyBlock.HasVector(scaleOffsetId);
            slotScaleOffset = slotHadScaleOffset ? propertyBlock.GetVector(scaleOffsetId) : default;
        }

        /// <summary>Takes the frame off its material slot, and puts the earlier texture and scale and offset back.</summary>
        void RestoreRenderer()
        {
            Renderer target = shownRenderer;
            shownRenderer = null;

            if (target == null || propertyBlock == null)
                return;

            bool hadMotion = hasSetMotion;
            hasSetMotion = false;

            if (!slotHadBlock)
            {
                // Clear the whole block, so later edits to the material show.
                target.SetPropertyBlock(null, shownMaterialIndex);
                return;
            }

            Material material = SharedMaterialAt(target, shownMaterialIndex);

            Texture restoredTexture = slotHadTexture ? slotTexture : null;
            if (!slotHadTexture && material != null && material.HasProperty(shownTextureId))
                restoredTexture = material.GetTexture(shownTextureId);

            if (restoredTexture == null)
                restoredTexture = ShaderDefaultTexture(material, shownTextureName);

            Vector4 restoredScaleOffset = slotHadScaleOffset ? slotScaleOffset : MaterialScaleOffset(material, shownScaleOffsetId);

            target.GetPropertyBlock(propertyBlock, shownMaterialIndex);
            propertyBlock.SetTexture(shownTextureId, restoredTexture);
            propertyBlock.SetVector(shownScaleOffsetId, restoredScaleOffset);

            // Set the fraction to 0 instead, because a block can't drop one property.
            if (hadMotion)
            {
                propertyBlock.SetVector(FrameVideoFrameTextures.ParamsId, Vector4.zero);
                propertyBlock.SetTexture(FrameVideoFrameTextures.NextId, restoredTexture);
            }

            target.SetPropertyBlock(propertyBlock, shownMaterialIndex);
        }

        /// <summary>Returns the renderer's shared material at <paramref name="index"/>, or null. Also fills <see cref="SharedMaterials"/>.</summary>
        static Material SharedMaterialAt(Renderer target, int index)
        {
            target.GetSharedMaterials(SharedMaterials);

            if (index < 0 || index >= SharedMaterials.Count)
                return null;

            return SharedMaterials[index];
        }

        /// <summary>Returns the default texture that the shader declares for <paramref name="propertyName"/>, or white without one.</summary>
        static Texture ShaderDefaultTexture(Material material, string propertyName)
        {
            Shader shader = material != null ? material.shader : null;
            int propertyIndex = shader != null ? shader.FindPropertyIndex(propertyName) : -1;
            if (propertyIndex < 0)
                return Texture2D.whiteTexture;

            switch (shader.GetPropertyTextureDefaultName(propertyIndex))
            {
                case "black":
                    return Texture2D.blackTexture;
                case "gray":
                case "grey":
                    return Texture2D.grayTexture;
                case "linearGray":
                case "linearGrey":
                    return Texture2D.linearGrayTexture;
                case "bump":
                case "normal":
                    return Texture2D.normalTexture;
                case "red":
                    return Texture2D.redTexture;
                default:
                    return Texture2D.whiteTexture;
            }
        }

        static Vector4 MaterialScaleOffset(Material material, int scaleOffsetId)
        {
            if (material != null && material.HasProperty(scaleOffsetId))
                return material.GetVector(scaleOffsetId);

            return new Vector4(1, 1, 0, 0);
        }

        /// <summary>Returns true when the surface can read files and create textures: active, enabled and not part of an asset.</summary>
        bool CanShow()
        {
            // Skip an inactive surface, because without an OnDisable its textures would leak.
            if (!isActiveAndEnabled)
                return false;

#if UNITY_EDITOR
            if (EditorUtility.IsPersistent(this))
                return false;
#endif

            return true;
        }

        void ShowNothing()
        {
            if (TryGetComponent(out FrameVideoImage image))
                image.SetTexture(null, default);

            RestoreRenderer();

            shownVideo = null;
            shownStreamPath = null;
            shownFrame = -1;
            shownFrameSequence++;
        }

        /// <summary>Opens the stream file now when <see cref="compressedInMemory"/> is on, so it starts loading before the first play.</summary>
        void PrepareCompressedInMemory()
        {
            bool isWanted = compressedInMemory && video != null && video.isBaked && CanShow();
            if (!isWanted)
                return;

            // Use the first frame's layout, or that frame would replace this reader.
            EnsureReader(LayoutFor(video));
            reader.compressedInMemory = true;
            reader.Prepare(video);
        }

        /// <summary>Returns the layout for <paramref name="frameVideo"/>: stored blocks when the GPU can place them, otherwise full frames.</summary>
        static FrameVideoFrameLayout LayoutFor(FrameVideo frameVideo)
        {
            if (FrameVideoGpuScatter.IsSupported(frameVideo.textureFormat))
                return FrameVideoFrameLayout.StoredRuns;

            return FrameVideoFrameLayout.Expanded;
        }

        /// <summary>Makes sure that <see cref="reader"/> uses <paramref name="layout"/>, and replaces one that doesn't.</summary>
        void EnsureReader(FrameVideoFrameLayout layout)
        {
            if (reader != null && reader.layout != layout)
            {
                reader.Dispose();
                reader = null;
            }

            if (reader == null)
                reader = new FrameVideoReader(layout);
        }

        void Release()
        {
            ShowNothing();
            DestroyTexture();

            // Let OnError fire again after the surface is enabled again.
            isErrorReported = false;
            errorVideo = null;
            errorStreamPath = null;

            if (reader != null)
            {
                reader.Dispose();
                reader = null;
            }
        }

        void DestroyTexture()
        {
            frameTextures.Release();
        }
    }
}
