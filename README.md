# Frame Video

[![Core tests](https://github.com/BrianAmadori/frame-video/actions/workflows/core-tests.yml/badge.svg)](https://github.com/BrianAmadori/frame-video/actions/workflows/core-tests.yml)

A Unity package that plays videos baked into GPU-compressed frames. Any frame shows at once, with no prepare step, so a video scrubs exactly in Timeline and in the Animation window and starts on its first frame in a build.

> **Status: early development.** It plays videos in one game so far. Expect breaking changes until 1.0.

## Why

Unity's `VideoPlayer` decodes H.264 asynchronously. It has to prepare before it shows anything, and seeking waits for the decoder. That makes video awkward for game effects and cutscenes, where a frame must show exactly when asked. Flipbook sprite sequences avoid the wait but keep every frame in memory.

Frame Video sits between the two:

- **Frames stay on disk.** Memory per playing video is one texture plus a few read buffers, whatever the video's length.
- **Any frame shows at once.** Showing a frame is one small read and one texture upload, done synchronously.
- **No video decoder.** Frames are stored in the format the GPU reads (BC1, or BC7 with alpha), and the GPU decodes them in hardware. A lossless pass shrinks each frame on disk, and unpacking a frame takes a fraction of a millisecond. The pass is Boludin, the package's own compressor, or LZ4.

## How it works

1. Drop a video file or a folder of PNG frames into the project.
2. Set the video's importer to *Frame Video*: pick it in the importer dropdown at the top of the video's inspector, right-click the video and pick *Create > Frame Video*, or drop the video on a frame video field. The video's import then bakes it: ffmpeg decodes the video, and the frames are compressed. The video file's main object becomes a frame video instead of a VideoClip. A folder of images is first encoded into one video beside it (see below).
3. Add a *Frame Video Surface* to a UI object or a renderer and assign the video. It plays on its own, or from a keyed `time` in an Animator clip, or from a *Frame Video* track in Timeline.

In a UI canvas, the surface draws through a *Frame Video Image*. Adding a surface to a UI object with no graphic adds the image too, and *GameObject > UI > Frame Video* makes an object with both. An object that already draws with another graphic, such as an `Image`, shows nothing, and the surface's inspector offers to replace that graphic.

The bake settings (*Max Size*, *Frame Rate*, *Format*, *Black Threshold*, and *Lossless Pass* and *Compression Strength* under *Advanced*) and the playback settings (*Filter Mode*, *Wrap*) live in the video's `.meta` file, like any importer's settings. Edit them in the video's inspector, then click *Apply*, which imports the video again and bakes it, or *Revert*. Changing the video file bakes it again too. Clearing the importer override gives the file back to Unity's video importer as a VideoClip.

The bake shows a progress bar. Canceling it leaves the frame video unbaked, and later imports skip their bake for the rest of the editor session. A frame video imported while ffmpeg is missing stays unbaked too. Each unbaked frame video says why in its inspector, beside its *Bake* button. Once per editor session, and again once ffmpeg is installed or its path changes, the editor lists the frame videos that aren't baked and offers to bake them.

## Image folders

The bake reads only video files, because a video takes far less space in version control than its frames as PNGs: one 231-frame effect at 1136x768 is 16.5 MB of PNGs and 2.2 MB as an H.264 video. *Create > Frame Video* on a folder of PNG or JPG images opens *Encode Images to Video*, which asks for the frame rate and the quality (an H.264 CRF, 12 by default, set in *Preferences > Frame Video*). It encodes the images, in natural order (`f2` before `f10`), into `<Folder>.mp4` beside the folder, or `<Folder>.webm` with VP9 when the images have alpha. An odd width or height grows by one row or column that repeats the edge next to it. The video imports as a frame video from its first import, and its importer settings record the image folder, the quality and the images' frame rate.

The *Encode Review* window opens next. It plays the images on the left and the baked frame video, as the game shows it, on the right, with one scrub bar, Play button and frame steps for both. *A/B* shows one side at a time, larger, to flick between them on one frame. Its buttons:

- *Keep PNGs* closes the window.
- *Move PNGs to Trash* moves the folder to the trash, after a confirmation that shows its file count and size. When the folder also holds other files or folders, only the images go, and the folder stays with the rest.
- *Encode Again at Higher Quality* encodes one CRF step better, at the images' frame rate, bakes again, and shows the new frames. The bake keeps its own *Frame Rate*. The new encode replaces the video file and keeps its GUID, so every reference to its frame video stays. When the images gained or lost alpha since the last encode, the video file is renamed to the other container's extension first.

Closing the window keeps the images. While the folder exists, the frame video's inspector reopens the window with *Review Against Source Images*.

## Where the frames live

The frame video, with its bake result, and the stream file that holds its frames are the results of the video file's import. Unity keeps them in `Library`, the way it keeps an imported texture, and each machine bakes its own when it imports the video: on a fresh clone, or after a pull that changes the video or its settings. Version control holds only the video file and its `.meta`. A copied video (Ctrl+D) keeps the importer and bakes on its own. Moving or renaming one keeps its frame video and every reference to it. Deleting one deletes its frame video.

## Playing backward

Every frame stands alone, so a frame video plays backward as cheaply as forward. A surface's *Speed* can be negative: playing then starts from the video's end and goes back to frame 0, where *Wrap* finishes or loops. The start on the last frame is set when playback starts, so a speed turned negative later plays back from where the video is: from frame 0, a Hold video finishes at once and holds frame 0. Reading ahead follows the direction frames are asked for, whoever asks: a Timeline clip, an Animator or code. The surface inspector's *Frames Read Late* counts the frames that showed late because they weren't read in time. A frame that can't be read at all doesn't count there: `OnError` reports it.

## Playback API

Code controls a surface's own video with `Play()`, `Pause()` and `Stop()`, and hears about it through C# events, modeled on Unity's `VideoPlayer` and the HTML media element.

- `state` is `Stopped`, `Playing`, `Paused` or `Finished`, and `isPlaying` is true while it is `Playing`.
- `Play()` starts from the start when stopped or finished: frame 0, or the last frame at a negative *Speed*. From paused, it continues where it is.
- `Pause()` keeps the frame on screen. `Stop()` goes back to the start frame and keeps it on screen.
- `playbackTime` is the playback clock in seconds, from 0 to `length`, and `frame` is the frame showing. Setting either one seeks. A stopped or finished surface becomes paused there, so `Play()` continues from the seek.
- *Play On Enable* calls `Play()` when the object is enabled in play mode. Disabling the object stops playback, and a stopped or disabled surface's `playbackTime` reads its start.
- The playback calls act in play mode only, on an enabled surface. In edit mode they do nothing, since edit mode shows *Time* as the Animation window keys it.

| Event | Fires when |
|---|---|
| `OnStateChanged(surface, previous, current)` | `state` changes, before the event for the new state |
| `OnStarted` | it plays from stopped or finished |
| `OnPaused`, `OnResumed` | it pauses, or plays again from paused |
| `OnStopped` | `Stop()`, or the object is disabled |
| `OnFinished` | a Hold video reaches its end (frame 0 at a negative speed), once |
| `OnLooped` | a Loop video wraps, once per wrap, also several in one frame |
| `OnSeeked` | `playbackTime` or `frame` is set |
| `OnFrameChanged(surface, frame)` | a different frame shows, from any source |
| `OnFrameReadLate(surface, frame)` | a frame showed late because the main thread waited for its read, also when a handler moved on before its `OnFrameChanged` (*Frames Read Late* counts these) |
| `OnError(surface, message)` | the stream file is missing or unreadable, once per failure |

The events fire in play mode only, so game code never runs while you scrub in edit mode or preview a timeline. Each step (an update, a playback call, a seek) raises its events after the surface's state and frame are updated, in this order: `OnLooped`, `OnStateChanged` and the new state's event, `OnSeeked`, then `OnFrameChanged` and `OnFrameReadLate`. A handler can call `Play()` or `Stop()`: its own events follow the ones already under way, and frame events wait until every state change is reported. Every state change is raised, in the order it happened, so each `previous` is the last `current` reported. Two kinds of event are dropped when a handler moves on: an `OnLooped` after playback changed, and an `OnFrameChanged` for a frame that another frame has replaced. Each handler runs on its own: one that throws is logged, and the handlers after it still run.

Disabling the object, unloading its scene and leaving play mode all stop playback, so they raise `OnStateChanged` and `OnStopped`. A handler on an object that may already be destroyed by then should check for that (`if (this == null) return;`) or unsubscribe in its own `OnDisable`.

A Timeline track, an Animator keying *Time*, and `Show()` drive the surface from outside and don't change `state`, though `OnFrameChanged`, `OnFrameReadLate` and `OnError` still fire for them. While a track drives the surface, `Play()` and the other calls change only the state, and the track keeps control of the frame. Once code calls the playback API, the playback clock picks the surface's own frame until the object is disabled, so an Animator's keyed *Time* no longer shows.

A one-shot UI effect that hides itself when it ends, placed on the surface's object, whose frame video has *Wrap* set to Hold, with *Play On Enable* on:

```csharp
using Brian.FrameVideo;
using UnityEngine;

public class OneShotEffect : MonoBehaviour
{
    [SerializeField] FrameVideoSurface surface;

    void OnEnable() => surface.OnFinished += Hide;
    void OnDisable() => surface.OnFinished -= Hide;

    void Hide(FrameVideoSurface finished) => gameObject.SetActive(false);

    // Enabling the object again plays the effect from the start, since enabling the surface calls Play.
    public void PlayAgain() => gameObject.SetActive(true);
}
```

## Timeline

A *Frame Video* track binds to a *Frame Video Surface*. Drop a frame video on the track, or on empty space in the Timeline window, and Timeline makes a clip as long as the video. The clip's speed multiplier and clip-in offset pick which frame shows at each time, and scrubbing shows the exact frame.

Timeline doesn't take a dropped video file that still imports as a VideoClip, or a dropped image folder. Right-click the track and pick *Add Frame Video From Video File...* or *Add Frame Video From Image Folder...* instead: the clip goes at the playhead, using the frame video that comes from that source. A video file is set to import as a frame video first, when it isn't yet. An image folder goes through *Encode Images to Video* first, when no frame video comes from it yet.

- A clip's *Reverse* toggle plays its video backward, since Timeline allows no negative speed.
- When clips overlap, the later one shows, with no crossfade.
- The frame a track shows depends only on the timeline time, so scrubbing back and forth gives the same frames. Before the track's first clip, the surface shows nothing. Between clips and after the last one, it shows the last frame of the latest clip that ended, as that clip showed it at its end, reversed or not. A clip whose extrapolation (Hold, Loop and so on) covers the time shows its own frame instead. A clip whose frame video isn't baked does nothing, as if it weren't there.
- While a timeline drives the surface, the surface doesn't play or show its own video, before the first clip included. When the director stops or the track is bound to another surface, the surface goes back to its own video.

## Renderers

On an object with a renderer, the surface sets the frame on the material's *Texture Property* (`_BaseMap` by default, for URP shaders) through a material property block, so the material asset never changes. On a renderer with several materials, *Material Index* picks the one that shows the frames, and the others keep their own textures. The slot's own property block replaces the renderer-wide one, and Unity doesn't merge the two, so values another script sets on the whole renderer's block (`SetPropertyBlock(block)` with no index), such as a tint, don't reach the video's slot while frames show. Set them on the slot instead (`SetPropertyBlock(block, materialIndex)`), reading its block first: the surface reads it before each frame, so they stay. Changing *Texture Property* or *Material Index* moves the frame at once, also while a Timeline track holds it. Adding a surface to a renderer whose shader has `_MainTex` and no `_BaseMap` picks `_MainTex`. The surface also scales the property's `_ST` vector to crop the bake's padding, on top of the material's own tiling. When the surface shows nothing, its override comes off and the material's own texture shows again. Keep the material's mapped UV range, from offset to offset plus tiling, within 0 to 1 on each axis (a flipped axis, with negative tiling, included): frames are clamped, so UVs past the frame show stretched edge pixels instead of repeating the video. Two limits of putting the material back: per-slot values that another script sets after the surface's first frame are cleared with the surface's override when it stops, and on a slot that already had its own property block, the surface's texture and scale and offset stay as an override (set to that block's earlier values) rather than coming off.

## Builds

A player build ships every frame video's stream file at `StreamingAssets/FrameVideos/<streamId>.fvstream`, where the surface reads it in a build. The stream ID is the video file's GUID. The build never bakes: the build step copies each import's stream file into `Library/FrameVideoBuild` and adds that folder to the build's StreamingAssets, so nothing is written into `Assets`. A build machine bakes its frame videos when it imports the project, so it needs ffmpeg then.

The build stops, with a list, when a frame video can't ship:

- it isn't baked;
- it has no stream ID;
- its import has no stream file, or the stream file can't be read or doesn't match the frame video's bake result.

Android and WebGL builds stop when the project has frame videos: their StreamingAssets isn't a folder the reader can open.

## How the bake runs

A background thread reads the frames ffmpeg decodes, pads each to whole 4x4 blocks, finds the blocks with content, and packs them, from many frames, into 2048x2048 chunks. The main thread compresses each chunk to BC1 or BC7 and cuts each frame's blocks back out. BC1 and BC7 compress every block on its own, so a block compresses the same in a chunk as in its frame, and a mostly empty effect compresses a small fraction of its pixels. The empty block is a constant: opaque black in BC1, transparent black in BC7. Unity's compressor compresses the chunks, and the console logs each bake's time per step. A second background thread writes each frame to the stream file, packed with LZ4 at its high-compression level. Frames pack on a third of the cores, and in a BC1 video with a *Compression Strength* above 0, each frame goes through the RDO pass on the same thread just before LZ4 (see below). The encoder is a port of liblz4 1.9.4's, which runs through Burst when it is installed and packs the same bytes as liblz4. Then, for a BC1 video, the bake packs the stream with Boludin too, and keeps the smaller (see below).

## How the format works

The GPU's compressed formats split a frame into 4x4-pixel blocks and store each block on its own, in a fixed number of bytes. The bake keeps only the blocks with content and a short map of which blocks it kept. Black or transparent blocks are dropped. At playback, the kept blocks go back into their slots and one prepared empty block fills the gaps, on the GPU where it can, and the GPU decodes the frame.

Effects that are mostly black or transparent shrink a lot. In one 231-frame spark effect at 1136x768, 94.8% of blocks are empty, and its kept blocks take 6.2 MB instead of about 100 MB. A video that fills the whole frame gains nothing from this and stays roughly the size of its compressed textures.

Then each frame is packed on its own with [LZ4](https://github.com/lz4/lz4), a lossless compressor, so a seek still reads one frame. The GPU gets the same blocks as before, byte for byte. A frame that wouldn't get smaller is stored as it is. Measured on three videos:

| Video | Before LZ4 | With LZ4 | Unpacking a frame, with Burst |
|---|---|---|---|
| Spark effect, 1136x768 BC1, 231 frames | 6.19 MB | 3.56 MB | 0.015 ms |
| Full-frame sunrise, 960x540 BC1, 192 frames | 49.77 MB | 29.05 MB | 0.183 ms |
| Filmed clip, 768x432 BC1, 721 frames | 119.62 MB | 90.96 MB | 0.100 ms |

Against Snappy, the compressor HAP uses, on the same frames: LZ4 packs 9.5 to 13 points smaller on all three videos. Unpacking is faster than native Snappy on the spark effect and the sunrise, and slower on the filmed clip, which Snappy barely packs (89% of its size), so Snappy mostly copies there. Times are from a desktop CPU on a worker thread, in one run. In an earlier run, native liblz4 unpacked 1.1 to 1.6 times faster than the package's decoder. They vary between runs by up to a third.

### Boludin

Boludin is the package's own lossless compressor for BC1 and BC7 frames. It splits each block into 4-byte words. A BC1 block is two words: an endpoint word with the block's two colors, and a selector word with its 16 pixel indices. A BC7 block is four words, one per 32-bit position, whatever the block's mode. Each word kind, a word's place in its block, gets two tables for the whole video: the 256 most used words, then up to 65,536 more words used at least 3 times. Each word in a frame then gets a 2-bit code:

| Code | Meaning | Bytes in the frame |
|---|---|---|
| 0 | the previous block's word of the same kind | 0 |
| 1 | a position in the 256 most used words | 1 |
| 2 | a position in the larger table | 2 |
| 3 | the word itself | 4 |

A packed frame holds its block map, the codes, four to a byte, then the data bytes. One code byte covers two BC1 blocks or one BC7 block. The tables load once when the video opens, so a seek still reads one frame: about 526 KB for a BC1 video and 1.05 MB for a BC7 video. A word outside both tables is stored as itself, so a video with millions of distinct words never overflows. On x86 the frames unpack one code byte at a time with SSSE3: a 256-entry table indexed by the code byte gives the byte shuffle that spreads the data bytes into four words, so the loop has no branch per word.

The *Lossless Pass* option, under *Advanced* in the video's inspector, picks the pass. *Auto*, the default, packs the video with both Boludin, tables included, and LZ4, and keeps the smaller. *Boludin*, *LZ4* and *None* force a pass. The bake log and the inspector's *Lossless Pass Result* say what the bake kept and the size it compared, for example "Boludin, 42.9% (LZ4: 58.4%)".

Measured on the same three BC1 videos, in the same run as the LZ4 table above, on a worker thread, in the editor:

| Video | With LZ4 | With Boludin | Unpacking, LZ4 | Unpacking, Boludin | Unpacking, native Snappy |
|---|---|---|---|---|---|
| Spark effect | 3.56 MB (57.4%) | 2.94 MB (47.4%) | 0.015 ms | 0.011 ms | 0.021 ms |
| Full-frame sunrise | 29.05 MB (58.4%) | 21.35 MB (42.9%) | 0.183 ms | 0.113 ms | 0.278 ms |
| Filmed clip | 90.96 MB (76.0%) | 72.84 MB (60.9%) | 0.100 ms | 0.050 ms | 0.058 ms |

On two BC7 videos, in a later run:

| Video | With LZ4 | With Boludin | Unpacking, LZ4 | Unpacking, Boludin | Unpacking, native Snappy |
|---|---|---|---|---|---|
| Fire effect with luma as alpha, 1136x768, 231 frames | 78.9% | 70.9% | 0.022 ms | 0.016 ms | 0.027 ms |
| Flat soft-alpha shapes, 1920x1080, 57 frames | 26.1% | 27.5% | 0.231 ms | 0.228 ms | 0.367 ms |

Auto keeps Boludin for the fire and LZ4 for the flat shapes, whose blocks mostly repeat the block before them.

The bake's Boludin step reads the written stream again and packs it. In the editor it took 0.7 s on the spark effect, 1.8 s on the BC7 fire, and 15.9 s on the 721-frame filmed clip.

A frame that repeats the frame just before it, as a drawing held for two or three frames does, is stored once: its entry in the frame table points at the earlier frame's bytes. Animation on twos stores about half its frames, and on threes about a third. Each held frame still costs one table entry, and it still unpacks at playback like any other. A surface that shows it right after the frame it repeats doesn't upload it again. Only exact repeats count. A video encoder changes a repeated frame slightly when it encodes it again, so an image folder's encode leaves out each image whose file repeats the image before, and the bake's decode shows the frame before again in its place, an exact copy. The bake then plays at the images' frame rate. A video file made elsewhere keeps only the repeats its own encoder left exact, and a bake above a video's own frame rate repeats frames exactly.

### Compression Strength

*Compression Strength*, under *Advanced* in a BC1 video's inspector, trades a little picture quality for a smaller file, using RDO compression:

- 0 = off, the default.
- 8 = barely noticeable.
- 16 = a good default for filmed footage.
- Artifacts may show on large smooth gradients, such as skies. Check the video in motion, not only in stills.
- Higher values shrink the file more, and show more. Any value above 0 makes bakes slower.
- BC7 videos ignore it, and the inspector disables it for them.

Changing it bakes the video again, like any bake setting.

#### How Compression Strength works

The strength is the lambda of a rate-distortion pass. After the BC1 encoder, the bake looks at each stored block in turn and lets it take the 8 bytes of one of the 64 stored blocks before it in the frame. A block that repeats an earlier block's bytes packs to almost nothing with LZ4 and Boludin. The bake scores each choice as error plus the strength times the bytes it would pack to, and keeps the cheapest:

- The error is the summed squared difference of the block's 16 pixels, red, green and blue, against the pixels the encoder was given. A BC1 video is opaque, so alpha doesn't count: a block in BC1's 3-color mode whose selector 3 decodes transparent black is weighed as the black an opaque video shows. Unity's encoder wrote no such texel in the two videos below or in a 1136x768 ember effect, 21.9 million stored blocks in all, so the choice changes no measured size.
- The bytes are estimated as LZ4 sees them: 8 for the block's own bytes, 2 for a copy of an earlier block, and half a byte for a copy of the block just before, which usually extends a match already running.

At 0 the pass doesn't run, and the bake writes the same stream as without the setting.

Measured outside Unity with Unity's own BC1 encoder and the package's pass, on the two filmed BC1 videos above. PSNR compares the decoded frames' red, green and blue with the source frames', higher is closer:

| Compression Strength | Full-frame sunrise, Boludin | PSNR | Filmed clip, Boludin | PSNR |
|---|---|---|---|---|
| 0 | 42.9% | 44.62 dB | 60.9% | 36.76 dB |
| 8 | 33.0% | 44.66 dB | 55.2% | 36.75 dB |
| 16 | 29.2% | 44.05 dB | 53.2% | 36.70 dB |
| 32 | 24.9% | 42.88 dB | 50.6% | 36.57 dB |
| 128 | 16.8% | 39.15 dB | 43.8% | 35.67 dB |

16 costs about half a dB on the sunrise and less on the clip. At 8 the error barely moves, and on the sunrise even drops, since the encoder's own block isn't always the closest one in squared error. Copies within a frame can change from one frame to the next, which is what can shimmer in a flat sky. Effects with mostly empty or flat blocks gain less: a 1136x768 ember effect went from 47.4% to 45.3% at 16.

The pass runs on each frame on the threads that pack it with LZ4. On one thread, as plain C# on .NET 10 outside Unity, it took 40 to 48 ms per frame on the 960x540 sunrise at 16, and 22 to 24 ms on the 768x432 clip, about the same at every strength above 0. In the editor it runs through Burst when that is installed, and as slower Mono code otherwise. The bake log gives its time.

## Motion interpolation

*Interpolate Motion*, under *Motion* in a video's inspector, bakes every 2nd frame (or 3rd or 4th) plus a small motion field per pair of stored frames. Playback rebuilds the frames in between by warping the two stored frames toward each other and blending them. A 30 fps video then stores 15 frames per second, and plays smoother than a 15 fps bake: in-between frames move where a crossfade would show two ghosts. It doesn't match the full-rate bake: rebuilt frames are a little softer than real ones.

It suits smoke, liquid, caustics and filmed motion. Sparks and small particles gain nothing, since 8x8 blocks can't follow them, so leave it off for them. Measured against the real in-between frames, the rebuilt frames beat a crossfade by 1.3 dB on pool caustics, 1.5 dB on a 1080p smoke effect and 2.8 dB on black-and-white smoke, and beat ffmpeg's `minterpolate` on all three. Half the frames plus the fields come to 53 to 60% of the full-rate file.

- **Motion Bias**, -50 to 50 percent: how much better motion must rebuild the real frames than a crossfade before a block keeps it. 0 keeps motion wherever it is better. Positive values favor crossfade; negative values favor motion.
- **Search Range**, 16 or 32 pixels: the longest motion between two stored frames the bake looks for. 32 finds faster motion and takes 2 to 4 times longer.
- **Block Size**, 8 or 16 pixels: the blocks that each get one vector. 16 makes the field a quarter the size and follows motion less closely.
- **Stored-Frame Interval**, 2 to 4: keeps every Nth decoded frame. The label shows the rate the file stores.

The bake result shows what the fields cost and the share of blocks that warp rather than crossfade. The video lasts as long as its source, whatever the interval: the bake also stores the last decoded frame, which shows for one decoded frame's time, so Hold ends on it and Loop repeats at the source's length. The pair before it can be shorter than the interval, and blends over its own length.

**Showing it.** A *Frame Video Image* in a canvas switches to the motion shader by itself, through a material it makes at runtime and never saves. It draws in the built-in pipeline, URP and HDRP. On a renderer, the material's shader must show motion. When a surface shows a motion video on a material whose shader ignores motion, its inspector says so and offers *Create Motion Material*. That makes a new material beside the scene and leaves the old one, which other objects may share, as it is. The shader it picks depends on the project's pipeline:

- **Built-in pipeline:** *Frame Video/Unlit Motion*.
- **URP and HDRP:** the *Unlit Motion* Shader Graph of the package's *URP Motion Shaders* or *HDRP Motion Shaders* sample. Until the sample is imported, the inspector offers to import it. Each sample also has a *Lit Motion* graph, which shows the video as base color and as emission, so a screen glows in a dark room. Its *Emission* sets how bright. In HDRP the emission ignores the camera's exposure.

A video with alpha gets a transparent material. Any other shader shows the stored frames, stepped.

**Your own shaders.** In Shader Graph (URP or HDRP), add the *Frame Video Motion* sub-graph from `Packages/com.brian.framevideo/Runtime/Shaders`. Connect the frame texture property, with *Use Tiling And Offset* on, to *Frame*, and use *Color* in place of sampling the frame. *UV* takes the mesh's first UV set when left unconnected. The sub-graph's include declares the four motion properties as shader globals, which the surface sets through its property block. Don't add them to the graph's Blackboard: the shader would declare them twice and fail to compile.

In a hand-written shader, declare the four properties the surface sets beside the frame texture: `_FrameVideoNext` (the next stored frame), `_FrameVideoMotion` (the field), `_FrameVideoMotionParams` (x is how far playback is toward the next frame) and `_FrameVideoMotionScale`. Include `Packages/com.brian.framevideo/Runtime/Shaders/FrameVideoSampleMotion.hlsl` and call `FrameVideoSampleMotion(frame, next, motion, uv, _FrameVideoMotionParams, _FrameVideoMotionScale)` in place of sampling the frame, with the frame's uv after its `_ST` transform.

**Scrubbing.** Timeline, an Animator or a paused director can show any time, also in edit mode, and the surface blends there, scrubbing forward or backward: when it jumps to a frame whose next stored frame isn't read yet, it shows the frame alone and starts blending once that frame arrives, without another evaluation.

**Limits.** A surface playing backward on its own clock shows the stored frames, stepped, since the fields run forward. Keep the material's tiling within 0 to 1, as for any frame video. The bake checks each block on the decoded frames, not on their BC1 or BC7 blocks, and in gamma space, while the shader blends in the project's color space.

**How it works.** The bake matches each 8x8 block between two stored frames: a coarse search at quarter resolution, then a fine one with half-pixel steps, symmetric about the middle of the pair, so each vector sits where the shader samples it. A 3x3 median smooths the vectors. The bake then rebuilds the real frames in between, as the shader would, with motion and with a crossfade, and per block keeps one bit: warp or crossfade. The field stores the vectors as signed bytes plus those bits, packed with LZ4. Stream format version 5 adds the fields. A video without motion still writes version 3, so nothing bakes again on upgrade.

## Placing blocks on the GPU

Where the device allows it, a surface uploads only a frame's kept blocks and a list of where each run of them goes. A compute shader writes every block, kept or empty, into a texture with one texel per block and the same bytes per texel (R32G32_UInt for BC1, R32G32B32A32_UInt for BC7). `Graphics.CopyTexture` then copies those bits into the BC texture as they are. The frame texture keeps no CPU copy, and a reader's frame buffers hold packed-down frames instead of full ones.

The path runs on Direct3D 11, Direct3D 12 and Vulkan, once a self-test at first use places two known blocks and checks the colors the GPU decodes from them. Elsewhere, and on a device without compute shaders, surfaces rebuild each frame on the CPU and upload all of it, as before. A video that fills the whole frame uploads about the same bytes either way. For a video baked with motion, the next stored frame takes the same path as the current one. The motion field isn't made of compressed blocks, so it uploads from the CPU on both paths. On this path a surface's frame textures keep no CPU copy, so a script can't read their pixels with `GetPixels` or `EncodeToPNG`; on the CPU path they stay readable.

The saving is in rebuilding the frame, which writes the empty block once per empty block. Measured in the editor, in Debug mode, on Direct3D 11:

| Video | Rebuilding a frame on the CPU | Listing its runs instead | Bytes uploaded per frame, CPU path / GPU path | Upload call, CPU path / GPU path |
|---|---|---|---|---|
| Spark effect, 1136x768 BC1, 5.8% of blocks kept | 2.5 ms | 0.08 ms | 436 KB / 33 KB | 0.05 ms / 0.05 ms |
| Full-frame sunrise, 960x540 BC1 | 0.02 ms | 0.001 ms | 259 KB / 259 KB | 0.05 ms / 0.07 ms |

## Burst

The frames unpack on the reader's background thread, through Burst when [com.unity.burst](https://docs.unity3d.com/Packages/com.unity.burst@latest) is installed. Burst isn't a dependency: without it, the same decoder runs as plain C#. Under Mono, LZ4 takes about 0.35 ms for a 960x540 frame, and in the editor's Debug mode 2 to 4 times that. Boludin's vector decoders need Burst: SSSE3 on x86, and NEON on 64-bit ARM, which hasn't run on an ARM CPU yet. Elsewhere, and without Burst, Boludin unpacks with a scalar loop about twice as slow. A seek, and a video's first frame, unpack on the main thread.

## Upgrading from 0.2

Version 0.3 writes stream format version 3, which adds Boludin. Unity bakes every frame video again on the first import after the upgrade, so each machine that pulls it needs ffmpeg then. The reader still reads version 1 and 2 streams.

## Upgrading from 0.1

Version 0.2 writes stream format version 2, with packed frames. Unity bakes every frame video again on the first import after the upgrade, so each machine that pulls it needs ffmpeg then. Without ffmpeg the import leaves the frame video unbaked, as any import does. The reader still reads version 1 streams.

## Limits

- BC1 and BC7 only: PC, PlayStation and Xbox GPUs read them. Other platforms would need another format.
- Large files for full-frame videos: Boludin saves 39 to 57% on the BC1 test videos, and LZ4 24 to 42%, far from a video codec's ratio.
- The automatic ffmpeg install is Windows only. On macOS and Linux, ffmpeg comes from your package manager.
- No audio. Play sound through your audio system.

## ffmpeg

This repository doesn't include ffmpeg. The editor tool runs `ffmpeg` and `ffprobe` only to encode image folders and to read source videos during a bake, and they never ship in a game build.

The bake looks for them in this order:

1. The path set in *Preferences > Frame Video*: the `ffmpeg` executable, or its folder. `ffprobe` must sit beside it.
2. The install folder, `%LOCALAPPDATA%/FrameVideo/ffmpeg/<version>/`.
3. The `PATH`. On macOS and Linux, also `/opt/homebrew/bin`, `/usr/local/bin` and `/usr/bin`.

When none is found on Windows, the tool offers to install ffmpeg 9.1, the essentials build by [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) from its [GitHub release](https://github.com/GyanD/codexffmpeg/releases/tag/9.1). It downloads the zip, checks it against a SHA-256 pinned in the code, and extracts `ffmpeg.exe` and `ffprobe.exe` into the install folder. No admin rights are needed.

## How this was built

Designed and maintained by Brian Amadori for Debt Deadline. Much of the code was written with Claude (Anthropic) as a coding assistant. I reviewed and tested every change, and the design decisions are mine.

## Credits

- [HAP](https://hap.video/) by Vidvox, and [KlakHap](https://github.com/keijiro/KlakHap) by Keijiro Takahashi, for video stored as GPU-compressed frames.
- The [openage](https://github.com/SFTtech/openage) project's notes on the sprite formats of Age of Empires II: Definitive Edition, for storing only the blocks with content.
- [FFmpeg](https://ffmpeg.org/), which encodes image folders and reads video files for the bake.
- [LZ4](https://github.com/lz4/lz4) by Yann Collet (BSD 2-Clause), the lossless format each frame is packed in. The package's decoder is written from the format's description. The bake's encoder, `FrameVideoLz4HcEncoder`, is a port of LZ4 1.9.4's high-compression encoder; its license sits beside it in `Assets/Runtime/Core/LICENSE-lz4.txt`.
- [Stream VByte](https://arxiv.org/abs/1709.08990) by Daniel Lemire, Nathan Kurz and Christoph Rupp, for decoding variable-length data with a byte shuffle chosen by a control byte, as Boludin's vector decoder does.
- [K4os.Compression.LZ4](https://github.com/MiloszKrajewski/K4os.Compression.LZ4) by Milosz Krajewski (MIT), which packed the frames during the bake before the port, and which the editor tests still use to check the port packs the same bytes, with Microsoft's System.Runtime.CompilerServices.Unsafe (MIT). Both run in the editor only and never ship in a game build. Their licenses sit beside them in `Assets/Editor/Plugins/K4os`.

## License

[MIT](LICENSE)
