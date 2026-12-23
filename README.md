# Frame Video

[![Core tests](https://github.com/BrianAmadori/frame-video/actions/workflows/core-tests.yml/badge.svg)](https://github.com/BrianAmadori/frame-video/actions/workflows/core-tests.yml)

Frame Video is a Unity package that plays videos baked into GPU-compressed frames. To bake a video is to decode it in the editor and save its frames in a format the GPU reads. Any frame then shows at once, with no prepare step. So a video scrubs to the exact frame in Timeline and in the Animation window, and starts on its first frame in a build.

> **Status: early development.** It plays videos in one game so far. Expect breaking changes until 1.0.

## Why

Unity's `VideoPlayer` decodes H.264 asynchronously. It has to prepare before it shows anything, and a seek waits for the decoder. This makes video awkward for game effects and cutscenes, where a frame must show exactly when you ask for it. Flipbook sprite sequences don't have that wait, but they keep every frame in memory.

Frame Video sits between the two:

- **Frames stay on disk.** An object that plays a video needs one texture and a few read buffers, whatever the video's length. (A video with motion interpolation needs three textures.) Exception: a video can also load into memory, where the objects that play it share one copy (see Where the frames live).
- **Any frame shows at once.** Showing a frame takes one small read and one texture upload, both done synchronously.
- **No video decoder.** The frames are stored in BC1, or in BC7 for a video with alpha. These are compressed texture formats that the GPU decodes in hardware. A lossless pass then makes each frame smaller on disk without changing the picture, and unpacking a frame takes a fraction of a millisecond. The pass is Boludin, the package's own compressor, or LZ4.

## How it works

1. Drop a video file, or a folder of PNG or JPG images, into the project.
2. Set the video's importer to *Frame Video*, in one of these ways:
   - Pick it in the importer dropdown at the top of the video's inspector.
   - Right-click the video and pick *Create > Frame Video*.
   - Drop the video on a frame video field.
3. Add a *Frame Video Surface* to a UI object or a renderer, and assign the video. This component, the surface, plays the video.

Step 2 imports the video again, and the import bakes it. ffmpeg (an external video tool) decodes the video, and then the frames are compressed. The video file's main object becomes a frame video instead of a VideoClip. A folder of images is first encoded into one video beside it (see Image folders below).

The surface can play in three ways:

- On its own, when its object is enabled in play mode.
- From a keyed `time` in an Animator clip. Turn *Play On Enable* off for this, because the surface ignores the key once it plays on its own.
- From a *Frame Video* track in Timeline.

In a UI canvas, the surface draws through a *Frame Video Image*. Adding a surface to a UI object with no graphic adds the image too. *GameObject > UI > Frame Video* makes an object with both. When the object already draws with another graphic, such as an `Image`, the frames don't show. The surface's inspector then offers to replace that graphic.

The settings live in the video's `.meta` file, like any importer's settings:

- **Bake settings:** *Max Size*, *Frame Rate*, *Format* and *Black Threshold* (the brightest value that still counts as black). *Lossless Pass* and *Compression Strength* are under *Advanced*. (*Motion* has its own section below.)
- **Playback settings:** *Filter Mode* and *Wrap*. *Wrap* says what the video does at its end: Hold stays on the last frame, and Loop starts again.

Edit them in the video's inspector, then click *Apply* or *Revert*. *Apply* imports the video again, which bakes it. Changing the video file bakes it again too. Clearing the importer override gives the file back to Unity's own importer, as a VideoClip (or a still texture, for a GIF).

Files that Unity can't import (`.mkv`, `.flv`, `.m2ts`, `.mxf` and `.apng`) become frame videos on their own, so they don't need step 2. One over 64 MB waits for its *Bake* button. *Preferences > Frame Video* sets that limit.

The bake shows a progress bar. When you cancel it, the frame video is left unbaked, even if it was baked before, so it has no frames to show. Later imports then skip their bake for the rest of the editor session. A bake that you ask for still runs, for example with *Bake*, *Apply* or *Create > Frame Video*. A frame video imported while ffmpeg is missing is left unbaked too.

The inspector of an unbaked frame video says why it isn't baked, beside its *Bake* button. While ffmpeg is missing, the button is *Install ffmpeg...* instead. The editor also lists the frame videos that aren't baked and offers to bake them. It does this once per editor session, and again once ffmpeg is installed or its path changes.

## Image folders

The bake reads only video files, because a video takes far less space in version control than its frames as PNGs. For example, one 231-frame effect at 1136x768 is 16.5 MB of PNGs and 2.2 MB as an H.264 video. So a folder of images is encoded into a video first:

1. Right-click a folder of PNG or JPG images and pick *Create > Frame Video*. This opens *Encode Images to Video*. (When a frame video already comes from the folder, it selects that one instead.)
2. Set the frame rate and the quality. The quality is an H.264 CRF, where a lower number is better quality and a larger file. It is 12 by default, and *Preferences > Frame Video* sets that default.
3. Click *Encode and Bake*. The images are encoded into `<Folder>.mp4` beside the folder. Images with alpha go into `<Folder>.webm` with VP9 instead.

The images go in natural order (`f2` before `f10`). An odd width or height grows by one column or row that repeats the edge next to it. The video imports as a frame video from its first import. Its importer settings record the image folder, the quality and the images' frame rate.

The *Encode Review* window opens next, to compare the images with the result. The images play on the left. The baked frame video plays on the right, as the game shows it. One scrub bar, one Play button and the frame steps drive both sides. *A/B* shows one side at a time, larger, so you can switch between them on one frame.

The window has these buttons:

- *Keep PNGs* closes the window.
- *Move PNGs to Trash* moves the folder to the trash. It asks you to confirm first, and shows the file count and size. When the folder also holds other files or folders, only the images go, and the folder stays with the rest.
- *Encode Again at Higher Quality* encodes the images one CRF step better, bakes again and shows the new frames. The encode runs at the images' frame rate, and the bake keeps its own *Frame Rate*.

The new encode replaces the video file and keeps its GUID, the ID that Unity references an asset by. So every reference to its frame video stays. When the images gained or lost alpha since the last encode, the video file is first renamed to the other container's extension.

Closing the window keeps the images. While the folder exists, *Review Against Source Images* in the frame video's inspector opens the window again.

## Where the frames live

The import of a video file makes the frame video, with its bake result, and a stream file that holds its frames. Unity keeps both in `Library`, the way it keeps an imported texture. Each machine bakes its own when it imports the video: on a fresh clone, or after a pull that changes the video or its settings. Version control holds only the video file and its `.meta`.

- A copied video (Ctrl+D) keeps the importer and bakes on its own.
- Moving or renaming a video keeps its frame video and every reference to it.
- Deleting a video deletes its frame video.

A surface reads the stream file from disk or from memory. *Load Type*, beside the playback settings, picks which:

- *Auto*, the default, plays from disk until a second surface plays the same video. Then it loads the stream file into memory, and the surfaces share it. It does this only for a file of up to 32 MB, while the videos in memory fit in 64 MB. *Project Settings > Frame Video* sets both limits.
- *Streaming* plays from disk.
- *Compressed In Memory* always loads the stream file into memory.

A surface has its own *Compressed In Memory* option, which loads its video into memory whatever the *Load Type* says.

A change of *Load Type* saves at once, with no *Apply* and no bake. It lives in a settings asset of the project, not in the video's `.meta`.

## Playing backward

A frame video plays backward as cheaply as forward, because every frame is stored on its own. To play it backward, set the surface's *Speed* to a negative value. Playing then starts from the video's end and goes back to frame 0, where *Wrap* finishes or loops.

The start on the last frame is set when playback starts. So when the speed turns negative later, the video plays back from where it is. From frame 0, a Hold video finishes at once and stays on frame 0.

The surface reads the next frames ahead of time. It follows the direction that frames are asked for, whether a Timeline clip, an Animator or code asks.

*Frames Read Late*, in the surface's inspector, counts the frames that showed late because they weren't read in time. A frame that can't be read at all doesn't count there. `OnError` reports it.

## Playback API

Code controls a surface's own video with `Play()`, `Pause()` and `Stop()`, and C# events report what happens. The API is modeled on Unity's `VideoPlayer` and the HTML media element.

- `state` is `Stopped`, `Playing`, `Paused` or `Finished`. `isPlaying` is true while it is `Playing`.
- `Play()` starts from the start when the surface is stopped or finished. The start is frame 0, or the last frame at a negative *Speed*. When the surface is paused, `Play()` continues from where it is.
- `Pause()` keeps the frame on screen.
- `Stop()` goes back to the start frame and keeps it on screen.
- `playbackTime` is the playback clock in seconds, from 0 to `length`. `frame` is the frame that shows.
- Setting `playbackTime` or `frame` seeks. A stopped or finished surface becomes paused there, so `Play()` continues from the seek.
- *Play On Enable* calls `Play()` when the object is enabled in play mode.
- Disabling the object stops playback. The `playbackTime` of a stopped or disabled surface reads its start.
- The playback calls act in play mode only, on an enabled surface. In edit mode they do nothing, because edit mode shows *Time* as the Animation window keys it.

| Event | Fires when |
|---|---|
| `OnStateChanged(surface, previous, current)` | `state` changes, before the event for the new state |
| `OnStarted` | it plays from stopped or finished |
| `OnPaused`, `OnResumed` | it pauses, or plays again from paused |
| `OnStopped` | `Stop()` is called, or the object is disabled |
| `OnFinished` | a Hold video reaches its end (frame 0 at a negative speed), once |
| `OnLooped` | a Loop video wraps, once per wrap, even with several wraps in one frame |
| `OnSeeked` | `playbackTime` or `frame` is set |
| `OnFrameChanged(surface, frame)` | a different frame shows, from any source |
| `OnFrameReadLate(surface, frame)` | a frame showed late because the main thread waited for its read, even when a handler moved on before its `OnFrameChanged` (*Frames Read Late* counts these) |
| `OnError(surface, message)` | the stream file is missing or can't be read, once per failure |

The events fire in play mode only, so game code never runs while you scrub in edit mode or preview a timeline.

Each step (an update, a playback call or a seek) updates the surface's state and frame first. Then it raises its events in this order:

1. `OnLooped`
2. `OnStateChanged`, then the new state's event
3. `OnSeeked`
4. `OnError`
5. `OnFrameChanged`, then `OnFrameReadLate`

A handler can call `Play()` or `Stop()`. These rules keep the events in order:

- The handler's own events follow the ones already under way.
- Frame events wait until every state change is reported.
- Every state change is raised, in the order it happened. So each `previous` is the last `current` reported.
- Two kinds of event are dropped when a handler moves on: an `OnLooped` after playback changed, and an `OnFrameChanged` for a frame that no longer shows.

Each handler runs on its own. When one throws, the exception is logged and the handlers after it still run.

Disabling the object, unloading its scene and leaving play mode all stop playback, so they raise `OnStateChanged` and `OnStopped`. The object that holds the handler may already be destroyed by then. Check for that in the handler (`if (this == null) return;`), or unsubscribe in its own `OnDisable`.

A Timeline track, an Animator that keys *Time*, and `Show()` drive the surface from outside. They don't change `state`, but `OnFrameChanged`, `OnFrameReadLate` and `OnError` still fire for them. While a track drives the surface, `Play()` and the other calls change the state and the clock, but the track keeps control of the frame.

Once code calls the playback API, the playback clock picks the surface's own frame until the object is disabled. So an Animator's keyed *Time* no longer shows. (*Play On Enable* counts as such a call.)

This example is a one-shot UI effect that hides itself when it ends. Put the script on the surface's object. Set *Wrap* to Hold on its frame video, and turn *Play On Enable* on:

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

A *Frame Video* track binds to a *Frame Video Surface*. Drop a frame video on the track, or on empty space in the Timeline window, and Timeline makes a clip as long as the video. The clip's speed multiplier and clip-in offset pick which frame shows at each time. Scrubbing shows the exact frame.

Timeline doesn't take a dropped image folder, or a dropped video file that still imports as a VideoClip. Right-click the track and pick one of these instead. The clip goes at the playhead:

- *Add Frame Video From Video File...* uses the file's own frame video. When the file doesn't import as a frame video yet, this sets its importer first.
- *Add Frame Video From Image Folder...* uses the frame video that comes from the folder. When there is none yet, this opens *Encode Images to Video* first.

These rules decide which frame a track shows:

- A clip's *Reverse* toggle plays its video backward, because Timeline allows no negative speed.
- When clips overlap, the later one shows, with no crossfade.
- The frame depends only on the timeline time, so scrubbing back and forth gives the same frames.
- Before the track's first clip, the surface shows nothing.
- Between clips and after the last one, the surface shows the last frame of the latest clip that ended. It is the frame that clip showed at its end, reversed or not.
- A clip whose extrapolation (Hold, Loop and so on) covers the time shows its own frame instead.
- A clip whose frame video isn't baked does nothing, as if it weren't there.

While a timeline drives the surface, the surface doesn't play or show its own video, not even before the first clip. When the director stops, or the track is bound to another surface, the surface goes back to its own video.

## Renderers

On an object with a renderer, the surface sets the frame on the material's *Texture Property*. It does this through a material property block, which holds values for one renderer on top of its material. So the material asset never changes.

- *Texture Property* is `_BaseMap` by default, for URP shaders. When you add a surface to a renderer whose shader has `_MainTex` and no `_BaseMap`, it picks `_MainTex`.
- *Material Index* picks the material that shows the frames, on a renderer with several materials. The others keep their own textures.
- Changing either one moves the frame at once, also while a Timeline track drives the surface.

**Tiling.** The bake pads each frame to whole blocks of 4x4 pixels. The surface scales the property's `_ST` vector to crop that padding, on top of the material's own tiling. Keep the material's mapped UV range, from offset to offset plus tiling, within 0 to 1 on each axis. This includes a flipped axis, with negative tiling. Frames are clamped, so UVs past the frame show stretched edge pixels instead of repeating the video.

**Values from other scripts.** The surface puts its property block on the video's material slot. That block replaces the renderer-wide one, because Unity doesn't merge the two. So while frames show, values that another script sets on the whole renderer (`SetPropertyBlock(block)` with no index), such as a tint, don't reach the video's slot. Set them on the slot instead (`SetPropertyBlock(block, materialIndex)`), and read the slot's block first. The surface also reads it before each frame, so your values stay.

**Putting the material back.** When the surface shows nothing, its override comes off and the material's own texture shows again. This has two limits:

- On a slot that had no property block before the surface's first frame, the whole block comes off. Values that another script set on the slot after that frame are cleared with it.
- On a slot that already had its own property block, the surface's texture and scale and offset stay as an override. They are set to that block's earlier values, or to the material's when the block had none.

## Builds

A player build ships every frame video's stream file at `StreamingAssets/FrameVideos/<streamId>.fvstream`, where the surface reads it in a build. The stream ID is the video file's GUID.

The build never bakes. The build step copies each import's stream file into `Library/FrameVideoBuild` and adds that folder to the build's StreamingAssets, so nothing is written into `Assets`. A build machine bakes its frame videos when it imports the project, so it needs ffmpeg then.

The build stops, with a list, when a frame video can't ship for one of these reasons:

- It isn't baked.
- It has no stream ID.
- Its import has no stream file.
- Its stream file can't be read, or doesn't match the frame video's bake result.

Android and WebGL builds stop when the project has frame videos, because their StreamingAssets isn't a folder that a surface can open.

## How the bake runs

The bake runs on several threads at once, and the console logs each bake's time per step:

1. A background thread reads the frames that ffmpeg decodes. It pads each one to whole blocks, because BC1 and BC7 compress a picture in blocks of 4x4 pixels.
2. It finds the stored blocks, which are the ones with something to show. Padding and finding them runs on a third of the cores (at least 2). Then it copies the stored blocks of many frames into 2048x2048 images called chunks.
3. The main thread compresses each chunk to BC1 or BC7 with Unity's compressor.
4. A second background thread cuts each frame's blocks back out of the chunks.
5. In a BC1 video with a *Compression Strength* above 0, each frame goes through the RDO pass, which gives up some quality for size (see Compression Strength below).
6. Each frame is packed with LZ4 at its high-compression level, on the same thread as its RDO pass. To pack a frame is to make it smaller without loss. Frames pack on a third of the cores (at least 2).
7. The second background thread writes each frame to the stream file.
8. By default, the bake then packs the stream file with Boludin too, and keeps the smaller (see Boludin below).

BC1 and BC7 compress every block on its own, so a block compresses the same in a chunk as in its frame. Only stored blocks go into chunks, so a mostly empty effect compresses a small fraction of its pixels. The empty block isn't compressed, because it is a constant: opaque black in BC1, transparent black in BC7.

The LZ4 encoder is a port of liblz4 1.9.4's. It runs through Burst, Unity's compiler to native code, when that is installed. It packs the same bytes as liblz4.

## How the format works

The GPU's compressed formats split a frame into 4x4-pixel blocks and store each block on its own, in a fixed number of bytes. The stream file leaves out the empty blocks, which are black or transparent:

- The bake keeps only the stored blocks, plus a short block map that says which blocks they are.
- At playback, the stored blocks go back into their places, and one prepared empty block fills the gaps. This runs on the GPU where it can.
- The GPU then decodes the frame.

Effects that are mostly black or transparent shrink a lot. In one 231-frame spark effect at 1136x768, 94.8% of blocks are empty, and its stored blocks take 6.2 MB instead of about 100 MB. A video that fills the whole frame gains nothing from this, and stays roughly the size of its compressed textures.

Then each frame is packed on its own, so a seek still reads one frame. The GPU gets the same blocks as before, byte for byte. A frame that wouldn't get smaller is stored as it is.

One of the two compressors is [LZ4](https://github.com/lz4/lz4), which is lossless. Measured on three videos:

| Video | Before LZ4 | With LZ4 | Unpacking a frame, with Burst |
|---|---|---|---|
| Spark effect, 1136x768 BC1, 231 frames | 6.19 MB | 3.56 MB | 0.015 ms |
| Full-frame sunrise, 960x540 BC1, 192 frames | 49.77 MB | 29.05 MB | 0.183 ms |
| Filmed clip, 768x432 BC1, 721 frames | 119.62 MB | 90.96 MB | 0.100 ms |

This is how LZ4 compares with Snappy, the compressor that the HAP video codec uses, on the same frames:

- LZ4 packs 9.5 to 13 points smaller on all three videos.
- LZ4 unpacks faster than native Snappy on the spark effect and the sunrise.
- LZ4 unpacks slower on the filmed clip. Snappy barely packs that clip (89% of its size), so it mostly copies there.

The times are from a desktop CPU on a worker thread, in one run. They vary between runs by up to a third. In an earlier run, native liblz4 unpacked 1.1 to 1.6 times faster than the package's decoder.

### Boludin

Boludin is the package's own lossless compressor for BC1 and BC7 frames. It splits each block into words of 4 bytes, and stores a short code in place of a word when it can:

- A BC1 block is two words: an endpoint word with the block's two colors, and a selector word with its 16 pixel indices.
- A BC7 block is four words, one per 32-bit position, whatever the block's mode.

A word's place in its block is its word kind. Each word kind gets one table for the whole video, in two parts: the 256 most used words, then up to 65,536 more words used at least 3 times. Each word in a frame then gets a 2-bit code:

| Code | Meaning | Bytes in the frame |
|---|---|---|
| 0 | the previous block's word of the same kind | 0 |
| 1 | a position in the 256 most used words | 1 |
| 2 | a position in the larger part of the table | 2 |
| 3 | the word itself | 4 |

A packed frame holds its block map, then the codes, four to a byte, then the data bytes. One code byte covers two BC1 blocks or one BC7 block.

The tables load once, when the video opens, so a seek still reads one frame. They take about 526 KB for a BC1 video and 1.05 MB for a BC7 video. A word outside its table is stored as itself, so a video with millions of distinct words never overflows the table.

On x86, the frames unpack one code byte at a time with SSSE3, a set of CPU vector instructions. The code byte picks an entry in a 256-entry lookup table. That entry gives the byte shuffle that spreads the data bytes into four words. So the loop has no branch per word.

The *Lossless Pass* option, under *Advanced* in the video's inspector, picks the pass:

- *Auto*, the default, packs the video with Boludin (tables included) and with LZ4, and keeps the smaller.
- *Boludin*, *LZ4* and *None* force a pass.

The bake log and the inspector's *Lossless Pass Result* say what the bake kept and the size it compared, for example "Boludin, 42.9% (LZ4: 58.4%)". Each percentage is a share of the size before packing.

Measured on the same three BC1 videos, in the same run as the LZ4 table above, on a worker thread, in the editor:

| Video | With LZ4 | With Boludin | Unpacking, LZ4 | Unpacking, Boludin | Unpacking, native Snappy |
|---|---|---|---|---|---|
| Spark effect | 3.56 MB (57.4%) | 2.94 MB (47.4%) | 0.015 ms | 0.011 ms | 0.021 ms |
| Full-frame sunrise | 29.05 MB (58.4%) | 21.35 MB (42.9%) | 0.183 ms | 0.113 ms | 0.278 ms |
| Filmed clip | 90.96 MB (76.0%) | 72.84 MB (60.9%) | 0.100 ms | 0.050 ms | 0.058 ms |

Measured on two BC7 videos, in a later run:

| Video | With LZ4 | With Boludin | Unpacking, LZ4 | Unpacking, Boludin | Unpacking, native Snappy |
|---|---|---|---|---|---|
| Fire effect with luma as alpha, 1136x768, 231 frames | 78.9% | 70.9% | 0.022 ms | 0.016 ms | 0.027 ms |
| Flat soft-alpha shapes, 1920x1080, 57 frames | 26.1% | 27.5% | 0.231 ms | 0.228 ms | 0.367 ms |

*Auto* keeps Boludin for the fire and LZ4 for the flat shapes, whose blocks mostly repeat the block before them.

The bake's Boludin step reads the written stream file again and packs it. In the editor it took 0.7 s on the spark effect, 1.8 s on the BC7 fire, and 15.9 s on the 721-frame filmed clip.

A held frame, which repeats the frame just before it exactly, is stored once. This happens when a drawing stays for two or three frames, for example. The stream file has a frame table that says where each frame's bytes are, and a held frame's entry points at the earlier frame's bytes. Animation on twos stores about half its frames, and animation on threes about a third.

Each held frame still costs one table entry, and it still unpacks at playback like any other. A surface that shows it right after the frame it repeats doesn't upload it again.

Only exact repeats count, and a video encoder changes a repeated frame slightly when it encodes it again. So the source decides which repeats stay:

- **An image folder** keeps its repeats. The encode leaves out each image whose file repeats the image before, except the last image. The bake's decode shows the frame before again in its place, an exact copy. The bake then plays at the images' frame rate, unless you set *Frame Rate*.
- **A video file made elsewhere** keeps only the repeats that its own encoder left exact.
- **A bake above a video's own frame rate** repeats frames exactly.

### Compression Strength

*Compression Strength*, under *Advanced* in a BC1 video's inspector, trades a little picture quality for a smaller file. It uses RDO (rate-distortion optimization), which weighs the bytes a block saves against the error it adds:

- 0 = off, the default.
- 8 = barely noticeable.
- 16 = a good default for filmed footage.

Higher values shrink the file more, and the loss shows more. Artifacts may show on large smooth gradients, such as skies. Check the video in motion, not only in stills.

Any value above 0 makes bakes slower. BC7 videos ignore the setting, and the inspector disables it for them. Changing it bakes the video again, like any bake setting.

#### How Compression Strength works

After the BC1 encoder, the bake looks at each stored block in turn. The block may take the 8 bytes of one of the 64 stored blocks before it in the frame. This saves space because a block that repeats an earlier block's bytes packs to almost nothing with LZ4 and Boludin.

The bake scores each choice as error plus the strength times the bytes it would pack to, and keeps the cheapest. (The strength is the lambda of a rate-distortion pass.)

- **The error** is the summed squared difference of the block's 16 pixels, red, green and blue, against the pixels the encoder was given.
- **The bytes** are estimated as LZ4 sees them: 8 for the block's own bytes, 2 for a copy of an earlier block, and half a byte for a copy of the block just before. That last copy usually extends a match already running.

Alpha doesn't count in the error, because a BC1 video is opaque. This matters only for a block in BC1's 3-color mode, where selector 3 decodes to transparent black. The bake weighs it as the black that an opaque video shows. Unity's encoder wrote no such texel in the two videos below or in a 1136x768 ember effect, 21.9 million stored blocks in all. So this choice changes no measured size.

At 0 the pass doesn't run, and the bake writes the same stream file as without the setting.

The next table was measured outside Unity on the two filmed BC1 videos above, with Unity's own BC1 encoder and the package's pass. PSNR compares the red, green and blue of the decoded frames with the source frames. Higher is closer:

| Compression Strength | Full-frame sunrise, Boludin | PSNR | Filmed clip, Boludin | PSNR |
|---|---|---|---|---|
| 0 | 42.9% | 44.62 dB | 60.9% | 36.76 dB |
| 8 | 33.0% | 44.66 dB | 55.2% | 36.75 dB |
| 16 | 29.2% | 44.05 dB | 53.2% | 36.70 dB |
| 32 | 24.9% | 42.88 dB | 50.6% | 36.57 dB |
| 128 | 16.8% | 39.15 dB | 43.8% | 35.67 dB |

A strength of 16 costs about half a dB on the sunrise and less on the clip. At 8 the error barely moves. On the sunrise it even drops, because the encoder's own block isn't always the closest one in squared error.

Copies within a frame can change from one frame to the next, and this is what can shimmer in a flat sky. Effects with mostly empty or flat blocks gain less. For example, a 1136x768 ember effect went from 47.4% to 45.3% at 16.

The pass runs on each frame on the threads that pack it with LZ4. It was measured on one thread, as plain C# on .NET 10 outside Unity. There it took 40 to 48 ms per frame on the 960x540 sunrise at 16, and 22 to 24 ms on the 768x432 clip. The time is about the same at every strength above 0. In the editor the pass runs through Burst when that is installed, and as slower Mono code otherwise. The bake log gives its time.

## Motion interpolation

*Interpolate Motion*, under *Motion* in a video's inspector, stores only some of the frames and rebuilds the others at playback. The bake stores every 2nd frame (or 3rd or 4th), plus a small motion field per pair of stored frames. The field says how each part of the picture moves from one stored frame to the next. Playback warps the two stored frames toward each other along the field, and blends them.

A 30 fps video then stores 15 frames per second, and plays smoother than a 15 fps bake. The in-between frames move, where a crossfade would show two ghosts. It doesn't match the full-rate bake, because rebuilt frames are a little softer than real ones.

It suits smoke, liquid, caustics and filmed motion. Leave it off for sparks and small particles. They gain nothing, because 8x8 blocks can't follow them.

The rebuilt frames were measured against the real in-between frames. They beat a crossfade by 1.3 dB on pool caustics, 1.5 dB on a 1080p smoke effect and 2.8 dB on black-and-white smoke. They also beat ffmpeg's `minterpolate` on all three. Half the frames plus the fields come to 53 to 60% of the full-rate file.

These settings show while it is on:

- **Motion Bias**, -50 to 50 percent: how much better motion must rebuild the real frames than a crossfade before a block keeps it. 0 keeps motion wherever it is better. Positive values favor crossfade, and negative values favor motion.
- **Motion Search Range**, 16 or 32 pixels: the longest motion between two stored frames that the bake looks for. 32 finds faster motion and takes 2 to 4 times longer.
- **Motion Block Size**, 8 or 16 pixels: the size of the motion blocks, which each get one vector. 16 makes the field a quarter the size and follows motion less closely.
- **Stored-Frame Interval**, 2 to 4: keeps every Nth decoded frame. The label shows the rate the file stores.

The bake result shows what the fields cost, and the share of motion blocks that warp rather than crossfade.

The video lasts as long as its source, whatever the interval. For this, the bake also stores the last decoded frame, which shows for one decoded frame's time. So Hold ends on it, and Loop repeats at the source's length. The pair before it can be shorter than the interval, and blends over its own length.

**Showing it.** A *Frame Video Image* in a canvas switches to the motion shader by itself, through a material it makes at runtime and never saves. It draws in the built-in pipeline, URP and HDRP. (An image that you gave its own material keeps it, and shows the stored frames.)

On a renderer, the material's shader must show motion. When it ignores motion, the surface's inspector says so and offers *Create Motion Material*. That makes a new material beside the scene or the prefab. It leaves the old one as it is, because other objects may share it. The shader it picks depends on the project's pipeline:

- **Built-in pipeline:** *Frame Video/Unlit Motion*.
- **URP and HDRP:** the *Unlit Motion* Shader Graph of the package's *URP Motion Shaders* or *HDRP Motion Shaders* sample. Until the sample is imported, the inspector offers to import it.

A video with alpha gets a transparent material. Any other shader shows the stored frames, stepped, with no blend between them.

Each sample also has a *Lit Motion* graph, which shows the video as base color and as emission. This makes a screen glow in a dark room, and *Emission* sets how bright. In HDRP the emission ignores the camera's exposure.

**Your own shaders.** In Shader Graph (URP or HDRP):

1. Add the *Frame Video Motion* sub-graph from `Packages/com.brian.framevideo/Runtime/Shaders`.
2. Connect the frame texture property, with *Use Tiling And Offset* on, to *Frame*.
3. Use *Color* in place of sampling the frame.

*UV* takes the mesh's first UV set when left unconnected. The sub-graph's include declares the four motion properties as shader globals, which the surface sets through its property block. Don't add them to the graph's Blackboard, because the shader would declare them twice and fail to compile.

In a hand-written shader:

1. Declare the four properties that the surface sets beside the frame texture:
   - `_FrameVideoNext` is the next stored frame.
   - `_FrameVideoMotion` is the field.
   - `_FrameVideoMotionParams` says in x how far playback is toward the next frame.
   - `_FrameVideoMotionScale` holds the scales between frame UVs, field UVs and pixels.
2. Include `Packages/com.brian.framevideo/Runtime/Shaders/FrameVideoSampleMotion.hlsl`.
3. Call `FrameVideoSampleMotion(frame, next, motion, uv, _FrameVideoMotionParams, _FrameVideoMotionScale)` in place of sampling the frame. Pass the frame's uv after its `_ST` transform.

**Scrubbing.** Timeline, an Animator or a paused director can show any time, also in edit mode. The surface blends there, whether you scrub forward or backward. After a jump, the next stored frame may not be read yet. Then the surface shows the frame alone, and starts blending once the next one arrives, without another evaluation.

**Limits.** These limits apply to a video with motion:

- A surface that plays backward on its own clock shows the stored frames, stepped, because the fields run forward.
- Keep the material's tiling within 0 to 1, as for any frame video.
- The bake checks each motion block on the decoded frames, not on their BC1 or BC7 blocks.
- The bake makes that check in gamma space, but the shader blends in the project's color space.

**How it works.** The bake builds the field of each pair of stored frames in these steps:

1. Match each motion block (8x8 or 16x16 pixels) between the two frames. A coarse search runs at quarter resolution, then a fine one moves each frame in half-pixel steps. The search is symmetric about the middle of the pair, so each vector sits where the shader samples it.
2. Smooth the vectors with a 3x3 median.
3. Rebuild the real frames in between, as the shader would, with motion and with a crossfade.
4. Keep one bit per motion block: warp or crossfade.

The field stores the vectors as signed bytes plus those bits, packed with LZ4. Stream format version 5 adds the fields. A video without motion still writes version 3, so the fields made no existing video bake again.

## Placing blocks on the GPU

Where the device allows it, a surface uploads only a frame's stored blocks and a list of where each run of them goes. (A run is a group of blocks that follow each other in the frame.) The GPU does the rest in two steps:

1. A compute shader writes every block, stored or empty, into a texture with one texel per block and the same bytes per texel (R32G32_UInt for BC1, R32G32B32A32_UInt for BC7).
2. `Graphics.CopyTexture` copies those bits into the BC texture as they are.

On this path, a surface's read buffers hold only the stored blocks instead of full frames. Its frame textures keep no CPU copy, so a script can't read their pixels with `GetPixels` or `EncodeToPNG`. On the CPU path they stay readable.

The path runs on Direct3D 11, Direct3D 12 and Vulkan, once a self-test passes. At first use, the self-test places two known blocks and checks the colors the GPU decodes from them. Elsewhere, and on a device without compute shaders, surfaces take the CPU path: they rebuild each frame on the CPU and upload all of it.

A video that fills the whole frame uploads about the same bytes either way. For a video baked with motion, the next stored frame takes the same path as the current one. The motion field isn't made of compressed blocks, so it uploads from the CPU on both paths.

The saving comes from the rebuild on the CPU, which this path skips. That rebuild writes the empty block once per empty block. Measured in the editor, in Debug mode, on Direct3D 11:

| Video | Rebuilding a frame on the CPU | Listing its runs instead | Bytes uploaded per frame, CPU path / GPU path | Upload call, CPU path / GPU path |
|---|---|---|---|---|
| Spark effect, 1136x768 BC1, 5.8% of blocks stored | 2.5 ms | 0.08 ms | 436 KB / 33 KB | 0.05 ms / 0.05 ms |
| Full-frame sunrise, 960x540 BC1 | 0.02 ms | 0.001 ms | 259 KB / 259 KB | 0.05 ms / 0.07 ms |

## Burst

The frames unpack through Burst when [com.unity.burst](https://docs.unity3d.com/Packages/com.unity.burst@latest) is installed. Burst isn't a dependency, because the same decoder runs as plain C# without it. Under Mono, LZ4 takes about 0.35 ms for a 960x540 frame, and in the editor's Debug mode 2 to 4 times that.

The frames unpack on the background thread that reads them ahead of time. Exception: a seek, and a video's first frame, unpack on the main thread.

Boludin has two vector decoders, and both need Burst:

- SSSE3 on x86.
- NEON on 64-bit ARM, which hasn't run on an ARM CPU yet.

Elsewhere, and without Burst, Boludin unpacks with a scalar loop about twice as slow.

## Upgrading from 0.2

Version 0.3 writes stream format version 3, which adds Boludin. (A video with motion writes version 5.) Unity bakes every frame video again on the first import after the upgrade, so each machine that pulls it needs ffmpeg then. The package still reads version 1 and 2 stream files.

## Upgrading from 0.1

Version 0.2 writes stream format version 2, with packed frames. Unity bakes every frame video again on the first import after the upgrade, so each machine that pulls it needs ffmpeg then. Without ffmpeg the import leaves the frame video unbaked, as any import does. The package still reads version 1 stream files.

## Limits

- Frame videos use BC1 and BC7 only, which PC, PlayStation and Xbox GPUs read. Other platforms would need another format.
- Full-frame videos make large files. Boludin saves 39 to 57% on the BC1 test videos, and LZ4 24 to 43%, far from a video codec's ratio.
- The automatic ffmpeg install is Windows only. On macOS and Linux, ffmpeg comes from your package manager.
- Frame videos have no audio. Play sound through your audio system.

## ffmpeg

This repository doesn't include ffmpeg. The editor tool runs `ffmpeg` and `ffprobe` only to encode image folders and to read source videos when they import. They never ship in a game build.

The bake looks for them in this order:

1. The path set in *Preferences > Frame Video*: the `ffmpeg` executable, or its folder. `ffprobe` must sit beside it. When a path is set, the search ends here, even when ffmpeg isn't there.
2. The install folder, `%LOCALAPPDATA%/FrameVideo/ffmpeg/<version>/`.
3. The `PATH`. On macOS and Linux, also `/opt/homebrew/bin`, `/usr/local/bin` and `/usr/bin`.

When no path is set and none is found on Windows, the tool offers to install ffmpeg 9.1. This is the essentials build by [gyan.dev](https://www.gyan.dev/ffmpeg/builds/), from its [GitHub release](https://github.com/GyanD/codexffmpeg/releases/tag/9.1). The tool downloads the zip, checks it against a SHA-256 pinned in the code, and extracts `ffmpeg.exe` and `ffprobe.exe` into the install folder. It doesn't need admin rights.

## How this was built

Designed and maintained by Brian Amadori for Debt Deadline. Much of the code was written with Claude (Anthropic) as a coding assistant. I reviewed and tested every change, and the design decisions are mine.

## Credits

- [HAP](https://hap.video/) by Vidvox, and [KlakHap](https://github.com/keijiro/KlakHap) by Keijiro Takahashi, for video stored as GPU-compressed frames.
- The [openage](https://github.com/SFTtech/openage) project's notes on the sprite formats of Age of Empires II: Definitive Edition, for storing only the blocks with content.
- [FFmpeg](https://ffmpeg.org/), which encodes image folders and reads video files for the bake.
- [LZ4](https://github.com/lz4/lz4) by Yann Collet (BSD 2-Clause), the lossless format each frame is packed in. The package's decoder is written from the format's description. The bake's encoder, `FrameVideoLz4HcEncoder`, is a port of LZ4 1.9.4's high-compression encoder. Its license sits beside it in `Assets/Runtime/Core/LICENSE-lz4.txt`.
- [Stream VByte](https://arxiv.org/abs/1709.08990) by Daniel Lemire, Nathan Kurz and Christoph Rupp, for decoding variable-length data with a byte shuffle chosen by a control byte, as Boludin's vector decoder does.
- [K4os.Compression.LZ4](https://github.com/MiloszKrajewski/K4os.Compression.LZ4) by Milosz Krajewski (MIT), which packed the frames during the bake before the port, and which the editor tests still use to check the port packs the same bytes, with Microsoft's System.Runtime.CompilerServices.Unsafe (MIT). Both run in the editor only and never ship in a game build. Their licenses sit beside them in `Assets/Editor/Plugins/K4os`.

## License

[MIT](LICENSE)
