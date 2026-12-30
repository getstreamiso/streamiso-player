# StreamISO's player: libVLC with no window, streamed over WebRTC by the player itself (player/src).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/StreamIso.Player.csproj src/packages.lock.json ./
RUN dotnet restore -r linux-x64 --locked-mode
COPY src/ ./
RUN dotnet publish -c Release -r linux-x64 --self-contained --no-restore -o /out -p:DebugType=none

# Java for Blu-ray menus (BD-J, run by libbluray). Java 11 on purpose: with Java 21/25, libbluray 1.3.4 stops at
# the disc's BD-Live check, before the menu.
FROM eclipse-temurin:11-jre AS java

# VLC's blending module, with one more format: a Blu-ray's Java menu comes as BGRA, which VLC 3 blends only in its
# OpenGL output; here the pictures go to memory, and the menu was dropped ("no matching alpha blending routine").
# And its DVD module, patched (vlc/dvdnav-title-menus.patch): VLC marks a menu's button only in the disc's menus, and
# some discs (Peter Pan's second one) keep their menus in a title, where no button showed as selected.
# vlc/dvdnav-stills.patch mends two more things: a menu opened from a title chosen on the disc's page stopped the disc
# (Music and Lyrics), and a still picture that follows moving ones showed only when its sound was over (the game of
# Disney's Fables). vlc/dvdnav-first-play.patch: a disc whose menus open only after its own first program, which VLC
# skips, opened in the film, with no way to its menus (Acquaria). vlc/dvdnav-menu-buttons.patch: the selected button of an
# animated menu went out each time the animation started over, and came a moment after the first picture when the disc
# opened (Scooby-Doo); vlc/spudec-first-picture.patch, in its DVD subtitles module, is for the latter too.
# vlc/dvdnav-leave-still.patch: a title, a chapter or a menu opened from a still menu stayed at that menu.
# vlc/dvdnav-aspect.patch: the disc's 4:3 or 16:9 was read and then lost (a success taken for a failure), so a disc that
# opened paused showed in the wrong shape until it played (Peter Pan's second one). And its
# Blu-ray module (vlc/bluray-menu-layer.patch): a disc opened with its Java menus keeps their
# layer over the film, as large as it and empty, and VLC blended all of it into each picture: too much for a small
# server. Now only the part that shows is blended.
FROM debian:trixie-slim AS blend
COPY vlc/*.patch /
RUN set -eux; \
    sed -i 's/^Types: deb$/Types: deb deb-src/' /etc/apt/sources.list.d/debian.sources; \
    apt-get update; \
    apt-get install -y --no-install-recommends g++ dpkg-dev patch libvlccore-dev libdvdnav-dev libdvdread-dev libbluray-dev; \
    cd /tmp; \
    apt-get source --download-only vlc; \
    tar -xf vlc_*.orig.tar.xz --wildcards --strip-components=3 '*/modules/video_filter/blend.cpp' '*/modules/video_filter/filter_picture.h'; \
    sed -i -E 's/^( *)\{ csp, VLC_CODEC_RGBA, Blend<picture, CPictureRGBA, (.*)$/&\n\1{ csp, VLC_CODEC_BGRA, Blend<picture, CPictureBGRA, \2/' blend.cpp; \
    test "$(grep -c 'VLC_CODEC_BGRA, Blend' blend.cpp)" = 2; \
    g++ -O2 -fPIC -shared -std=gnu++17 -D__PLUGIN__ -DMODULE_STRING='"blend"' -D_FILE_OFFSET_BITS=64 '-DN_(x)=x' '-D_(x)=x' \
        -I/usr/include/vlc/plugins blend.cpp -o /libblend_plugin.so -lvlccore; \
    mkdir vlc; tar -xf vlc_*.orig.tar.xz -C vlc --strip-components=1; cd vlc; \
    patch -p1 < /dvdnav-title-menus.patch; \
    patch -p1 < /dvdnav-stills.patch; \
    patch -p1 < /dvdnav-first-play.patch; \
    patch -p1 < /dvdnav-menu-buttons.patch; \
    patch -p1 < /dvdnav-leave-still.patch; \
    patch -p1 < /dvdnav-aspect.patch; \
    patch -p1 < /spudec-first-picture.patch; \
    patch -p1 < /bluray-menu-layer.patch; \
    cd modules/access; \
    gcc -O2 -fPIC -shared -std=gnu11 -D__PLUGIN__ -DMODULE_STRING='"dvdnav"' -D_FILE_OFFSET_BITS=64 -D_GNU_SOURCE \
        '-DN_(x)=x' '-D_(x)=x' -I/usr/include/vlc/plugins -idirafter ../../include dvdnav.c -o /libdvdnav_plugin.so \
        -ldvdnav -ldvdread -lvlccore; \
    gcc -O2 -fPIC -shared -std=gnu11 -D__PLUGIN__ -DMODULE_STRING='"libbluray"' -D_FILE_OFFSET_BITS=64 -D_GNU_SOURCE \
        -DHAVE_GETMNTENT_R '-DN_(x)=x' '-D_(x)=x' -I/usr/include/vlc/plugins -idirafter ../../include bluray.c \
        -o /liblibbluray_plugin.so -lbluray -lvlccore; \
    cd ../codec/spudec; \
    gcc -O2 -fPIC -shared -std=gnu11 -D__PLUGIN__ -DMODULE_STRING='"spudec"' -D_FILE_OFFSET_BITS=64 -D_GNU_SOURCE \
        '-DN_(x)=x' '-D_(x)=x' -I/usr/include/vlc/plugins spudec.c parse.c -o /libspudec_plugin.so -lvlccore

# Debian 13: libVLC 3.0 with libdvdnav and libbluray, ffmpeg with x264, and Intel's VA-API driver, for encoding on
# the graphics chip (src/Gpu.cs). The non-free build on purpose: the free one lacks the chip's scaling and bit rate
# control, so nothing can be encoded with it on chips such as Gemini Lake.
FROM debian:trixie-slim
RUN set -eux; \
    sed -i 's/^Components: main$/Components: main non-free/' /etc/apt/sources.list.d/debian.sources; \
    apt-get update; \
    # libbluray-bin: bd_list_titles, which tells the catalog a Blu-ray's audio and subtitle languages
    apt-get install -y --no-install-recommends libvlc5 vlc-plugin-base ffmpeg libbluray-bin ca-certificates \
        $([ "$(dpkg --print-architecture)" != amd64 ] || echo intel-media-va-driver-non-free) \
        # Java's AWT, which draws the Blu-ray menus, needs them: without libXtst no BD-J disc opens
        libxtst6 fontconfig fonts-dejavu-core; \
    # The BD-J module is two .jar files; installing the package would also pull Debian's Java 21.
    cd /tmp; \
    apt-get download libbluray-bdj; \
    dpkg-deb -x libbluray-bdj_*.deb /; \
    rm libbluray-bdj_*.deb; \
    ls /usr/share/java/libbluray-j2se-*.jar; \
    rm -rf /var/lib/apt/lists/*; \
    cd /usr/lib/x86_64-linux-gnu/vlc/plugins; \
    # The sound goes to memory as PCM: no S/PDIF passthrough (it would hand over AC3 undecoded).
    rm -f codec/libspdif_plugin.so; \
    # What the player never uses of VLC goes, with the libraries only that needed: it opens disc images and files,
    # and hands the pictures and the sound over in memory. So no network, no discovery, no screen, no encoders.
    rm -r services_discovery stream_out stream_extractor access_output mux control gui lua keystore meta_engine; \
    find access -name '*.so' | grep -vE '/lib(filesystem|dvdnav|dvdread|libbluray|cdda|vcd|imem|idummy)_plugin' | xargs rm; \
    rm audio_output/libpulse_plugin.so audio_output/libalsa_plugin.so video_output/libfb_plugin.so \
        codec/libx26* codec/libsvgdec_plugin.so codec/libtheora_plugin.so codec/libvaapi* \
        misc/libaddons* misc/libaudioscrobbler_plugin.so misc/libdbus_screensaver_plugin.so misc/libexport_plugin.so \
        misc/libfingerprinter_plugin.so misc/libgnutls_plugin.so misc/libvod_rtsp_plugin.so misc/libxdg_screensaver_plugin.so \
        logger/libsd_journal_plugin.so logger/libsyslog_plugin.so; \
    # apt would not take out a library a package names, so dpkg does; the check after it finds one still in use.
    # Mesa and its compiler are for drawing on a screen: Intel's driver, which encodes, does without them.
    for p in libupnp17t64 libixml11t64 libnfs14 libssh2-1t64 libarchive13t64 libmtp9t64 libshout3 libtheora0 libtag2 \
        libsecret-1-0 liblirc-client0t64 liblua5.2-0 libavahi-client3 libavahi-common3 libtiff6 \
        mesa-libgallium libglx-mesa0 libgl1-mesa-dri libllvm19 libz3-4 libsqlite3-0 liblastlog2-2 login mount; do \
        if dpkg -s "$p" >/dev/null 2>&1; then dpkg --purge --force-depends --force-remove-protected "$p"; fi; \
    done; \
    for f in $(find . -name '*.so') $(find /usr/lib/x86_64-linux-gnu/dri -name 'iHD*.so') /usr/bin/ffmpeg /usr/bin/bd_list_titles; do \
        if ldd "$f" | grep 'not found'; then echo "$f lost a library"; exit 1; fi; \
    done
COPY --from=java /opt/java/openjdk /opt/java
# libbluray looks for Java here
ENV JAVA_HOME=/opt/java
RUN /opt/java/bin/java -version; \
    # AWT finds all its libraries (libjvm.so is Java's own, loaded before them)
    ! ldd /opt/java/lib/libawt_xawt.so /opt/java/lib/libfontmanager.so | grep 'not found' | grep -v libjvm.so
COPY --from=blend /libblend_plugin.so /usr/lib/x86_64-linux-gnu/vlc/plugins/video_filter/libblend_plugin.so
COPY --from=blend /libdvdnav_plugin.so /usr/lib/x86_64-linux-gnu/vlc/plugins/access/libdvdnav_plugin.so
COPY --from=blend /liblibbluray_plugin.so /usr/lib/x86_64-linux-gnu/vlc/plugins/access/liblibbluray_plugin.so
COPY --from=blend /libspudec_plugin.so /usr/lib/x86_64-linux-gnu/vlc/plugins/codec/libspudec_plugin.so

COPY --from=build /out /app
COPY www /app/www
# The folders the compose file mounts, there also without it: the player writes its passwords to /info
RUN mkdir -p /info /hls /state; \
    # who the player runs as (start.sh)
    echo 'player:x:10001:10001::/tmp/player:/usr/sbin/nologin' >> /etc/passwd; \
    echo 'player:x:10001:' >> /etc/group
COPY --chmod=755 start.sh /start.sh
WORKDIR /app
EXPOSE 8080 4212
ENTRYPOINT ["/start.sh"]
