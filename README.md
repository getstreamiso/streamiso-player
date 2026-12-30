# StreamISO player

The player of [StreamISO](https://github.com/getstreamiso/streamiso): it plays the disc the catalog asks for and
streams it to the browsers. libVLC decodes the disc straight into memory, with no window and no X server, and the
player encodes and streams it itself:

```
disc ─ libVLC (dvdnav / libbluray, no window) ─┬─ pictures (BGRX) ─ ffmpeg x264 ─ H.264 ─┬─ WebRTC viewers
                                               │                                         └─ HLS (on demand)
                                               └─ sound (PCM) ─ 20 ms clock ─┬─ Opus ─ WebRTC viewers
                                                                             └─ AAC ─ HLS
browser ─ arrows / OK ─> catalog (who may control the session) ─ rc port ─> libVLC menu navigation
```

The disc menu's highlights and the subtitles are already drawn into the pictures libVLC hands over. Each picture goes
out at the disc's own size with square pixels (a 16:9 NTSC DVD as 854x480), never taller than the size the catalog
sets (the stream sizes on the settings screen) and never scaled up. Nothing is encoded while nobody watches.

It plays several discs at once: as many sessions as the catalog's settings say (`sessions` in `state/settings.json`,
2 until there is one, at most 8), numbered from 1, each with its own libVLC, encoder, remote-control port, state files
and HLS folder. A session is made as soon as the settings ask for more; none is taken away while the player runs (the
catalog stops offering the ones past the number). They share the WebRTC ports, and the encoder threads of the settings
are split between the sessions playing (two discs: half each, at least one), so each gets its share of the CPU.

It is written in C# (.NET 10) with [LibVLCSharp](https://code.videolan.org/videolan/LibVLCSharp) and
[SIPSorcery](https://github.com/sipsorcery-org/sipsorcery), and runs on Debian 13's libVLC and ffmpeg. Its image,
`ghcr.io/getstreamiso/streamiso-player`, is the `player` service of StreamISO's `docker-compose.yml`.

## What the catalog sees

StreamISO used to stream VLC's screen through [Neko](https://github.com/m1k1o/neko). The player kept the interfaces
the catalog knew, so it did not change. The TV apps' own client (for engines too old for the stream page) spoke
Neko's WebSocket, and now posts its offer to `POST /api/webrtc/offer` first:

Each session `<n>` has its own:

| Interface | Where |
|---|---|
| `state/<n>/current`: the disc to open (ISO, `bluray:`, `cd-s16l:`, `cd-s16b:`, `file:`; empty closes it), then a DVD's or Blu-ray's options a line each (`menu-language=`, `audio-language=`, `sub-language=`: the languages chosen for the disc; a Blu-ray's too: `menus=off`, straight in a title, and where it opens then: `title=`, `chapter=`, both from 1, or `start=`, in seconds). Paths only under `/media/`; every disc opens paused; reopened up to 3 times if libVLC fails; Blu-ray track languages written to `/info/<n>/bluray-tracks.json` | `src/Launcher.cs` |
| `state/<n>/command`: `popup`, `menu-title` (the menus the remote-control port cannot open: a Blu-ray's pop-up menu, a DVD's main menu) | `src/Launcher.cs` |
| `state/settings.json` (one for all the sessions): the most frames per second (0: the disc's), bit rates, what encodes the video (`encoder`: `auto`, `gpu`, `cpu`), encoder threads (split between the sessions playing), key frames, H.264 profile, deinterlacing and the DVD languages, written by the catalog from its settings screen. Read before each disc; libVLC starts again when the deinterlacing or a language changed. Without the file, the environment variables of the same names (`STREAM_FPS`, ...) | `src/Launcher.cs`, `src/Tuning.cs` |
| Port 4211 + `<n>` (4212, 4213...): VLC's rc commands and reply texts, as the catalog's `internal/adapters/vlc` reads them, and `rate` (the speed, 0.5 to 2, the sound stretched to it). Closed while no disc is open | `src/Rc.cs` |
| Port 8080 (`PLAYER_PORT` outside), under `/<n>/`: the stream page, `POST /<n>/api/webrtc/offer` (open to any origin, for the TV apps' own client), and the admin calls of Neko's API the catalog uses (`/api/login`, also without a session; `/<n>/api/room/broadcast[/start,/stop]` with HLS in `/hls/<n>`, `/<n>/api/room/viewers` (how many WebRTC viewers are connected), `/<n>/api/room/screen`, `/<n>/api/room/quality` (the most kbit/s the session sends); `GET /api/log`, the last 1000 lines of the log for the catalog's Logs screen; `GET /api/bluray?path=`, a Blu-ray image's titles, and `GET /api/bluray/still?path=&playlist=&at=`, a picture of one, and `GET /api/bluray/sound?path=&playlist=&at=&seconds=&rate=`, a piece of its sound, 16-bit mono) | `src/Web.cs`, `src/Bluray.cs`, `www/index.html` |
| UDP 52000-52100, for all the sessions: WebRTC media, one even port per viewer, offered on every address of `SERVER_IP` | `src/Broadcaster.cs` |

| File | What it does |
|---|---|
| `src/Program.cs` | Puts the pieces together, once for each session |
| `src/Settings.cs` | The settings, from the environment |
| `src/Tuning.cs` | The stream and DVD settings, from `state/settings.json`, each checked |
| `src/Vlc.cs` | libVLC with memory output: pictures, sound, the display aspect |
| `src/AudioClock.cs` | A steady 20 ms of sound (silence when there is none), each sample at its time, so it keeps with the picture; and the volume |
| `src/VideoEncoder.cs` | ffmpeg on the graphics chip (VA-API) or with x264, one encoded picture at a time |
| `src/Gpu.cs` | Looks for the graphics chip and tests it, at the start and before a disc while it does not work; the CPU encodes when it fails. Writes `/info/encoder.json` for the catalog: `gpu` (`ok`, `failed`, `none`, `off`) and `in_use` (`gpu`, `cpu`) |
| `src/AudioEncoder.cs` | Opus |
| `src/Broadcaster.cs` | The frame pump (each picture goes out as libVLC shows it, so a film keeps its 24 a second; the settings may set a most; between two videos of a disc the last picture stays, and the gap stays in the timestamps, so the sound keeps in step) and the WebRTC viewers, and the encoder threads' share |
| `src/Adapt.cs` | Quality that follows the network: the viewers' RTCP receiver reports of lost packets (the worst viewer's) lower the session's bit rate to 70% (5% lost twice in a row, 4 s apart at least, never below 500 kbit/s); 20 s without losses bring it up 30% a step, back to the settings' (or the catalog's cap). Each change starts the encoder again, a hiccup under a second; `GET /<n>/api/room/quality` gives it as `network`. The plain video (HLS) has no reports and is left alone |
| `src/KeyframeRequests.cs` | Which of the browsers' requests for a whole picture (RTCP PLI, FIR) to answer with a new encoder: two in any four seconds. A Samsung TV starts its decoder over half a second after the first picture, and shows black until it gets one |
| `src/ViewerTokens.cs` | The catalog's tokens that open a session's stream: of one session, signed with the admin password, and they lapse. An older catalog, which does not say `viewer_tokens` in its `settings.json`, still uses the viewer password |
| `src/RtcPorts.cs` | The UDP ports the sessions' viewers share |
| `src/Hls.cs` | The plain video for TVs without working WebRTC |

## Known limits

- **Clicks and taps on DVD menu buttons** do nothing: libVLC has no call for a click in a disc menu. The keyboard, the
  remote and the catalog's menu pad work.
- **Blu-ray menus** (BD-J, Java 11 is in the image) start and are drawn, with a blending module built for it (see the
  Dockerfile). A disc whose menu checks its BD+ protection, copied without the BD+ files, shows only its own "your
  player requires an update" notice. The Blu-ray top menu has no libVLC call: `menu-title` opens the pop-up menu
  instead.
- **Tizen 5.5 TVs** (such as the TU7020): the app spoke Neko's own websocket protocol on them, because Neko's page needed
  a newer browser. The stream page is plain ES5, so the app should always embed it instead; that change belongs to
  streamiso-tizen.

## Graphics chip

The image has Intel's VA-API driver. The container needs the chip's device: mount `/dev/dri` and allow it with
`device_cgroup_rules: ["c 226:* rw"]` (or `--device /dev/dri`, with which the container does not start on a server that
has none). StreamISO's README has [the whole guide](https://github.com/getstreamiso/streamiso#graphics-chip).

## Who it runs as

A Blu-ray's menus are Java programs, so the player runs as a user of its own (`player`, 10001), with no right to write
anything but its folders (`start.sh`). The container starts as root to hand that user the folders of the volumes, and
the player keeps one of root's powers: reading any file, for discs that only their owner can read. In the compose file:

```yaml
    cap_add: [CHOWN, SETUID, SETGID, DAC_READ_SEARCH] # with cap_drop: [ALL]
    read_only: true
    tmpfs: ["/tmp:size=512m"]
```

- Without those capabilities, as with an older compose file, it runs as root, as before, and says so in the log.
- A player from before this change needs its older compose file again: without it, it cannot write to the folders.
- Of the graphics chip's device, the group that owns it is what counts. On a server where only root may open
  `/dev/dri/renderD128`, the CPU encodes.

## Debugging

`docker logs streamiso-player` shows what was opened and libVLC's warnings. In the service's `environment`,
`VLC_LOG: debug` prints libVLC's debug log and `HLS_LOG: info` the HLS ffmpeg's.

## Building

Everything builds in Docker; nothing is installed on the machine:

```
docker build -t streamiso-player .
```

The image needs the catalog's `state/` folder, the media and the settings of the compose file in
[streamiso](https://github.com/getstreamiso/streamiso). Each push to `master` publishes
`ghcr.io/getstreamiso/streamiso-player:master`, and each `v*` tag the version's own tag and `latest`.
